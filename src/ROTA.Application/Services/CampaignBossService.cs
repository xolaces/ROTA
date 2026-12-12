using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

// Campaign boss battles (0.5.7.0). Owner, 2026-12-12: "after you clear the campaign boss … pop up a boss
// fight menu that takes raid damage, essentially boss battles to acquire the sigil."
//
// A clear that would drop a sigil starts a battle instead (QuestService step 13); the drop rules are
// unchanged, so sigils are no easier to get. Each hit costs what an ordinary raid hit at that difficulty
// costs (Stamina per hit, the flat Health cost), does the player's raid damage (RaidService's own damage
// code), and pays XP and gold per Stamina as a raid hit does. It is not a raid: no participants, no
// leaderboard, no raid counters, no magics.
//
// A hit runs inside IPlayerMutationLock, like a quest attempt: the Stamina spend, the damage, the
// rewards and the sigil commit together or not at all, and two hits from one player queue.
public sealed class CampaignBossService : ICampaignBossService
{
    private readonly ICampaignBossBattleRepository _battles;
    private readonly IQuestDefinitionProvider _quests;
    private readonly IItemDefinitionProvider _items;
    private readonly IRaidDefinitionProvider _raidDefs;
    private readonly IRaidService _raids;
    private readonly IEnergyService _energy;
    private readonly IPlayerRepository _players;
    private readonly IStatService _stats;
    private readonly IPlayerInventoryRepository _inventory;
    private readonly IMasteryService _mastery;
    private readonly IAchievementService _achievements;
    private readonly IAuditLogRepository _auditLog;
    private readonly IPlayerMutationLock _mutationLock;
    private readonly CampaignBossConfig _config;
    private readonly CombatConfig _combat;
    private readonly Random _random;
    private readonly IActionPacer? _pacer;

    public CampaignBossService(
        ICampaignBossBattleRepository battles,
        IQuestDefinitionProvider quests,
        IItemDefinitionProvider items,
        IRaidDefinitionProvider raidDefs,
        IRaidService raids,
        IEnergyService energy,
        IPlayerRepository players,
        IStatService stats,
        IPlayerInventoryRepository inventory,
        IMasteryService mastery,
        IAchievementService achievements,
        IAuditLogRepository auditLog,
        IPlayerMutationLock mutationLock,
        IOptions<CampaignBossConfig> config,
        IOptions<CombatConfig> combat,
        Random? random = null,
        IActionPacer? pacer = null)
    {
        _battles      = battles;
        _quests       = quests;
        _items        = items;
        _raidDefs     = raidDefs;
        _raids        = raids;
        _energy       = energy;
        _players      = players;
        _stats        = stats;
        _inventory    = inventory;
        _mastery      = mastery;
        _achievements = achievements;
        _auditLog     = auditLog;
        _mutationLock = mutationLock;
        _config       = config.Value;
        _combat       = combat.Value;
        _random       = random ?? Random.Shared;
        _pacer        = pacer;
    }

    public async Task<IReadOnlyList<CampaignBossBattleDto>> GetWaitingAsync(
        Guid playerId, CancellationToken ct = default)
        => (await _battles.GetForPlayerAsync(playerId, ct)).Select(ToDto).ToList();

    public async Task<bool> HasWaitingAsync(
        Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default)
        => await _battles.FindForBossAsync(playerId, questId, difficulty, ct) is not null;

    public async Task<CampaignBossBattleDto?> StartAsync(
        Guid playerId, QuestDefinition quest, QuestDifficulty difficulty, string sigilItemId,
        CancellationToken ct = default)
    {
        var existing = await _battles.FindForBossAsync(playerId, quest.Id, difficulty, ct);
        if (existing is not null)
            return ToDto(existing);

        var sigil = _items.GetById(sigilItemId);
        if (sigil is null || string.IsNullOrEmpty(sigil.SummonRaidId) || _raidDefs.GetById(sigil.SummonRaidId) is null)
            return null;

        var battle = CampaignBossBattle.Create(
            playerId, quest.Id, difficulty, sigilItemId, sigil.SummonRaidId, _config.HpFor(quest.Id, difficulty));
        await _battles.CreateAsync(battle, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "CampaignBossBattleStarted", null,
            $"Boss battle {battle.Id} for {quest.Id} [{difficulty}] ({sigilItemId}), HP {battle.MaxHp}.",
            null), ct);

