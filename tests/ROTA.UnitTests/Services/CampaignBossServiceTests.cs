using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Application.Services;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;
using ROTA.UnitTests.TestSupport;

namespace ROTA.UnitTests.Services;

// Campaign boss battles (0.5.7.0): the fight between a zone boss clear and its sigil.
public class CampaignBossServiceTests
{
    private const string Sigil = "sigil_ironcolossus_normal";
    private const string Raid  = "raid_ironcolossus";

    private sealed class Bundle
    {
        public required CampaignBossService Service { get; init; }
        public required Mock<ICampaignBossBattleRepository> Battles { get; init; }
        public required Mock<IRaidService> Raids { get; init; }
        public required Mock<IEnergyService> Energy { get; init; }
        public required Mock<IPlayerRepository> Players { get; init; }
        public required Mock<IPlayerInventoryRepository> Inventory { get; init; }
        public required Mock<IItemDefinitionProvider> Items { get; init; }
        public required Mock<IRaidDefinitionProvider> RaidDefs { get; init; }
        public required Player Player { get; init; }
    }

    private static Bundle Build(CampaignBossConfig? config = null, long damage = 100, int health = 100,
        bool staminaSpends = true)
    {
        var battles  = new Mock<ICampaignBossBattleRepository>();
        var quests   = new Mock<IQuestDefinitionProvider>();
        var items    = new Mock<IItemDefinitionProvider>();
        var raidDefs = new Mock<IRaidDefinitionProvider>();
        var raids    = new Mock<IRaidService>();
        var energy   = new Mock<IEnergyService>();
        var players  = new Mock<IPlayerRepository>();
        var stats    = new Mock<IStatService>();
        var inventory = new Mock<IPlayerInventoryRepository>();
        var mastery  = new Mock<IMasteryService>();
        var achievements = new Mock<IAchievementService>();
        var audit    = new Mock<IAuditLogRepository>();

        var player = Player.Create("boss", "boss@rota.test", "hash");
        players.Setup(p => p.FindByIdAsync(player.Id, It.IsAny<CancellationToken>())).ReturnsAsync(player);
        players.SetupMutatePassThrough();
        stats.Setup(s => s.XpToNextLevel(It.IsAny<int>())).Returns(1_000_000);

        quests.Setup(q => q.GetById("q_boss")).Returns(new QuestDefinition
        {
            Id = "q_boss", Name = "The Iron Gate", Chapter = 1, ZoneIndex = 0, ZoneName = "Ashen Road", NodeType = "Boss",
        });
        items.Setup(i => i.GetById(Sigil)).Returns(new ItemDefinition
        {
            Id = Sigil, Name = "Iron Sigil", Rarity = ItemRarity.Green, Type = ItemType.Sigil,
            ArtKey = "sigil_ironcolossus", SummonRaidId = Raid,
        });
        raidDefs.Setup(r => r.GetById(Raid)).Returns(new RaidDefinition
        {
            Id = Raid, Name = "Iron Colossus", ArtKey = "raid_ironcolossus", StaminaCostPerHit = 1,
        });
        raids.Setup(r => r.RollCampaignBossDamageAsync(player.Id, Raid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string _, int size, CancellationToken _) => new CampaignBossDamage(damage * size, false, 1.0, 1.0));

        energy.Setup(e => e.GetCurrentEnergyAsync(player.Id, ResourceType.Health, It.IsAny<CancellationToken>())).ReturnsAsync(health);
        energy.Setup(e => e.SpendEnergyAsync(player.Id, ResourceType.Stamina, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(staminaSpends);
        energy.Setup(e => e.DrainAsync(player.Id, ResourceType.Health, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, ResourceType _, int amount, CancellationToken _) => amount);
        energy.Setup(e => e.GetPoolAsync(player.Id, It.IsAny<ResourceType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourcePool(10, 20));

        // Pinned rolls: 2 XP and 5 gold per point of Stamina.
        var combat = new CombatConfig
        {
            XpPerStaminaRollMin = 2, XpPerStaminaRollMax = 2,
            GoldPerStaminaRollMin = 5, GoldPerStaminaRollMax = 5,
            RaidHealthCostByDifficulty = new Dictionary<string, int> { ["Normal"] = 5, ["Hard"] = 10 },
            RaidHealthCostDefault = 5,
        };

        var service = new CampaignBossService(
            battles.Object, quests.Object, items.Object, raidDefs.Object, raids.Object, energy.Object,
            players.Object, stats.Object, inventory.Object, mastery.Object, achievements.Object, audit.Object,
            new PassThroughPlayerMutationLock(),
            Options.Create(config ?? new CampaignBossConfig()), Options.Create(combat), new Random(7));

        return new Bundle
        {
            Service = service, Battles = battles, Raids = raids, Energy = energy, Players = players,
            Inventory = inventory, Items = items, RaidDefs = raidDefs, Player = player,
        };
    }

    private static CampaignBossBattle Waiting(Bundle b, long hp = 1000, QuestDifficulty difficulty = QuestDifficulty.Normal)
    {
        var battle = CampaignBossBattle.Create(b.Player.Id, "q_boss", difficulty, Sigil, Raid, hp);
        b.Battles.Setup(r => r.FindAsync(battle.Id, It.IsAny<CancellationToken>())).ReturnsAsync(battle);
        return battle;
    }

    [Fact]
    public async Task Hit_BelowLevel250_TakesAtMostFiveHealth()
    {
        var b = Build(damage: 100);
        var battle = Waiting(b, hp: 1000, difficulty: QuestDifficulty.Hard);   // Hard costs 10

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, 5);

        r.Success.Should().BeTrue();
        r.HealthLost.Should().Be(5);
        b.Energy.Verify(e => e.DrainAsync(b.Player.Id, ResourceType.Health, 5, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Starting ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Start_SizesTheBoss_FromTheConfig_TimesTheDifficulty()
    {
        var config = new CampaignBossConfig { NormalHpByBoss = new() { ["q_boss"] = 3000 } };
        var b = Build(config);
        CampaignBossBattle? created = null;
        b.Battles.Setup(r => r.CreateAsync(It.IsAny<CampaignBossBattle>(), It.IsAny<CancellationToken>()))
            .Callback((CampaignBossBattle x, CancellationToken _) => created = x);

        var dto = await b.Service.StartAsync(b.Player.Id, new QuestDefinition { Id = "q_boss" }, QuestDifficulty.Hard, Sigil);

        dto.Should().NotBeNull();
        created.Should().NotBeNull();
        created!.MaxHp.Should().Be(4200, "3,000 on Normal x 1.4 for Hard");
        created.CurrentHp.Should().Be(4200);
        created.RaidDefinitionId.Should().Be(Raid);
        dto!.BossName.Should().Be("Iron Colossus");
        dto.SigilName.Should().Be("Iron Sigil");
        dto.HealthPerHit.Should().Be(10);
        dto.StaminaPerHit.Should().Be(1);
    }

    [Fact]
    public async Task Start_UsesTheDefault_ForABossMissingFromTheTable()
    {
        var b = Build(new CampaignBossConfig { DefaultNormalHp = 1234 });
        CampaignBossBattle? created = null;
        b.Battles.Setup(r => r.CreateAsync(It.IsAny<CampaignBossBattle>(), It.IsAny<CancellationToken>()))
            .Callback((CampaignBossBattle x, CancellationToken _) => created = x);

        await b.Service.StartAsync(b.Player.Id, new QuestDefinition { Id = "q_boss" }, QuestDifficulty.Normal, Sigil);

        created!.MaxHp.Should().Be(1234);
    }

    [Fact]
    public async Task Start_ReturnsTheWaitingBattle_InsteadOfASecond()
    {
        var b = Build();
        var existing = CampaignBossBattle.Create(b.Player.Id, "q_boss", QuestDifficulty.Normal, Sigil, Raid, 500);
        b.Battles.Setup(r => r.FindForBossAsync(b.Player.Id, "q_boss", QuestDifficulty.Normal, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var dto = await b.Service.StartAsync(b.Player.Id, new QuestDefinition { Id = "q_boss" }, QuestDifficulty.Normal, Sigil);

        dto!.Id.Should().Be(existing.Id);
        b.Battles.Verify(r => r.CreateAsync(It.IsAny<CampaignBossBattle>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Start_ReturnsNull_ForASigilThatSummonsNoRaid()
    {
        var b = Build();
        b.Items.Setup(i => i.GetById("sigil_odd")).Returns(new ItemDefinition { Id = "sigil_odd", Name = "Odd", Type = ItemType.Sigil });

        var dto = await b.Service.StartAsync(b.Player.Id, new QuestDefinition { Id = "q_boss" }, QuestDifficulty.Normal, "sigil_odd");

        dto.Should().BeNull();
        b.Battles.Verify(r => r.CreateAsync(It.IsAny<CampaignBossBattle>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Hitting ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Hit_CostsStaminaAndHealth_LikeARaidHit_AndPaysXpAndGoldPerStamina()
    {
        var b = Build(damage: 100);
        var battle = Waiting(b, hp: 1000);

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, 5);

        r.Success.Should().BeTrue();
        r.DamageDealt.Should().Be(500);
        r.CurrentHp.Should().Be(500);
        r.IsDefeated.Should().BeFalse();
        r.HealthLost.Should().Be(5, "the flat Normal raid cost, whatever the hit size");
        r.XpGained.Should().Be(10, "2 XP for each of 5 Stamina");
        r.GoldGained.Should().Be(25, "5 gold for each of 5 Stamina");
        r.Sigil.Should().BeNull();
        b.Energy.Verify(e => e.SpendEnergyAsync(b.Player.Id, ResourceType.Stamina, 5, It.IsAny<CancellationToken>()), Times.Once);
        b.Energy.Verify(e => e.DrainAsync(b.Player.Id, ResourceType.Health, 5, It.IsAny<CancellationToken>()), Times.Once);
        b.Battles.Verify(r2 => r2.UpdateAsync(battle, It.IsAny<CancellationToken>()), Times.Once);
        b.Player.Gold.Should().Be(25);
    }

    [Fact]
    public async Task Hit_ThatBeatsTheBoss_GivesTheSigil_AndEndsTheBattle()
    {
        var b = Build(damage: 100);
        var battle = Waiting(b, hp: 80);

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, 1);

        r.IsDefeated.Should().BeTrue();
        r.CurrentHp.Should().Be(0);
        r.Sigil.Should().NotBeNull();
        r.Sigil!.ItemId.Should().Be(Sigil);
        r.Sigil.ItemName.Should().Be("Iron Sigil");
        b.Inventory.Verify(i => i.AddAsync(b.Player.Id, Sigil, 1, It.IsAny<CancellationToken>()), Times.Once);
        b.Battles.Verify(x => x.DeleteAsync(battle, It.IsAny<CancellationToken>()), Times.Once);
        b.Battles.Verify(x => x.UpdateAsync(It.IsAny<CampaignBossBattle>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Hit_WithNoHealth_IsRefused_AndSpendsNothing()
    {
        var b = Build(health: 0);
        var battle = Waiting(b);

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, 1);

        r.Success.Should().BeFalse();
        r.FailureCode.Should().Be(CampaignBossHitFailureCode.HealthEmpty);
        b.Energy.Verify(e => e.SpendEnergyAsync(It.IsAny<Guid>(), It.IsAny<ResourceType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        battle.CurrentHp.Should().Be(battle.MaxHp);
    }

    [Fact]
    public async Task Hit_WithoutStamina_IsRefused_AndDoesNoDamage()
    {
        var b = Build(staminaSpends: false);
        var battle = Waiting(b);

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, 5);

        r.FailureCode.Should().Be(CampaignBossHitFailureCode.InsufficientStamina);
        b.Raids.Verify(x => x.RollCampaignBossDamageAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        battle.CurrentHp.Should().Be(battle.MaxHp);
    }

    [Fact]
    public async Task Hit_OnSomeoneElsesBattle_IsNotFound()
    {
        var b = Build();
        var theirs = CampaignBossBattle.Create(Guid.NewGuid(), "q_boss", QuestDifficulty.Normal, Sigil, Raid, 1000);
        b.Battles.Setup(r => r.FindAsync(theirs.Id, It.IsAny<CancellationToken>())).ReturnsAsync(theirs);

        var r = await b.Service.HitAsync(b.Player.Id, theirs.Id, 1);

        r.FailureCode.Should().Be(CampaignBossHitFailureCode.NotFound);
        theirs.CurrentHp.Should().Be(1000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(20)]
    public async Task Hit_OnlyTakesSizesOneAndFive(int size)
    {
        var b = Build();
        var battle = Waiting(b);

        var r = await b.Service.HitAsync(b.Player.Id, battle.Id, size);

        r.FailureCode.Should().Be(CampaignBossHitFailureCode.InvalidHitSize);
    }

    [Fact]
    public async Task Hit_ThatComesTooSoon_IsPaced_LikeARaidHit()
    {
        var b = Build();
        var battle = Waiting(b);
        var pacer = new Mock<IActionPacer>();
        pacer.Setup(p => p.TryBeginAsync("raidhit", b.Player.Id, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TimeSpan.FromMilliseconds(300));
        var paced = new CampaignBossService(
            b.Battles.Object, new Mock<IQuestDefinitionProvider>().Object, b.Items.Object, b.RaidDefs.Object,
            b.Raids.Object, b.Energy.Object, b.Players.Object, new Mock<IStatService>().Object, b.Inventory.Object,
            new Mock<IMasteryService>().Object, new Mock<IAchievementService>().Object, new Mock<IAuditLogRepository>().Object,
            new PassThroughPlayerMutationLock(), Options.Create(new CampaignBossConfig()),
            Options.Create(new CombatConfig { MinRaidHitIntervalMs = 800 }), new Random(1), pacer.Object);

        var r = await paced.HitAsync(b.Player.Id, battle.Id, 1);

        r.FailureCode.Should().Be(CampaignBossHitFailureCode.TooFast);
        r.RetryAfterMs.Should().Be(300);
        b.Energy.Verify(e => e.SpendEnergyAsync(It.IsAny<Guid>(), It.IsAny<ResourceType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Config_HpFor_ScalesByDifficulty()
    {
        var c = new CampaignBossConfig { NormalHpByBoss = new() { ["q"] = 1000 } };
        c.HpFor("q", QuestDifficulty.Normal).Should().Be(1000);
        c.HpFor("q", QuestDifficulty.Legendary).Should().Be(2000);
        c.HpFor("q", QuestDifficulty.Nightmare).Should().Be(3600);
        c.HpFor("missing", QuestDifficulty.Normal).Should().Be(c.DefaultNormalHp);
    }
}
