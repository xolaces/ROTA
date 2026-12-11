using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using ROTA.Infrastructure.Persistence.Repositories;
using ROTA.Shared.DTOs;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

// AUDIT 2026-12-11 (state review, findings without a test so far). These tests FAIL while the
// findings are open. Races are made repeatable the same way as in StateRaceAuditTests: a repository
// runs one ordinary request (or one ordinary row change) right after a chosen read.
// The ROTA background sweeps are switched off so they cannot settle or expire anything mid-test.
public class StateAuditMoreTests : IAsyncLifetime
{
    private PostgreSqlContainer _postgres = null!;
    private RedisContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private readonly Hooks _hooks = new();

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_stateaudit_more").WithUsername("test").WithPassword("test").Build();
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

        using var rsa = RSA.Create(2048);
        var publicPem  = rsa.ExportSubjectPublicKeyInfoPem();
        var privatePem = rsa.ExportRSAPrivateKeyPem();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseContentRoot(FindApiContentRoot());
            host.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
                ["ConnectionStrings:Redis"]             = _redis.GetConnectionString(),
                ["Jwt:PublicKey"]                       = publicPem,
                ["Jwt:PrivateKey"]                      = privatePem,
                ["Jwt:Issuer"]                          = "rota-test",
                ["Jwt:Audience"]                        = "rota-test",
                ["Admin:PlayerIds:0"]                   = Guid.Empty.ToString(),
                ["Seed:AdminPassword"]                  = "",
                ["MarketConfig:Enabled"]                = "true",   // F7 is about the day the market opens
            }));
            host.ConfigureServices(services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService)
                             && d.ImplementationType?.Namespace?.StartsWith("ROTA") == true).ToList())
                    services.Remove(d);

                services.AddScoped<IPlayerRepository>(sp =>
                    Hooked<IPlayerRepository>.Wrap(ActivatorUtilities.CreateInstance<PlayerRepository>(sp), _hooks));
                services.AddScoped<IPlayerGearRepository>(sp =>
                    Hooked<IPlayerGearRepository>.Wrap(ActivatorUtilities.CreateInstance<PlayerGearRepository>(sp), _hooks));
                services.AddScoped<IGauntletEventRepository>(sp =>
                    Hooked<IGauntletEventRepository>.Wrap(ActivatorUtilities.CreateInstance<GauntletEventRepository>(sp), _hooks));
            });
        });

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RotaDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _factory?.Dispose();
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
    }

    // F3. Allocating reads skill points, subtracts in memory and saves the result. A loot claim that
    // adds points in between (it locks the participant, not the player) is overwritten.
    [Fact]
    public async Task AllocateStat_WhileLootGrantsPoints_MustNotEraseThePoints()
    {
        var player = await SeedPlayerAsync(50);
        await SetSkillPointsAsync(player.Id, 10);
        var raidId = await SeedLootableRaidAsync(player.Id, statPoints: 50, itemsJson: "");

        _hooks.After(nameof(IPlayerRepository.FindByIdWithStatsAsync), player.Id, async () =>
        {
            using var other = _factory.Services.CreateScope();
            (await other.ServiceProvider.GetRequiredService<IRaidService>().LootRaidAsync(player.Id, raidId))
                .Success.Should().BeTrue();
        });
        AllocateStatResponse alloc;
        using (var scope = _factory.Services.CreateScope())
            alloc = await scope.ServiceProvider.GetRequiredService<IStatService>()
                .AllocateStatPointAsync(player.Id, StatType.Attack, 1);
        alloc.Success.Should().BeTrue(alloc.FailureReason);
        _hooks.Pending.Should().BeEmpty("the loot claim must have run inside the allocation");

        (await SkillPointsAsync(player.Id)).Should().BeGreaterThanOrEqualTo(50,
            "the player had 10 points, spent at most those 10 on Attack, and looted 50 more");
    }

    // F4. Settlement pays first and marks the event Settled last. If it stops in between (process
    // restart, or an admin pressing Settle while the sweep settles), the next run pays the gear again.
    [Fact]
    public async Task Settlement_RunAgainAfterStoppingBeforeSettled_MustNotPayTheGearTwice()
    {
        var player = await SeedPlayerAsync(10);
        Guid eventId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            var ev = GauntletEvent.Create("Cycle", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7));
            ev.Activate();
            ev.Close();
            db.GauntletEvents.Add(ev);
            var entry = GauntletEntry.Create(ev.Id, player.Id, GauntletLeague.Whelpling);
            entry.AddScore(1000, DateTimeOffset.UtcNow);
            db.GauntletEntries.Add(entry);
            await db.SaveChangesAsync();
            eventId = ev.Id;
        }

        // The first run stops just before it would save the Settled state.
        _hooks.Before(nameof(IGauntletEventRepository.UpdateAsync), eventId,
            () => throw new OperationCanceledException("process stopped before the Settled state was saved"));
        using (var scope = _factory.Services.CreateScope())
        {
            var first = () => scope.ServiceProvider.GetRequiredService<IGauntletAdminService>().SettleEventAsync(eventId);
            await first.Should().ThrowAsync<OperationCanceledException>();
        }
        // Settlement may roll the stopped run back (0) or keep its grants (1); it must never pay more.
        (await GearTotalAsync(player.Id)).Should().BeLessThanOrEqualTo(1, "a stopped run pays at most once");

        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IGauntletAdminService>().SettleEventAsync(eventId))
                .Success.Should().BeTrue();

        (await GearTotalAsync(player.Id)).Should().Be(1, "one event pays rank 1 one prize gear, however often settlement runs");
    }

    // F5. A Gauntlet hit only checks the stage raid's own end time, not the event's state.
    [Fact]
    public async Task GauntletHit_AfterTheEventWasClosed_MustBeRefused()
    {
        var player = await SeedPlayerAsync(50);
        Guid eventId, raidId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            // Earlier tests in this class may have left an Active event; this one must be the only one.
            await db.Database.ExecuteSqlAsync($"UPDATE gauntlet_events SET state = {(int)GauntletEventState.Settled} WHERE state = {(int)GauntletEventState.Active}");
            var ev = GauntletEvent.Create("Cycle", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7));
            ev.Activate();
            db.GauntletEvents.Add(ev);
            db.GauntletEntries.Add(GauntletEntry.Create(ev.Id, player.Id, GauntletLeague.Whelpling));
            db.StrikeTransactions.Add(StrikeTransaction.Create(player.Id, 100, StrikeTransactionType.RaidDefeat, referenceId: null));
            var raid = ActiveRaid.Create("gauntlet_stage_1", player.Id, 10_000_000L,
                ev.EndsAt, RaidDifficulty.Normal, RaidSize.Personal);
            raid.LinkGauntletEvent(ev.Id);
            db.ActiveRaids.Add(raid);
            await db.SaveChangesAsync();
            eventId = ev.Id; raidId = raid.Id;
        }

        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IGauntletAdminService>().CloseEventAsync(eventId))
                .Success.Should().BeTrue();

        RaidHitResult hit;
        using (var scope = _factory.Services.CreateScope())
            hit = await scope.ServiceProvider.GetRequiredService<IRaidService>()
                .HitRaidAsync(player.Id, raidId, 1, Guid.NewGuid().ToString());
        hit.Success.Should().BeFalse("the event was closed by an admin before its end time, so its stages must stop taking hits");
    }

    // F7. The market counts copies worn in the equipment slots, not the copy the commander wears.
    [Fact]
    public async Task Market_GearTheCommanderWears_MustNotBeListed()
    {
        const string steed = "gear_pano_steed";
        var player = await SeedPlayerAsync(50);
        await GiveGearAsync(player.Id, steed, 1);

        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<ILegionService>().EquipCommanderAsync(player.Id, steed))
                .Success.Should().BeTrue();

        CreateListingResponse listed;
        using (var scope = _factory.Services.CreateScope())
            listed = await scope.ServiceProvider.GetRequiredService<IMarketService>().CreateListingAsync(player.Id,
                new CreateListingRequest { Kind = "Gear", DefinitionId = steed, Quantity = 1, UnitPrice = 1000 });

        listed.Success.Should().BeFalse("the player's only Steed is worn by the commander and would keep working after the sale");
    }

    // F8. Equipping takes no lock: it checks ownership, then saves. A reforge that consumes the same
    // piece in between leaves the commander wearing gear the player no longer has.
    [Fact]
    public async Task EquipCommander_WhileReforgingThePiece_MustNotWearGearThatIsGone()
    {
        const string steed = "gear_pano_steed";
        var player = await SeedPlayerAsync(50);
        await GiveGearAsync(player.Id, steed, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            db.PlayerInventoryItems.Add(PlayerInventoryItem.Create(player.Id, "mat_pano_tack", 3));
            await db.SaveChangesAsync();
        }

        // The reforge is sent while the equip is between its check and its save. The equip waits up to
        // three seconds for it: without a lock the reforge finishes in that time, every time; with the
        // lock it waits for the equip instead, and the test goes on rather than hanging.
        Task<CraftResponse>? reforge = null;
        _hooks.After(nameof(IPlayerGearRepository.GetAsync), player.Id, () =>
        {
            reforge = Task.Run(async () =>
            {
                using var other = _factory.Services.CreateScope();
                return await other.ServiceProvider.GetRequiredService<ICraftingService>()
                    .CraftAsync(player.Id, "craft_pano_steed_reforged");
            });
            return Task.WhenAny(reforge, Task.Delay(TimeSpan.FromSeconds(3)));
        });
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ILegionService>().EquipCommanderAsync(player.Id, steed);
        reforge.Should().NotBeNull();
        var craft = await reforge!;
        craft!.Success.Should().BeTrue(craft.FailureReason);

        using var check = _factory.Services.CreateScope();
        var db2 = check.ServiceProvider.GetRequiredService<RotaDbContext>();
        var worn = await db2.PlayerCommanderGear.AsNoTracking()
            .Where(c => c.PlayerId == player.Id && !c.IsDeleted).Select(c => c.GearDefinitionId).SingleOrDefaultAsync();
        var owned = worn is null ? 0 : await db2.PlayerGear.AsNoTracking()
            .Where(g => g.PlayerId == player.Id && g.GearDefinitionId == worn && !g.IsDeleted).SumAsync(g => g.Quantity);
        owned.Should().BeGreaterThan(0, worn is null
            ? "(nothing is worn, which is fine)"
            : $"the commander wears '{worn}', which the reforge just consumed");
    }

    // F9. The refill's payment reference is a 10-second clock bucket, and "already paid" still refills.
    [Fact]
    public async Task GemRefill_TwiceInTenSeconds_MustChargeTwice()
    {
        var player = await SeedPlayerAsync(50);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            await db.PlayerResources.Where(r => r.PlayerId == player.Id && r.ResourceType == ResourceType.Stamina).ExecuteDeleteAsync();
            db.PlayerResources.Add(PlayerResource.Create(player.Id, ResourceType.Stamina, 1000, 1));
            await db.SaveChangesAsync();
            (await scope.ServiceProvider.GetRequiredService<IGemService>()
                .GrantGemsAsync(player.Id, 1000, GemTransactionType.AdminGrant, $"seed:{player.Id}")).Should().BeTrue();
        }

        // Start at the beginning of a 10-second bucket so both refills fall inside it.
        var into = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 10_000;
        if (into > 3_000) await Task.Delay(TimeSpan.FromMilliseconds(10_000 - into + 200));

        long gemsPaidFor = 0;
        for (int i = 0; i < 2; i++)
        {
            using var scope = _factory.Services.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<IEnergyService>()
                .SpendEnergyAsync(player.Id, ResourceType.Stamina, 200)).Should().BeTrue();
            var refill = await scope.ServiceProvider.GetRequiredService<IConsumableService>()
                .RefillAsync(player.Id, ResourceType.Stamina);
            if (refill.Success) gemsPaidFor += refill.GemsSpent;
        }

        using var check = _factory.Services.CreateScope();
        var balance = await check.ServiceProvider.GetRequiredService<IGemService>().GetBalanceAsync(player.Id);
        balance.Should().Be(1000 - gemsPaidFor, "two refills were given, each reported as paid");
    }

    // F12. Leave saves the membership, then the player row. The player row refuses a save if it changed
    // since it was read (in a real request the ban check reads it first, so any own hit in that moment
    // is enough). The request fails half way: no membership, but the player row still names the guild.
    [Fact]
    public async Task LeaveGuild_WhenThePlayerRowChangesMeanwhile_MustNotLeaveMembershipAndPlayerApart()
    {
        var leader = await SeedPlayerAsync(50);
        var member = await SeedPlayerAsync(50);
        Guid guildId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            var guild = Guild.Create(leader.Id, "Leave Guild", "LEAV", "", GuildJoinPolicy.Open, 50);
            db.Guilds.Add(guild);
            db.GuildMemberships.Add(GuildMembership.Create(guild.Id, leader.Id, GuildRank.Leader));
            db.GuildMemberships.Add(GuildMembership.Create(guild.Id, member.Id, GuildRank.Member));
            await db.SaveChangesAsync();
            guildId = guild.Id;
            await db.Database.ExecuteSqlAsync($"UPDATE players SET guild_id = {guildId} WHERE id IN ({leader.Id}, {member.Id})");
        }

        _hooks.After(nameof(IPlayerRepository.FindByIdAsync), member.Id, () => TouchPlayerRowAsync(member.Id));
        using (var scope = _factory.Services.CreateScope())
        {
            try { await scope.ServiceProvider.GetRequiredService<IGuildService>().LeaveAsync(member.Id, guildId); }
            catch (DbUpdateConcurrencyException) { /* the player sees an error */ }
        }
        _hooks.Pending.Should().BeEmpty();

        using var check = _factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<RotaDbContext>();
        var isMember = await cdb.GuildMemberships.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(m => m.GuildId == guildId && m.PlayerId == member.Id && !m.IsDeleted);
        var guildOnPlayer = await cdb.Players.AsNoTracking().Where(p => p.Id == member.Id).Select(p => p.GuildId).SingleAsync();
        (guildOnPlayer is not null).Should().Be(isMember,
            $"membership row says member={isMember} but the player row says guild={guildOnPlayer}; " +
            "in that state Leave answers 'not a member' and Join/Apply answer 'already in a guild'");
    }

    // F13. A respec records the respec (and spends gems or the free swap), then saves the pledge.
    // If the player row changed in between, the pledge save fails and the respec stays used.
    [Fact]
    public async Task Respec_WhenThePlayerRowChangesMeanwhile_MustNotUseTheRespecWithoutChangingThePledge()
    {
        var player = await SeedPlayerAsync(50);

        _hooks.After(nameof(IPlayerRepository.FindByIdAsync), player.Id, () => TouchPlayerRowAsync(player.Id));
        using (var scope = _factory.Services.CreateScope())
        {
            try { await scope.ServiceProvider.GetRequiredService<IMasteryService>().RespecAsync(player.Id, MasteryAncient.Wrath); }
            catch (DbUpdateConcurrencyException) { /* the player sees an error */ }
        }
        _hooks.Pending.Should().BeEmpty();

        using var check = _factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<RotaDbContext>();
        var pledge = await cdb.Players.AsNoTracking().Where(p => p.Id == player.Id).Select(p => p.ActivePledgeAncient).SingleAsync();
        var used = await cdb.MasteryRespecTransactions.AsNoTracking().CountAsync(r => r.PlayerId == player.Id);
        used.Should().Be(pledge is null ? 0 : 1,
            $"the pledge is {(pledge?.ToString() ?? "unchanged (none)")}, so a recorded respec means it was used up for nothing");
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────────────

    // Stands in for any other save of the player row (a raid hit, a quest) landing at that moment.
    private async Task TouchPlayerRowAsync(Guid playerId)
    {
        using var other = _factory.Services.CreateScope();
        await other.ServiceProvider.GetRequiredService<RotaDbContext>().Database
            .ExecuteSqlAsync($"UPDATE players SET gold = gold + 1 WHERE id = {playerId}");
    }

    private async Task<Guid> SeedLootableRaidAsync(Guid playerId, long statPoints, string itemsJson)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var raid = ActiveRaid.Create("raid_c1z1b", playerId, 1000, DateTimeOffset.UtcNow.AddHours(5));
        raid.TakeDamage(1000);
        raid.MarkDefeated();
        db.ActiveRaids.Add(raid);
        var part = RaidParticipant.Create(raid.Id, playerId);
        part.RecordHit(1000);
        part.RecordPendingRewards("Legendary", 0, 0, 0, statPoints, itemsJson);
        db.RaidParticipants.Add(part);
        await db.SaveChangesAsync();
        return raid.Id;
    }

    private async Task SetSkillPointsAsync(Guid playerId, long points)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RotaDbContext>().Database
            .ExecuteSqlAsync($"UPDATE player_stats SET skill_points = {points} WHERE player_id = {playerId}");
    }

    private async Task<long> SkillPointsAsync(Guid playerId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RotaDbContext>().PlayerStats.AsNoTracking()
            .Where(s => s.PlayerId == playerId).Select(s => s.SkillPoints).SingleAsync();
    }

    private async Task GiveGearAsync(Guid playerId, string gearId, int qty)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        db.PlayerGear.Add(PlayerGear.Create(playerId, gearId, qty));
        await db.SaveChangesAsync();
    }

    private async Task<int> GearTotalAsync(Guid playerId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RotaDbContext>().PlayerGear.AsNoTracking()
            .Where(g => g.PlayerId == playerId && !g.IsDeleted).SumAsync(g => g.Quantity);
    }

    private async Task<Player> SeedPlayerAsync(int level)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var player = Player.Create($"m_{suffix}", $"{suffix}@test.dev", "hash");
        using var scope = _factory.Services.CreateScope();
        var db    = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var stats = scope.ServiceProvider.GetRequiredService<IStatService>();
        while (player.Level < level)
            player.AddExperience(stats.XpToNextLevel(player.Level), lvl => stats.XpToNextLevel(lvl));
        player.AddGold(1_000_000);
        db.Players.Add(player);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE players SET created_at = now() - interval '30 days' WHERE id = {player.Id}");
        return player;
    }

    private static string FindApiContentRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ROTA.Api");
            if (Directory.Exists(Path.Combine(candidate, "content"))) return candidate;
        }
        return AppContext.BaseDirectory;
    }

    // One-shot hooks keyed by method name and the id of the player or row the call is about.
    public sealed class Hooks
    {
        private readonly ConcurrentDictionary<string, Func<Task>> _before = new(), _after = new();
        public void Before(string method, Guid key, Func<Task> run) => _before[$"{method}:{key}"] = run;
        public void After(string method, Guid key, Func<Task> run) => _after[$"{method}:{key}"] = run;
        public IEnumerable<string> Pending => _before.Keys.Concat(_after.Keys);
        internal Func<Task>? TakeBefore(string method, object?[]? args) => Take(_before, method, args);
        internal Func<Task>? TakeAfter(string method, object?[]? args) => Take(_after, method, args);

        private static Func<Task>? Take(ConcurrentDictionary<string, Func<Task>> map, string method, object?[]? args)
        {
            if (map.IsEmpty || args is null) return null;
            foreach (var a in args)
            {
                var id = a switch
                {
                    Guid g => g,
                    null => (Guid?)null,
                    _ => a.GetType().GetProperty("Id")?.GetValue(a) as Guid?,
                };
                if (id is { } k && map.TryRemove($"{method}:{k}", out var run)) return run;
            }
            return null;
        }
    }

    // Wraps a real repository; runs a hook before or after the matching call, otherwise passes through.
    public class Hooked<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private Hooks _hooks = null!;

        public static T Wrap(T inner, Hooks hooks)
        {
            var proxy = Create<T, Hooked<T>>();
            var self = (Hooked<T>)(object)proxy;
            self._inner = inner;
            self._hooks = hooks;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var before = _hooks.TakeBefore(method!.Name, args);
            if (before is not null) before().GetAwaiter().GetResult();

            object? result;
            try { result = method.Invoke(_inner, args); }
            catch (TargetInvocationException e) { throw e.InnerException!; }

            var after = _hooks.TakeAfter(method.Name, args);
            if (after is null) return result;
            if (result is null || !typeof(Task).IsAssignableFrom(method.ReturnType)) { after().GetAwaiter().GetResult(); return result; }
            if (!method.ReturnType.IsGenericType) return ThenVoid((Task)result, after);
            return typeof(Hooked<T>).GetMethod(nameof(Then), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [result, after]);
        }

        private static async Task ThenVoid(Task t, Func<Task> after) { await t; await after(); }
        private static async Task<TR> Then<TR>(Task<TR> t, Func<Task> after) { var r = await t; await after(); return r; }
    }
}