        return ToDto(battle);
    }

    public async Task<CampaignBossHitResponse> HitAsync(
        Guid playerId, Guid battleId, int hitSize, CancellationToken ct = default)
    {
        if (hitSize != 1 && hitSize != 5)
            return Fail(CampaignBossHitFailureCode.InvalidHitSize, "Hit size must be 1 or 5.");

        // Raids and boss battles share one pace: one hit per MinRaidHitIntervalMs, whichever it lands on.
        if (_pacer is not null && _combat.MinRaidHitIntervalMs > 0)
        {
            var wait = await _pacer.TryBeginAsync(
                "raidhit", playerId, TimeSpan.FromMilliseconds(_combat.MinRaidHitIntervalMs), ct);
            if (wait is { } left)
            {
                var fail = Fail(CampaignBossHitFailureCode.TooFast, "Too fast. Your next hit is ready in a moment.");
                fail.RetryAfterMs = Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds));
                return fail;
            }
        }

        return await _mutationLock.RunAsync(playerId, () => HitCoreAsync(playerId, battleId, hitSize, ct), ct);
    }

    private async Task<CampaignBossHitResponse> HitCoreAsync(
        Guid playerId, Guid battleId, int hitSize, CancellationToken ct)
    {
        var battle = await _battles.FindAsync(battleId, ct);
        if (battle is null || battle.PlayerId != playerId || battle.IsDefeated)
            return Fail(CampaignBossHitFailureCode.NotFound, "That boss battle is over.");

        int staminaCost = hitSize * StaminaPerHit(battle);
        int level       = (await _players.FindByIdAsync(playerId, ct))?.Level ?? 1;
        int healthCost  = _combat.CapEarlyHealthCost(HealthPerHit(battle.Difficulty), level);

        // An empty Health bar stops the hit before anything is spent, as in raids.
        if (healthCost > 0 && await _energy.GetCurrentEnergyAsync(playerId, ResourceType.Health, ct) <= 0)
            return Fail(CampaignBossHitFailureCode.HealthEmpty, "You're out of Health. Wait for it to refill.");

        if (!await _energy.SpendEnergyAsync(playerId, ResourceType.Stamina, staminaCost, ct))
            return Fail(CampaignBossHitFailureCode.InsufficientStamina, "Not enough Stamina.");

        int healthLost = healthCost > 0
            ? await _energy.DrainAsync(playerId, ResourceType.Health, healthCost, ct)
            : 0;

        var damage = await _raids.RollCampaignBossDamageAsync(playerId, battle.RaidDefinitionId, hitSize, ct);
        battle.TakeHit(damage.Damage);

        // XP and gold per point of Stamina, exactly as an ordinary raid hit pays them.
        long xpGained = Math.Max(1L, ResourceReward.RollSummed(
            _random, staminaCost, _combat.XpPerStaminaRollMin, _combat.XpPerStaminaRollMax));
        double goldRoll = _combat.GoldPerStaminaRollMin
            + _random.NextDouble() * (_combat.GoldPerStaminaRollMax - _combat.GoldPerStaminaRollMin);
        long goldGained = Math.Max(1L, (long)Math.Round(staminaCost * goldRoll * damage.HoardGoldMultiplier));

        var player = await _players.FindByIdAsync(playerId, ct)
            ?? throw new InvalidOperationException($"Player {playerId} not found after the Stamina spend.");
        var levelUps = await _players.MutateWithRetryAsync(playerId, p =>
        {
            var ups = p.AddExperience(xpGained, lvl => _stats.XpToNextLevel(lvl));
            p.AddGold(goldGained);
            return ups;
        }, ct);
        foreach (var newLevel in levelUps)
            await _stats.GrantLevelUpPointsAsync(playerId, newLevel, ct);

        ItemGrantDTO? sigilGrant = null;
        if (battle.IsDefeated)
        {
            await _battles.DeleteAsync(battle, ct);
            await _inventory.AddAsync(playerId, battle.SigilItemId, 1, ct);
            var sigilDef = _items.GetById(battle.SigilItemId);
            sigilGrant = new ItemGrantDTO
            {
                ItemId   = battle.SigilItemId,
                ItemName = sigilDef?.Name ?? battle.SigilItemId,
                Quantity = 1,
                Rarity   = sigilDef?.Rarity.ToString() ?? string.Empty,
                ArtKey   = sigilDef?.ArtKey ?? string.Empty,
            };
        }
        else
        {
            await _battles.UpdateAsync(battle, ct);
        }

        // Best-effort counters, as on the quest path: a counter failure never fails the hit.
        try
        {
            await _mastery.RecordActivityAsync(playerId, MasteryActivityType.GoldEarned, goldGained, ct: ct);
            if (sigilGrant is not null)
                await _achievements.RecountCollectorCountersAsync(playerId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* best-effort — never break the hit */ }

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "CampaignBossHit", null,
            $"Hit boss battle {battle.Id} ({battle.QuestId} [{battle.Difficulty}]) for {damage.Damage} dmg (x{hitSize})"
            + (damage.IsCrit ? $" CRIT x{damage.CritMultiplier:F2}" : string.Empty)
            + $". STAMINA -{staminaCost}, HP {battle.CurrentHp}/{battle.MaxHp}."
            + (sigilGrant is not null ? $" Won {battle.SigilItemId}." : string.Empty),
            null), ct);

        var stamina = await _energy.GetPoolAsync(playerId, ResourceType.Stamina, ct);
        var health  = await _energy.GetPoolAsync(playerId, ResourceType.Health, ct);

        return new CampaignBossHitResponse
        {
            Success             = true,
            DamageDealt         = damage.Damage,
            IsCrit              = damage.IsCrit,
            CritMultiplier      = damage.CritMultiplier,
            CurrentHp           = battle.CurrentHp,
            MaxHp               = battle.MaxHp,
            HitCount            = battle.HitCount,
            IsDefeated          = battle.IsDefeated,
            NewStaminaValue     = stamina?.Live ?? 0,
            NewStaminaMax       = stamina?.Max ?? 0,
            NewHealthValue      = health?.Live ?? 0,
            NewHealthMax        = health?.Max ?? 0,
            HealthLost          = healthLost,
            XpGained            = xpGained,
            GoldGained          = goldGained,
            NewPlayerLevel      = player.Level,
            NewPlayerExperience = player.Experience,
            NewPlayerGold       = player.Gold,
            XpToNextLevel       = _stats.XpToNextLevel(player.Level),
            LevelsGained        = levelUps.Count,
            Sigil               = sigilGrant,
        };
    }

    private int StaminaPerHit(CampaignBossBattle battle)
        => Math.Max(1, _raidDefs.GetById(battle.RaidDefinitionId)?.StaminaCostPerHit ?? 1);

    // The flat per-hit Health cost an ordinary raid at this difficulty takes.
    private int HealthPerHit(QuestDifficulty difficulty)
        => _combat.RaidHealthCostByDifficulty.TryGetValue(difficulty.ToString(), out var c)
            ? c
            : _combat.RaidHealthCostDefault;

    private CampaignBossBattleDto ToDto(CampaignBossBattle b)
    {
        var quest = _quests.GetById(b.QuestId);
        var raid  = _raidDefs.GetById(b.RaidDefinitionId);
        var sigil = _items.GetById(b.SigilItemId);
        return new CampaignBossBattleDto
        {
            Id            = b.Id,
            QuestId       = b.QuestId,
            QuestName     = quest?.Name ?? b.QuestId,
            Chapter       = quest?.Chapter ?? 0,
            ZoneIndex     = quest?.ZoneIndex ?? 0,
            ZoneName      = quest?.ZoneName ?? string.Empty,
            Difficulty    = b.Difficulty.ToString(),
            BossName      = raid?.Name ?? quest?.Name ?? b.RaidDefinitionId,
            ArtKey        = raid?.ArtKey ?? string.Empty,
            MaxHp         = b.MaxHp,
            CurrentHp     = b.CurrentHp,
            HitCount      = b.HitCount,
            StaminaPerHit = StaminaPerHit(b),
            HealthPerHit  = HealthPerHit(b.Difficulty),
            SigilItemId   = b.SigilItemId,
            SigilName     = sigil?.Name ?? b.SigilItemId,
            SigilArtKey   = sigil?.ArtKey ?? string.Empty,
            SigilRarity   = sigil?.Rarity.ToString() ?? string.Empty,
            CreatedAt     = b.CreatedAt,
        };
    }

    private static CampaignBossHitResponse Fail(CampaignBossHitFailureCode code, string reason)
        => new() { Success = false, FailureCode = code, FailureReason = reason };
}
