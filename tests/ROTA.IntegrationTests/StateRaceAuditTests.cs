using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using ROTA.Infrastructure.Persistence.Repositories;
using ROTA.Shared.DTOs;
using System.Security.Cryptography;
using System.Text.Json;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

// AUDIT 2026-12-11 (state review, second part). These tests FAIL while the findings are open.
// The two interleaving tests use a repository that behaves exactly like the real one, but runs a
// second ordinary request right after one read. That makes a race that depends on timing repeatable.
public class StateRaceAuditTests : IAsyncLifetime
{
    private PostgreSqlContainer _postgres = null!;
    private RedisContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private readonly AfterRead _afterRead = new();

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_staterace_test").WithUsername("test").WithPassword("test").Build();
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
            }));
            host.ConfigureServices(services =>
            {
                services.AddScoped<IPlayerInventoryRepository>(sp =>
                    new HookedInventory(new PlayerInventoryRepository(sp.GetRequiredService<RotaDbContext>()), _afterRead));
                services.AddScoped<IPlayerResourceRepository>(sp =>
                    new HookedResources(new PlayerResourceRepository(sp.GetRequiredService<RotaDbContext>()), _afterRead));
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

    // F6. Claiming raid loot locks the participant row; using an item locks the player. Both read a
    // quantity, change it in memory and write it back, so the claim puts the whole used stack back.
    [Fact]
    public async Task LootClaim_WhileUsingTheSameItem_MustNotGiveTheStackBack()
    {
        const string bag = "statbag_major"; // dropped by raids, 15 stat points each
        const int held = 10;
        var player = await SeedPlayerAsync(50);
        Guid raidId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            db.PlayerInventoryItems.Add(PlayerInventoryItem.Create(player.Id, bag, held));
            var raid = ActiveRaid.Create("raid_c1z1b", player.Id, 1000, DateTimeOffset.UtcNow.AddHours(5));
            raid.TakeDamage(1000);
            raid.MarkDefeated();
            db.ActiveRaids.Add(raid);
            var part = RaidParticipant.Create(raid.Id, player.Id);
            part.RecordHit(1000);
            part.RecordPendingRewards("Legendary", 0, 0, 0, 0, JsonSerializer.Serialize(
                new List<ItemGrantDTO> { new() { ItemId = bag, Quantity = 1 } }));
            db.RaidParticipants.Add(part);
            await db.SaveChangesAsync();
            raidId = raid.Id;
        }

        UseItemResponse? used = null;
        _afterRead.Item = async () =>
        {
            using var other = _factory.Services.CreateScope();
            used = await other.ServiceProvider.GetRequiredService<IItemService>().UseItemAsync(player.Id, bag, held);
        };
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IRaidService>().LootRaidAsync(player.Id, raidId))
                .Success.Should().BeTrue();
        used!.Success.Should().BeTrue(used.FailureReason);
        used.StatPointsGranted.Should().Be(held * 15);

        using var check = _factory.Services.CreateScope();
        var left = await check.ServiceProvider.GetRequiredService<RotaDbContext>().PlayerInventoryItems
            .Where(i => i.PlayerId == player.Id && i.ItemDefinitionId == bag).SumAsync(i => i.Quantity);
        left.Should().Be(1, $"all {held} bags were used and paid out, and 1 was looted");
    }

    // F10. Using a potion reads the stamina row without a lock, then writes from that old copy. A raid
    // hit that commits in between gets its whole stamina cost handed back.
    [Fact]
    public async Task StaminaPotion_WhileHittingARaid_MustNotRefundTheHit()
    {
        const string potion = "potion_stamina_minor"; // +25
        var player = await SeedPlayerAsync(50);
        Guid raidId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            await db.PlayerResources.Where(r => r.PlayerId == player.Id && r.ResourceType == ResourceType.Stamina).ExecuteDeleteAsync();
            db.PlayerResources.Add(PlayerResource.Create(player.Id, ResourceType.Stamina, 1000, 1));
            db.PlayerInventoryItems.Add(PlayerInventoryItem.Create(player.Id, potion, 1));
            var raid = ActiveRaid.Create("raid_c1z1b", player.Id, 1_000_000_000_000L, DateTimeOffset.UtcNow.AddHours(5));
            db.ActiveRaids.Add(raid);
            await db.SaveChangesAsync();
            raidId = raid.Id;
        }
        using (var scope = _factory.Services.CreateScope())   // 1000 → 500, so nothing is near full or empty
            (await scope.ServiceProvider.GetRequiredService<IEnergyService>()
                .SpendEnergyAsync(player.Id, ResourceType.Stamina, 500)).Should().BeTrue();

        int levelBefore = player.Level;
        RaidHitResult? hit = null;
        _afterRead.Stamina = async () =>
        {
            using var other = _factory.Services.CreateScope();
            hit = await other.ServiceProvider.GetRequiredService<IRaidService>().HitRaidAsync(player.Id, raidId, 20, "hit-1");
        };
        using (var scope = _factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IItemService>().UseItemAsync(player.Id, potion, 1))
                .Success.Should().BeTrue();
        hit!.Success.Should().BeTrue(hit.FailureReason);

        using var check = _factory.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<RotaDbContext>();
        (await cdb.Players.Where(p => p.Id == player.Id).Select(p => p.Level).SingleAsync())
            .Should().Be(levelBefore, "a level-up refills the pool and would spoil the measurement");
        var stamina = await check.ServiceProvider.GetRequiredService<IEnergyService>()
            .GetCurrentEnergyAsync(player.Id, ResourceType.Stamina);
        stamina.Should().BeInRange(505, 508, "500 - 20 for the hit + 25 from the potion");
    }

    // F11. The pool check and the debit are one statement, but nothing makes two of them wait for
    // each other, and each summon carries its own reference.
    [Fact]
    public async Task GuildSummon_ManyAtOnce_MustSummonOncePerSigil()
    {
        var leader = await SeedPlayerAsync(50);
        Guid guildId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            var guild = Guild.Create(leader.Id, "Race Guild", "RACE", "", GuildJoinPolicy.Open, 50);
            db.Guilds.Add(guild);
            db.GuildMemberships.Add(GuildMembership.Create(guild.Id, leader.Id, GuildRank.Leader));
            await db.SaveChangesAsync();
            guildId = guild.Id;
        }

        // Forty rounds: one sigil goes in, sixteen summons are sent together.
        const int rounds = 40;
        for (int round = 0; round < rounds; round++)
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
                db.GuildSigilPoolTransactions.Add(GuildSigilPoolTransaction.Create(
                    guildId, 1, GuildSigilPoolTransactionType.Donation, $"seed:{round}"));
                await db.SaveChangesAsync();
            }
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                using var scope = _factory.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IRaidService>()
                    .SummonGuildRaidAsync(leader.Id, "guild_raid_warlord", RaidDifficulty.Normal);
            })));

            using var check = _factory.Services.CreateScope();
            (await check.ServiceProvider.GetRequiredService<RotaDbContext>()
                .ActiveRaids.CountAsync(r => r.GuildId == guildId))
                .Should().Be(round + 1, "each round put exactly one sigil in the pool");
        }
    }

    private async Task<Player> SeedPlayerAsync(int level)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var player = Player.Create($"s_{suffix}", $"{suffix}@test.dev", "hash");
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

    // Each hook runs once, right after the first matching read.
    private sealed class AfterRead
    {
        public Func<Task>? Item;
        public Func<Task>? Stamina;
    }

    private sealed class HookedInventory(IPlayerInventoryRepository inner, AfterRead hooks) : IPlayerInventoryRepository
    {
        public async Task<PlayerInventoryItem?> GetAsync(Guid playerId, string itemDefinitionId, CancellationToken ct = default)
        {
            var row = await inner.GetAsync(playerId, itemDefinitionId, ct);
            if (Interlocked.Exchange(ref hooks.Item, null) is { } run) await run();
            return row;
        }
        public Task<IReadOnlyList<PlayerInventoryItem>> GetAllForPlayerAsync(Guid playerId, CancellationToken ct = default) => inner.GetAllForPlayerAsync(playerId, ct);
        public Task CreateAsync(PlayerInventoryItem item, CancellationToken ct = default) => inner.CreateAsync(item, ct);
        public Task UpdateAsync(PlayerInventoryItem item, CancellationToken ct = default) => inner.UpdateAsync(item, ct);
        public Task AddAsync(Guid playerId, string itemDefinitionId, int quantity, CancellationToken ct = default) => inner.AddAsync(playerId, itemDefinitionId, quantity, ct);
    }

    private sealed class HookedResources(IPlayerResourceRepository inner, AfterRead hooks) : IPlayerResourceRepository
    {
        public async Task<PlayerResource?> GetAsync(Guid playerId, ResourceType type, CancellationToken ct = default)
        {
            var row = await inner.GetAsync(playerId, type, ct);
            if (type == ResourceType.Stamina && Interlocked.Exchange(ref hooks.Stamina, null) is { } run) await run();
            return row;
        }
        public Task<bool> AtomicUpdateAsync(Guid playerId, ResourceType type, Func<PlayerResource, bool> updateFn, CancellationToken ct = default)
            => inner.AtomicUpdateAsync(playerId, type, updateFn, ct);
    }
}
