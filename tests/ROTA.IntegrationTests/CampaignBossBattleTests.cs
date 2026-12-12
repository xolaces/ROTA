using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using ROTA.Shared.DTOs;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

// Campaign boss battles (0.5.7.0) through the real pipeline against real Postgres and Redis: the zone
// boss clear starts the battle instead of dropping the sigil, the boss node waits on it, and the hit
// that beats it puts the sigil in the bag. Unit tests mock the repository and the raid damage roll, so
// the migration, the DI wiring and the shared damage code are only exercised here.
public class CampaignBossBattleTests : IAsyncLifetime
{
    private const string Boss = "q003";                       // chapter 1, zone 0: q001 → q002 → q003
    private const string Sigil = "sigil_ironcolossus_normal";
    private static readonly TimeSpan PastTheWindow = TimeSpan.FromMilliseconds(950); // raid-hit pace: 800 ms

    private PostgreSqlContainer _postgres = null!;
    private RedisContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_boss_battle_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.UseContentRoot(FindApiContentRoot());
                host.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
                        ["ConnectionStrings:Redis"]             = _redis.GetConnectionString(),
                        ["Seed:AdminPassword"]                  = "",
                        ["BetaGate:Enabled"]                    = "false",
                    }));
            });

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RotaDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _factory?.Dispose();
        if (_redis is not null) await _redis.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    private static string FindApiContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ROTA.slnx")))
            dir = dir.Parent;
        if (dir is null) throw new InvalidOperationException("Could not locate the repo root (ROTA.slnx).");
        return Path.Combine(dir.FullName, "src", "ROTA.Api");
    }

    private async Task<(HttpClient Client, Guid PlayerId)> RegisterAsync(string prefix)
    {
        var client = _factory.CreateClient();
        var terms = _factory.Services.GetRequiredService<IConfiguration>().GetValue("Legal:CurrentTermsVersion", 1);
        var username = prefix + "_" + Guid.NewGuid().ToString("N")[..8];

        var reg = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest
        {
            Username = username,
            Email = $"{username}@rota.test",
            Password = "Boss-Battle-1",
            AcceptedTermsVersion = terms,
        });
        reg.StatusCode.Should().Be(HttpStatusCode.Created, await reg.Content.ReadAsStringAsync());
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var playerId = await db.Players.Where(p => p.Username == username).Select(p => p.Id).SingleAsync();
        return (client, playerId);
    }

    // Both battles cleared and the boss one attempt from falling, on Normal.
    private async Task SeedZoneReadyForBossAsync(Guid playerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var existing = await db.PlayerQuestProgress
            .Where(p => p.PlayerId == playerId && p.Difficulty == QuestDifficulty.Normal)
            .ToListAsync();
        db.PlayerQuestProgress.RemoveRange(existing);
        foreach (var id in new[] { "q001", "q002" })
        {
            var p = PlayerQuestProgress.Create(playerId, id, QuestDifficulty.Normal);
            p.RecordCompletion();
            p.Deplete(100);
            db.PlayerQuestProgress.Add(p);
        }
        db.PlayerQuestProgress.Add(PlayerQuestProgress.Create(playerId, Boss, QuestDifficulty.Normal, 2.5));
        await db.SaveChangesAsync();
    }

    private async Task<int> SigilCountAsync(Guid playerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        return await db.PlayerInventoryItems
            .Where(i => i.PlayerId == playerId && i.ItemDefinitionId == Sigil)
            .SumAsync(i => (int?)i.Quantity) ?? 0;
    }

    private static Task<HttpResponseMessage> AttemptBossAsync(HttpClient client)
        => client.PostAsJsonAsync($"/api/quests/{Boss}/attempt", new { difficulty = "Normal" });

    private static Task<HttpResponseMessage> HitAsync(HttpClient client, Guid battleId, int hitSize = 1)
        => client.PostAsJsonAsync($"/api/campaign/boss-battles/{battleId}/hit", new { hitSize });

    [Fact]
    public async Task TheFirstBossClear_StartsABattle_AndBeatingItGivesTheSigil()
    {
        var (client, playerId) = await RegisterAsync("boss");
        await SeedZoneReadyForBossAsync(playerId);

        // The clearing attempt: the sigil now waits behind a battle.
        var clear = await AttemptBossAsync(client);
        clear.StatusCode.Should().Be(HttpStatusCode.OK, await clear.Content.ReadAsStringAsync());
        var result = (await clear.Content.ReadFromJsonAsync<QuestResultResponse>())!;
        result.NodeJustCleared.Should().BeTrue();
        result.BossBattle.Should().NotBeNull("the first Normal clear always earned the sigil, and now starts the fight");
        result.BossBattle!.QuestId.Should().Be(Boss);
        result.BossBattle.SigilItemId.Should().Be(Sigil);
        result.BossBattle.MaxHp.Should().Be(3000, "q003's Normal HP in appsettings");
        result.BossBattle.CurrentHp.Should().Be(result.BossBattle.MaxHp);
        result.ItemsGranted.Should().NotContain(i => i.ItemId == Sigil);
        (await SigilCountAsync(playerId)).Should().Be(0);

        // It waits for the player.
        var waiting = await client.GetFromJsonAsync<List<CampaignBossBattleDto>>("/api/campaign/boss-battles");
        waiting.Should().ContainSingle(b => b.Id == result.BossBattle.Id);

        // While it waits, the boss node is the battle.
        await SeedZoneReadyForBossAsync(playerId);
        await Task.Delay(TimeSpan.FromMilliseconds(950));   // quest pace: 800 ms
        var blocked = await AttemptBossAsync(client);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await blocked.Content.ReadFromJsonAsync<QuestResultResponse>())!
            .FailureCode.Should().Be(QuestFailureCode.BossBattleWaiting);

        // A hit costs Stamina and Health, does raid damage, and pays XP and gold.
        await Task.Delay(PastTheWindow);
        var first = await HitAsync(client, result.BossBattle.Id);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var hit = (await first.Content.ReadFromJsonAsync<CampaignBossHitResponse>())!;
        hit.DamageDealt.Should().BePositive();
        hit.CurrentHp.Should().Be(hit.MaxHp - hit.DamageDealt);
        hit.IsDefeated.Should().BeFalse();
        hit.HealthLost.Should().Be(5, "Normal raid hits take 5 Health");
        hit.XpGained.Should().BePositive();
        hit.GoldGained.Should().BePositive();
        hit.Sigil.Should().BeNull();

        // Bring it to one HP; the next hit beats it.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaign_boss_battles SET current_hp = 1 WHERE id = {result.BossBattle.Id}");
        }
        await Task.Delay(PastTheWindow);
        var last = await HitAsync(client, result.BossBattle.Id);
        last.StatusCode.Should().Be(HttpStatusCode.OK, await last.Content.ReadAsStringAsync());
        var win = (await last.Content.ReadFromJsonAsync<CampaignBossHitResponse>())!;
        win.IsDefeated.Should().BeTrue();
        win.CurrentHp.Should().Be(0);
        win.Sigil.Should().NotBeNull();
        win.Sigil!.ItemId.Should().Be(Sigil);
        (await SigilCountAsync(playerId)).Should().Be(1);

        // The battle is over: gone from the list, and the node is open again.
        (await client.GetFromJsonAsync<List<CampaignBossBattleDto>>("/api/campaign/boss-battles"))
            .Should().BeEmpty();
        await Task.Delay(PastTheWindow);
        (await HitAsync(client, result.BossBattle.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await Task.Delay(PastTheWindow);
        (await AttemptBossAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task APlayer_CannotHitSomeoneElsesBattle()
    {
        var (owner, ownerId) = await RegisterAsync("bossown");
        var (other, _) = await RegisterAsync("bossoth");
        await SeedZoneReadyForBossAsync(ownerId);

        var clear = (await (await AttemptBossAsync(owner)).Content.ReadFromJsonAsync<QuestResultResponse>())!;
        clear.BossBattle.Should().NotBeNull();

        var resp = await HitAsync(other, clear.BossBattle!.Id);
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
        var battle = await db.CampaignBossBattles.SingleAsync(b => b.Id == clear.BossBattle.Id);
        battle.CurrentHp.Should().Be(battle.MaxHp, "nobody else's hit lands on it");
    }

    [Fact]
    public async Task TheQuestList_TicksASweptZone()
    {
        var (client, playerId) = await RegisterAsync("bosssweep");

        var before = (await client.GetFromJsonAsync<List<QuestAvailabilityResponse>>("/api/quests?difficulty=Normal"))!;
        before.Should().OnlyContain(q => !q.ZoneSwept);
        before.Single(q => q.Id == "q001").ChapterZoneCount.Should().Be(3, "chapter 1 has three zones");

        await SeedZoneReadyForBossAsync(playerId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RotaDbContext>();
            foreach (var id in new[] { "q001", "q002" })
            {
                var d = PlayerQuestDifficultyProgress.Create(playerId, id, QuestDifficulty.Normal);
                d.RecordCompletion();
                db.PlayerQuestDifficultyProgress.Add(d);
            }
            await db.SaveChangesAsync();
        }
        (await AttemptBossAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = (await client.GetFromJsonAsync<List<QuestAvailabilityResponse>>("/api/quests?difficulty=Normal"))!;
        after.Where(q => q.Chapter == 1 && q.ZoneIndex == 0).Should().OnlyContain(q => q.ZoneSwept);
        after.Where(q => q.Chapter == 1 && q.ZoneIndex == 1).Should().OnlyContain(q => !q.ZoneSwept);

        var hard = (await client.GetFromJsonAsync<List<QuestAvailabilityResponse>>("/api/quests?difficulty=Hard"))!;
        hard.Should().OnlyContain(q => !q.ZoneSwept, "a Normal sweep says nothing about Hard");
    }
}
