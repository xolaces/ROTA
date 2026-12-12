using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

// Reward steps ARE transactional with the energy spend. AttemptQuestAsync runs the whole core inside
// IPlayerMutationLock.RunAsync, which opens a transaction, takes a per-player advisory lock and
// commits at the end; the energy spend and every reward step enlist in that ambient transaction
// rather than owning one, so a failure mid-reward rolls the spend back with it. (This supersedes the
// old "PHASE-2: wrap quest reward steps in an explicit transaction" note, which predated the mutation
// lock and was stale.) Pinned by QuestRewardConcurrencyTests.AFailedRewardStep_RollsBackTheEnergySpend.
//
// Note which guard does which job here: concurrent overspend is prevented by AtomicUpdateAsync's
// SELECT ... FOR UPDATE on the resource row, NOT by the mutation lock. The mutation lock is what
// makes spend-and-reward atomic. Removing it because "the row lock covers us" reintroduces
// charge-without-reward — verified by neutering it and watching only the atomicity tests fail.
public sealed class QuestService : IQuestService
{
    private static readonly IReadOnlyDictionary<QuestDifficulty, float> EnergyMultipliers =
        new Dictionary<QuestDifficulty, float>
        {
            [QuestDifficulty.Normal]    = 1.0f,
            [QuestDifficulty.Hard]      = 1.5f,
            [QuestDifficulty.Legendary] = 2.0f,
            [QuestDifficulty.Nightmare] = 3.0f,
        };

    private static readonly IReadOnlyDictionary<QuestDifficulty, float> RewardMultipliers =
        new Dictionary<QuestDifficulty, float>
        {
            [QuestDifficulty.Normal]    = 1.0f,
            [QuestDifficulty.Hard]      = 1.5f,
            [QuestDifficulty.Legendary] = 2.0f,
            [QuestDifficulty.Nightmare] = 3.5f,
        };

    private static readonly IReadOnlyDictionary<QuestDifficulty, string> DifficultyColors =
        new Dictionary<QuestDifficulty, string>
        {
            [QuestDifficulty.Normal]    = "Green",
            [QuestDifficulty.Hard]      = "Yellow",
            [QuestDifficulty.Legendary] = "Red",
            [QuestDifficulty.Nightmare] = "Purple",
        };

    private static readonly IReadOnlyDictionary<QuestDifficulty, QuestDifficulty?> DifficultyGates =
        new Dictionary<QuestDifficulty, QuestDifficulty?>
        {
            [QuestDifficulty.Normal]    = null,
            [QuestDifficulty.Hard]      = QuestDifficulty.Normal,
            [QuestDifficulty.Legendary] = QuestDifficulty.Hard,
            [QuestDifficulty.Nightmare] = QuestDifficulty.Legendary,
        };

    private static readonly QuestDifficulty[] GatedTiers =
        { QuestDifficulty.Hard, QuestDifficulty.Legendary, QuestDifficulty.Nightmare };

    private readonly IQuestDefinitionProvider _definitions;
    private readonly IQuestProgressRepository _questProgress;
    private readonly IQuestDifficultyProgressRepository _difficultyProgress;
    private readonly IPlayerRepository _players;
    private readonly IEnergyService _energy;
    private readonly IGemService _gems;
    private readonly IStatService _stats;
    private readonly ILootTableProvider _lootTables;
    private readonly IItemDefinitionProvider _itemDefs;
    private readonly IPlayerInventoryRepository _inventory;
    private readonly IAuditLogRepository _auditLog;
    private readonly IMagicService _magicService;
    private readonly ILegionService _legionService;
    private readonly IEquipmentService _equipment;
    private readonly IMasteryService _mastery;
    private readonly IAchievementService _achievements;
    private readonly IPlayerMutationLock _mutationLock;   // exploit audit 2026-06-14 (I)
    private readonly IActionPacer? _pacer;                 // owner 2026-10-12 — 0.8 s between attempts
    private readonly ICampaignBossService? _bossBattles;   // 0.5.7.0 — the sigil waits behind a boss battle
    private readonly QuestConfig _questConfig;
    private readonly Random _random;

    public QuestService(
        IQuestDefinitionProvider definitions,
        IQuestProgressRepository questProgress,
        IQuestDifficultyProgressRepository difficultyProgress,
        IPlayerRepository players,
        IEnergyService energy,
        IGemService gems,
        IStatService stats,
        ILootTableProvider lootTables,
        IItemDefinitionProvider itemDefs,
        IPlayerInventoryRepository inventory,
        IAuditLogRepository auditLog,
        IMagicService magicService,
        ILegionService legionService,
        IEquipmentService equipment,
        IMasteryService mastery,
        IAchievementService achievements,
        IPlayerMutationLock mutationLock,
        IOptions<QuestConfig> questConfig,
        Random? random = null,
        IActionPacer? pacer = null,
        ICampaignBossService? bossBattles = null)
    {
        _pacer = pacer;
        _bossBattles = bossBattles;
        _definitions       = definitions;
        _questProgress     = questProgress;
        _difficultyProgress = difficultyProgress;
        _players           = players;
        _energy            = energy;
        _gems              = gems;
        _stats             = stats;
        _lootTables        = lootTables;
        _itemDefs          = itemDefs;
        _inventory         = inventory;
        _auditLog          = auditLog;
        _magicService      = magicService;
        _legionService     = legionService;
        _equipment         = equipment;
        _mastery           = mastery;
        _achievements      = achievements;
        _mutationLock      = mutationLock;
        _questConfig       = questConfig.Value;
        _random            = random ?? Random.Shared;
    }

    // energy cost carries the per-chapter (capped) scaling + zone depth + difficulty:
    //   base × difficultyEnergyMult × chapterEnergyMult × (1 + zoneIndex × zoneRamp).
    // XP is NO LONGER computed here — owner 2026-06-14, XP scales with energy SPENT (see RollEnergyXp),
    // so it inherits all of this scaling automatically (a boss costs more energy ⇒ earns more XP).
    private int ComputeEnergyCost(QuestDefinition quest, QuestDifficulty difficulty)
    {
        var scaling = _questConfig.GetChapterScaling(quest.Chapter);
        double energyMult     = EnergyMultipliers[difficulty];
        double zoneEnergyRamp = 1.0 + quest.ZoneIndex * _questConfig.EnergyZoneRampPerZone;
        return (int)Math.Ceiling(
            quest.BaseEnergyCost * energyMult * scaling.EnergyCostMultiplier * zoneEnergyRamp);
    }

    // Owner 2026-06-14 — XP earned = summed Uniform[min,max] roll per point of ENERGY SPENT, rolled at
    // attempt. Level-independent (level only raises XpToNextLevel). Replaces the authored-XP × zone/boss/
    // chapter ratio formula that let a 9-energy boss grant 200 XP (~4 levels at L1). The same model runs
    // on the raid side over stamina (RaidService on-hit XP).
    private long RollEnergyXp(int energyCost)
        => ResourceReward.RollSummed(
            _random, energyCost, _questConfig.XpPerEnergyRollMin, _questConfig.XpPerEnergyRollMax);

    // Mean XP for the availability-card preview; the real grant rolls per-attempt in RollEnergyXp.
    private long XpPreview(int energyCost)
        => (long)ResourceReward.Mean(energyCost, _questConfig.XpPerEnergyRollMin, _questConfig.XpPerEnergyRollMax);

    public async Task<IReadOnlyList<QuestAvailabilityResponse>> GetAvailableQuestsAsync(
        Guid playerId, QuestDifficulty difficulty = QuestDifficulty.Normal, CancellationToken ct = default)
    {
        // Per-difficulty depletion track (triage node-depletion-per-difficulty): the availability view
        // reflects the SELECTED difficulty's progress/clear/unlock chain. The difficulty-unlock state
        // (HighestUnlockedDifficulty below) stays driven by PlayerQuestDifficultyProgress, unchanged.
        var allProgress = (await _questProgress.GetAllForPlayerAsync(playerId, ct))
            .Where(p => p.Difficulty == difficulty);
        var progressByQuestId = allProgress.ToDictionary(p => p.QuestId);

        // per-quest difficulty completions, so the client can render locked tiers as
        // unselectable. One query; the attempt-time gate stays authoritative.
        var difficultyCompletions = (await _difficultyProgress.GetAllForPlayerAsync(playerId, ct))
            .Where(p => p.CompletionCount > 0)
            .GroupBy(p => p.QuestId)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Difficulty).ToHashSet());

        // Owner 2026-06-12 — difficulty unlock is ZONE-scoped: a tier opens for a zone only once
        // EVERY node in it (battles AND boss) has ≥1 completion at the prior tier. Computed once
        // per zone; every node in the zone reports the same HighestUnlockedDifficulty.
        var zoneHighest = new Dictionary<(int Chapter, int ZoneIndex), QuestDifficulty>();
        // 0.5.7.0 — whether each zone's boss has been beaten at the difficulty asked for (Nightmare
        // included), for the client's zone and chapter ticks. The boss needs every other node cleared
        // first, so a beaten boss means the whole zone was done on that difficulty.
        var zoneSweptAtDifficulty = new Dictionary<(int Chapter, int ZoneIndex), bool>();

        // A node unlocks the next once the prerequisite has EVER been cleared (permanent latch) — so a
        // chapter-boss reset, which clears IsCleared back to false, never re-locks earned content.
        var unlockedQuestIds = progressByQuestId
            .Where(kv => kv.Value.HasEverCleared)
            .Select(kv => kv.Key)
            .ToHashSet();

        // nodes cleared in the CURRENT cycle (reset flips these back off). The zone-boss is
        // greyed until every non-boss sibling is in this set, mirroring the attempt-time re-lock gate.
        var clearedThisCycleIds = progressByQuestId
            .Where(kv => kv.Value.IsCleared)
            .Select(kv => kv.Key)
            .ToHashSet();

        var allDefs = _definitions.GetAll();

        foreach (var zone in allDefs.GroupBy(q => (q.Chapter, q.ZoneIndex)))
        {
            var highest = QuestDifficulty.Normal;
            foreach (var tier in GatedTiers)
            {
                var prior = DifficultyGates[tier]!.Value;
                bool zoneSwept = zone.All(n =>
                    difficultyCompletions.TryGetValue(n.Id, out var done) && done.Contains(prior));
                if (!zoneSwept) break;
                highest = tier;
            }
            zoneHighest[zone.Key] = highest;
            zoneSweptAtDifficulty[zone.Key] = zone.Any(n => n.IsBoss) && zone.Where(n => n.IsBoss).All(n =>
                progressByQuestId.TryGetValue(n.Id, out var bossProgress) && bossProgress.HasEverCleared);
        }
        var chapterZoneCounts = allDefs
            .GroupBy(q => q.Chapter)
            .ToDictionary(g => g.Key, g => g.Select(q => q.ZoneIndex).Distinct().Count());

        var result = new List<QuestAvailabilityResponse>();
        foreach (var quest in allDefs)
        {
            if (quest.PrerequisiteQuestId is not null
                && !unlockedQuestIds.Contains(quest.PrerequisiteQuestId))
                continue;

            progressByQuestId.TryGetValue(quest.Id, out var prog);

            // a zone boss is attemptable only once every non-boss node in its zone is cleared
            // IN THE CURRENT CYCLE (matches the attempt-time re-lock gate). After a reset the siblings are
            // no longer cleared-this-cycle, so the boss re-greys until the zone is fully re-run.
            bool isUnlocked = true;
            if (quest.IsBoss)
            {
                isUnlocked = allDefs
                    .Where(n => !n.IsBoss && n.Chapter == quest.Chapter && n.ZoneIndex == quest.ZoneIndex)
                    .All(n => clearedThisCycleIds.Contains(n.Id));
            }

            // effective (chapter+zone-scaled) cost at Normal as the card display baseline; the
            // client multiplies by the selected difficulty. XP preview is the MEAN of the per-energy roll
            // (the real grant rolls on attempt). The server recomputes authoritatively, so display-only.
            var effEnergy = ComputeEnergyCost(quest, QuestDifficulty.Normal);
            var effXp     = XpPreview(effEnergy);

            result.Add(new QuestAvailabilityResponse
            {
                Id                 = quest.Id,
                Name               = quest.Name,
                Chapter            = quest.Chapter,
                ZoneIndex          = quest.ZoneIndex,
                ZoneName           = quest.ZoneName,
                NodeIndex          = quest.NodeIndex,
                ZoneNodeCount      = allDefs.Count(n => n.Chapter == quest.Chapter && n.ZoneIndex == quest.ZoneIndex),
                NodeType           = quest.NodeType,
                BaseEnergyCost     = quest.BaseEnergyCost,
                EffectiveEnergyCost = effEnergy,
                EffectiveXpReward  = effXp,
                GoldReward         = quest.GoldReward,
                ExperienceReward   = quest.ExperienceReward,
                GemReward          = quest.GemReward,
                PrerequisiteQuestId = quest.PrerequisiteQuestId,
                CompletionCount    = prog?.CompletionCount ?? 0,
                LastCompletedAt    = prog?.LastCompletedAt,
                Progress           = prog?.Progress ?? _questConfig.NodeStartProgress,
                IsCleared          = prog?.IsCleared ?? false,
                IsBossNode         = quest.IsBoss,
                // Non-boss nodes that reach here have passed the prerequisite filter, so they are
                // attemptable. A boss additionally requires its whole zone to be depleted. Must be set
                // explicitly: the client disables Attempt when false.
                IsUnlocked         = isUnlocked,
                HighestUnlockedDifficulty = zoneHighest.TryGetValue((quest.Chapter, quest.ZoneIndex), out var zh)
                    ? zh.ToString()
                    : QuestDifficulty.Normal.ToString(),
                ZoneSwept          = zoneSweptAtDifficulty.TryGetValue((quest.Chapter, quest.ZoneIndex), out var zs) && zs,
                ChapterZoneCount   = chapterZoneCounts.TryGetValue(quest.Chapter, out var zc) ? zc : 0,
            });
        }
        return result;
    }

    // SECURITY (exploit audit 2026-06-14, finding I): serialize a player's concurrent attempts so the
    // depletion write can't lost-update (each attempt reading Progress=100), bypassing the
    // deplete→clear→reset throttle. Inner reward writes (MutateWithRetryAsync) ride this ambient tx.
    public async Task<QuestResultResponse> AttemptQuestAsync(
        Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default)
    {
        // Pacing runs before the lock and before anything is read or spent: an early click costs
        // one Redis round trip and nothing else.
        if (_pacer is not null && _questConfig.MinAttemptIntervalMs > 0)
        {
            var wait = await _pacer.TryBeginAsync(
                "quest", playerId, TimeSpan.FromMilliseconds(_questConfig.MinAttemptIntervalMs), ct);
            if (wait is { } left)
            {
                var fail = Fail(QuestFailureCode.TooFast, "Too fast. Your next attempt is ready in a moment.");
                fail.RetryAfterMs = Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds));
                return fail;
            }
        }
        return await _mutationLock.RunAsync(playerId, () => AttemptQuestCoreAsync(playerId, questId, difficulty, ct), ct);
    }

    private async Task<QuestResultResponse> AttemptQuestCoreAsync(
        Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default)
    {
        var quest = _definitions.GetById(questId);
        if (quest is null)
            return Fail(QuestFailureCode.QuestNotFound, "Quest not found.");

        // Verify node prerequisite has ever been cleared (permanent latch) — difficulty-agnostic.
        if (quest.PrerequisiteQuestId is not null)
        {
            var prereq = await _questProgress.GetAsync(playerId, quest.PrerequisiteQuestId, difficulty, ct);
            if (prereq is null || !prereq.HasEverCleared)
                return Fail(QuestFailureCode.PrerequisiteNotMet, "Prerequisite quest not yet cleared at this difficulty.");
        }

        // 2a. ZONE-BOSS GATE (T45; System 25 re-lock): a per-zone boss is only summonable once every
        //     non-boss node in its zone is cleared IN THE CURRENT CYCLE (IsCleared) — NOT the permanent
        //     HasEverCleared latch. So clearing the boss (which resets the zone, flipping siblings back to
        //     IsCleared=false) re-locks it until the zone is fully re-run again. Runs before any side
        //     effect (no energy spent on failure). The FORWARD prerequisite chain still uses
        //     HasEverCleared (below), so a reset never re-locks the next zone.
        if (quest.IsBoss)
        {
            foreach (var sibling in _definitions.GetAll())
            {
                if (sibling.IsBoss || sibling.Chapter != quest.Chapter || sibling.ZoneIndex != quest.ZoneIndex)
                    continue;
                var sibProg = await _questProgress.GetAsync(playerId, sibling.Id, difficulty, ct);
                if (sibProg is null || !sibProg.IsCleared)
                    return Fail(QuestFailureCode.ZoneBossLocked,
                        "Clear every node in this zone before challenging its boss.");
            }
        }

        // 2a'. 0.5.7.0 — while a boss battle waits for this boss at this difficulty, the boss node is
        //      the battle: the client's Attack becomes "Fight the boss". Refusing here (before any side
        //      effect) also means two battles can never wait for the same boss.
        if (quest.IsBoss && _bossBattles is not null
            && await _bossBattles.HasWaitingAsync(playerId, questId, difficulty, ct))
            return Fail(QuestFailureCode.BossBattleWaiting, "Your boss battle is waiting. Beat it first.");

        // 2b. T26 — a cleared (locked) node can't be attempted until the zone boss resets it. Per
        //     difficulty (triage node-depletion-per-difficulty): a clear at one difficulty never locks
        //     another. Fetched here (before any side effects) and reused for depletion at step 8.
        var progress = await _questProgress.GetAsync(playerId, questId, difficulty, ct);
        if (progress is not null && progress.IsCleared)
            return Fail(QuestFailureCode.NodeCleared,
                "This node is cleared at this difficulty — defeat the zone boss to reset it.");

        // 3. Verify difficulty gate — ZONE-scoped (owner 2026-06-12, supersedes the per-node gate):
        //    tier T is attemptable only once EVERY node in this node's zone (battles AND boss) has
        //    ≥1 completion at the previous tier. The attempted node always counts toward the sweep
        //    even when the provider has no sibling list (unit fixtures with a bare GetById).
        if (DifficultyGates[difficulty] is { } requiredDifficulty)
        {
            var zoneNodeIds = _definitions.GetAll()
                .Where(n => n.Chapter == quest.Chapter && n.ZoneIndex == quest.ZoneIndex)
                .Select(n => n.Id)
                .ToHashSet();
            zoneNodeIds.Add(quest.Id);

            var completedAtPrior = (await _difficultyProgress.GetAllForPlayerAsync(playerId, ct))
                .Where(p => p.Difficulty == requiredDifficulty && p.CompletionCount > 0)
                .Select(p => p.QuestId)
                .ToHashSet();

            if (!zoneNodeIds.IsSubsetOf(completedAtPrior))
                return Fail(QuestFailureCode.DifficultyLocked,
                    $"Complete every node in this zone on {requiredDifficulty} — boss included — to unlock {difficulty}.");
        }

        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null)
            return Fail(QuestFailureCode.PlayerNotFound, "Player not found.");
        if (player.IsBanned)
            return Fail(QuestFailureCode.PlayerBanned, "Account is banned.");

        // mastery loot modifiers (Hoard +% drop/gold, Discernment sigil-find).
        // Best-effort: a fetch failure falls back to neutral so the player still gets base rewards.
        MasteryLootModifiers lootMods;
        try { lootMods = await _mastery.GetLootModifiersAsync(playerId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { lootMods = new MasteryLootModifiers(1.0, 1.0, 1.0, 0.0); }

        // 5. Compute scaled energy cost + gold/gem rewards. Gold/gems keep the difficulty reward
        //    multiplier; XP is resource-derived and rolled AFTER the spend (see step 6b).
        float rewardMult  = RewardMultipliers[difficulty];
        int energyCost    = ComputeEnergyCost(quest, difficulty);
        // int32-overflow-audit Unit 2 — widen the gold computation to long so the now-long GoldGranted
        // DTO field realizes its headroom (gold scales with difficulty/Hoard over a no-reset lifetime).
        long goldReward   = (long)(quest.GoldReward * rewardMult * lootMods.HoardGoldMultiplier);

        // 6. Spend energy — if insufficient, return immediately with no side effects
        var spent = await _energy.SpendEnergyAsync(playerId, ResourceType.Energy, energyCost, ct);
        if (!spent)
            return Fail(QuestFailureCode.InsufficientEnergy, "Insufficient energy.");

        // 6b. XP earned scales with the energy just spent, level-independent.
        long xpReward = RollEnergyXp(energyCost);

        // 7. Apply rewards (energy committed — errors from here propagate as 500).
        // gold/XP go through the xmin-retry chokepoint so a simultaneous raid hit can't
        // last-write-wins this away. `player` is the same tracked instance, so later reads see the result.
        var levelUps = await _players.MutateWithRetryAsync(playerId, p =>
        {
            p.AddGold(goldReward);
            return p.AddExperience(xpReward, lvl => _stats.XpToNextLevel(lvl));
        }, ct);

        foreach (var newLevel in levelUps)
            await _stats.GrantLevelUpPointsAsync(playerId, newLevel, ct);

        // 8. Record per-node progress + deplete the node (difficulty-agnostic). Boss nodes deplete
        //    slower (more attempts to clear). Clearing (Progress→0) locks the node and unlocks the next.
        //    `progress` was fetched at step 2b (guaranteed not-cleared here).
        bool isNewProgress = progress is null;
        if (isNewProgress)
            progress = PlayerQuestProgress.Create(playerId, questId, difficulty, _questConfig.NodeStartProgress);
        bool wasCleared = progress!.IsCleared;
        progress.RecordCompletion();
        double depletion = quest.IsBoss
            ? _questConfig.BossDepletionPerAttempt
            : _questConfig.BattleDepletionPerAttempt;
        progress.Deplete(depletion);
        bool nodeJustCleared = !wasCleared && progress.IsCleared;

        if (isNewProgress)
            await _questProgress.CreateAsync(progress, ct);
        else
            await _questProgress.UpdateAsync(progress, ct);

        // 8b. T44/45 (revises T26) — completing a ZONE boss resets that boss's OWN ZONE back to fresh
        //     (the deplete→clear→boss→reset farming cycle, now zone-scoped not chapter-scoped).
        //     HasEverCleared is preserved so forward unlocks hold.
        bool zoneReset = false;
        if (quest.IsBoss && nodeJustCleared)
        {
            await ResetZoneAsync(playerId, quest.Chapter, quest.ZoneIndex, difficulty, progress, ct);
            zoneReset = true;
        }

        var diffProg = await _difficultyProgress.GetAsync(playerId, questId, difficulty, ct);
        bool isNewDiffProg = diffProg is null;
        if (isNewDiffProg)
            diffProg = PlayerQuestDifficultyProgress.Create(playerId, questId, difficulty);
        diffProg!.RecordCompletion();

        // Quest-boss gems (triage quest-boss-gem-on-every-hit, owner 2026-06-22): gems are a BOSS
        // COMPLETION reward, NOT a per-hit drip. The old grant fired on every successful attempt keyed
        // on the ever-incrementing CompletionCount (~40 grants per clear). Now: only on the just-cleared
        // transition of a boss node, a flat BossGemRewardAmount on a per-difficulty chance roll.
        // The referenceId is keyed by diffProg.CompletionCount (incremented just above, never reset by a
        // zone reset) so it's unique per clear-cycle and dedupes a retry of THIS grant call. Like every
        // quest attempt, a full re-attempt is a fresh clear (new CompletionCount) — not request-idempotent
        // by design. quest.GemReward is now vestigial for bosses (chance + amount come from QuestConfig).
        int gemsGranted = 0;
        // Chapter-scaled chance: rarer early, ramping to the per-difficulty goal at Ch6.
        double gemChance = quest.IsBoss && nodeJustCleared
            ? _questConfig.ResolveBossGemChance(quest.Chapter, difficulty.ToString())
            : 0.0;
        if (gemChance > 0 && _random.NextDouble() < gemChance)
        {
            int gemAward = _questConfig.BossGemRewardAmount;
            var referenceId = $"questbossgem:{questId}:{playerId}:{difficulty}:{diffProg.CompletionCount}";
            var granted = await _gems.GrantGemsAsync(
                playerId, gemAward, GemTransactionType.QuestReward, referenceId, ct);
            if (granted) gemsGranted = gemAward;
        }

        // 12. Process loot table. Discernment raises chance-drop rates (System 20 Slice 2) — fetch
        //     it once and pass it in; guaranteed drops are unaffected so this read can be skipped
        //     when there's nothing chance-based, but it's a cheap single read on a successful attempt.
        var itemsGranted = new List<ItemGrantDTO>();
        if (quest.LootTableId is not null)
        {
            var lootTable = _lootTables.GetById(quest.LootTableId);
            if (lootTable?.Difficulties is not null
                && lootTable.Difficulties.TryGetValue(difficulty.ToString(), out var diffLoot))
            {
                var stats = await _stats.GetStatsAsync(playerId, ct);
                long discernment = stats?.DiscernmentInvestment ?? 0;
                await ProcessQuestLootAsync(playerId, diffLoot, discernment,
                    lootMods.HoardDropMultiplier, lootMods.DiscernmentQualityChance, itemsGranted, ct);
            }
        }

        // 13. Sigil drop — ONLY from the zone's FINAL boss node, and ONLY on the
        //     attempt that CLEARS it. Every zone's boss is its last node by content
        //     convention; the explicit max-NodeIndex check guarantees a future mid-zone boss can never
        //     leak sigils.
        //
        //     PER CLEAR, NOT PER ATTEMPT. A boss node depletes 2.5 per attempt from 100, so clearing it
        //     takes 40 attempts. This block used to run on every successful attempt, which turned the
        //     15% rerun chance into 40 rolls: 6.00 sigils expected per clear, and at least one 99.85%
        //     of the time. The first-clear guarantee was worse than merely early — it fired on the
        //     first ATTEMPT, contradicting the rule System 25 states in its own comment below.
        //
        //     This is the same defect the quest-boss gem grant had ("~40 grants per clear", fixed
        //     2026-06-22 immediately above), left behind in the block beside it.
        CampaignBossBattleDto? bossBattle = null;
        bool isZoneFinalBoss = quest.IsBoss && nodeJustCleared;
        if (isZoneFinalBoss)
        {
            foreach (var n in _definitions.GetAll())
                if (n.Chapter == quest.Chapter && n.ZoneIndex == quest.ZoneIndex && n.NodeIndex > quest.NodeIndex)
                { isZoneFinalBoss = false; break; }
        }
        if (isZoneFinalBoss && quest.Sigils is not null
            && quest.Sigils.TryGetValue(difficulty.ToString(), out var sigilItemId))
        {
            bool dropSigil;

            if (!diffProg.FirstSigilDropped)
            {
                // the FIRST clear of this boss at this difficulty guarantees the sigil (100%).
                dropSigil = true;
                diffProg.MarkSigilDropped();
            }
            else
            {
                // Every later (rerun) clear: a flat chance. NOT Discernment-scaled and
                // NOT the per-boss SigilDropChance — the Sigils map's presence is the only enable.
                dropSigil = _random.NextDouble() < _questConfig.SigilRerunDropChance;
            }

            // 0.5.7.0 (owner, 2026-12-12): the sigil no longer drops straight into the bag. The clear
            // starts a boss battle that takes raid damage, and beating it gives the sigil. The drop
            // rules above are unchanged, so sigils are no easier to get. A sigil that summons no raid
            // has no boss to fight and drops as before.
            if (dropSigil)
            {
                if (_bossBattles is not null)
                    bossBattle = await _bossBattles.StartAsync(playerId, quest, difficulty, sigilItemId, ct);
                if (bossBattle is null)
                    await GrantItemAsync(playerId, sigilItemId, 1, itemsGranted, ct);
            }
        }

        // 14. Save difficulty progress (after sigil tracking)
        if (isNewDiffProg)
            await _difficultyProgress.CreateAsync(diffProg, ct);
        else
            await _difficultyProgress.UpdateAsync(diffProg, ct);

        // 14b. System 22 Phase A — mastery challenge counters + tier-up evaluation. BEST-EFFORT: the
        //      quest reward path is non-transactional by design, so a counter/leveling failure must
        //      never fail the attempt. Node/boss clears gate on the just-cleared transition (counted
        //      once per clear cycle). This is one of the two off-hot-path tier-up trigger points.
        try
        {
            await _mastery.RecordActivityAsync(playerId, MasteryActivityType.GoldEarned, goldReward, ct: ct);
            if (nodeJustCleared)
            {
                await _mastery.RecordActivityAsync(playerId, MasteryActivityType.QuestNodeCleared, 1, ct: ct);
                if (quest.IsBoss)
                    await _mastery.RecordActivityAsync(playerId, MasteryActivityType.QuestBossCleared, 1, ct: ct);
            }
            await _mastery.EvaluateTierUpsAsync(playerId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* best-effort — never break the attempt */ }

        // 14c. TICKET 46 — quest achievement counters + completion evaluation. BEST-EFFORT (same as the
        //      mastery block: the quest reward path is non-transactional, so this never fails the attempt).
        //      Mirrors the just-cleared gating. This is one of the two completion-evaluation trigger points.
        try
        {
            if (nodeJustCleared)
            {
                await _achievements.RecordProgressAsync(playerId, AchievementMetric.QuestNodesCleared, 1, ct: ct);
                if (quest.IsBoss)
                    await _achievements.RecordProgressAsync(playerId, AchievementMetric.QuestBossesCleared, 1, ct: ct);
            }
            // one zone-rerun per zone-boss clear (zoneReset fires on every boss clear, incl.
            // the first → cycle #1). Exactly-once per cycle via the boss node's CompletionCount.
            // The reference MUST carry the difficulty. `progress` is the per-DIFFICULTY row and each
            // difficulty clears its own zone boss at the same CompletionCount (40, 80, 120 ...), so
            // without it a Hard rerun produced a reference byte-identical to the Normal one — and the
            // exactly-once ledger does not merely dedupe, it SKIPS THE INCREMENT. Every rerun after the
            // first difficulty was silently lost, so the ladder counted the max across difficulties
            // instead of the sum. The boss-gem reference three blocks up already includes it.
            if (zoneReset)
                await _achievements.RecordZoneRerunAsync(playerId, quest.Chapter, quest.ZoneIndex,
                    $"zonererun:{quest.Chapter}:{quest.ZoneIndex}:{difficulty}:{progress.CompletionCount}", ct);
            await _achievements.EvaluateCompletionsAsync(playerId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* best-effort — never break the attempt */ }

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "QuestAttempt", null,
            $"Quest {questId} [{difficulty}] completed #{progress.CompletionCount}. Gold +{goldReward}, XP +{xpReward}, Gems +{gemsGranted}",
            null), ct);

        var energyPool = await _energy.GetPoolAsync(playerId, ResourceType.Energy, ct);

        return new QuestResultResponse
        {
            Success           = true,
            NewEnergyValue    = energyPool?.Live ?? 0,
            NewEnergyMax      = energyPool?.Max ?? 0,
            GoldGranted       = goldReward,
            ExperienceGranted = xpReward,
            GemsGranted       = gemsGranted,
            NewLevel          = player.Level,
            NewExperience     = player.Experience,
            NewGold           = player.Gold,
            CompletionCount   = progress.CompletionCount,
            Difficulty        = difficulty.ToString(),
            DifficultyColor   = DifficultyColors[difficulty],
            ItemsGranted      = itemsGranted,
            XpGained          = xpReward,
            CurrentLevelXp    = player.Experience,
            XpToNextLevel     = _stats.XpToNextLevel(player.Level),
            LevelsGained      = levelUps.Count,
            NodeProgress      = progress.Progress,
            NodeCleared       = progress.IsCleared,
            NodeJustCleared   = nodeJustCleared,
            ZoneReset         = zoneReset,
            BossBattle        = bossBattle,
        };
    }

    // T44/45 (revises T26) — reset every node in the boss's own (chapter, zoneIndex) back to fresh
    // (Progress→start, IsCleared→false). Called when a zone boss is cleared. HasEverCleared is
    // preserved on each node so forward unlocks survive. The just-cleared boss's own progress
    // instance is passed in to avoid a redundant re-fetch/retrack. Other zones in the chapter are
    // left untouched.
    private async Task ResetZoneAsync(
        Guid playerId, int chapter, int zoneIndex, QuestDifficulty difficulty,
        PlayerQuestProgress bossProgress, CancellationToken ct)
    {
        // Reset only THIS difficulty's rows — a Nightmare boss clear never resets the Normal track
        // (triage node-depletion-per-difficulty).
        foreach (var node in _definitions.GetAll())
        {
            if (node.Chapter != chapter || node.ZoneIndex != zoneIndex) continue;

            var p = node.Id == bossProgress.QuestId
                ? bossProgress
                : await _questProgress.GetAsync(playerId, node.Id, difficulty, ct);
            if (p is null) continue; // node never attempted at this difficulty → already fresh

            p.Reset(_questConfig.NodeStartProgress);
            await _questProgress.UpdateAsync(p, ct);
        }
    }

    private async Task ProcessQuestLootAsync(
        Guid playerId,
        Application.Models.LootTableDifficulty loot,
        long discernmentInvestment,
        double hoardDropMultiplier,
        double discernmentQualityChance,
        List<ItemGrantDTO> itemsGranted,
        CancellationToken ct)
    {
        // Discernment raises every chance-drop's effective rate, capped at MaxDropChance — but the
        // cap never *lowers* a base that's already high (a base 1.0 "always" drop stays 1.0). It only
        // bounds the boost on low-base drops. Guaranteed drops never pass through here.
        // Hoard +% drop rate stacks multiplicatively into the same scaled chance.
        double Scale(double baseChance)
        {
            double boosted = baseChance * (1 + discernmentInvestment * _questConfig.DiscernmentDropMultiplier) * hoardDropMultiplier;
            double cap = Math.Max(baseChance, _questConfig.MaxDropChance);
            return Math.Min(boosted, cap);
        }

        // Owner 2026-06-12 — chase-set curve: asymptotic Discernment bonus instead of the
        // per-point multiplier, so a 0.5% base reaches ~3.5% at 100k Discernment and can never
        // exceed base + RareDropMaxBonus (~5%). Hoard still multiplies inside that ceiling.
        double RareScale(double baseChance)
        {
            // Clamp FIRST: past RareDropDiscernmentCap the curve stops moving, so the chase has a stated
            // end instead of an asymptote. Guarding against <= 0 keeps a zero-Discernment player at base.
            double d = Math.Clamp((double)discernmentInvestment, 0.0, _questConfig.RareDropDiscernmentCap);
            double bonus = _questConfig.RareDropMaxBonus * (d / (d + _questConfig.RareDropDiscernmentHalfway));
            double cap = baseChance + _questConfig.RareDropMaxBonus;
            return Math.Min((baseChance + bonus) * hoardDropMultiplier, cap);
        }

        if (loot.GuaranteedDrops is not null)
        {
            foreach (var drop in loot.GuaranteedDrops)
                await GrantItemAsync(playerId, drop.ItemId, drop.Quantity, itemsGranted, ct);
        }

        if (loot.ChanceDrops is not null)
        {
            foreach (var drop in loot.ChanceDrops)
            {
                // RareScaling picks the asymptotic chase curve over the generic multiplier, the same
                // choice gear already had. A relic on the generic curve stops being a relic: 0.0005
                // base hits the 0.95 clamp at 63,300 Discernment.
                double rate = drop.RareScaling ? RareScale(drop.Chance) : Scale(drop.Chance);
                if (_random.NextDouble() < rate)
                {
                    // Discernment drop-quality: a successful roll upgrades a
                    // fired chance drop to its next-tier item (never a guaranteed drop).
                    var itemId = ResolveQualityUpgrade(drop.ItemId, discernmentQualityChance);
                    await GrantItemAsync(playerId, itemId, drop.Quantity, itemsGranted, ct);
                }
            }
        }

        // Magic drops — idempotent grant (duplicate = no-op).
        if (loot.MagicDrops is not null)
        {
            foreach (var drop in loot.MagicDrops)
            {
                if (_random.NextDouble() < Scale(drop.Chance))
                    await _magicService.GrantMagicAsync(playerId, drop.MagicId, ct);
            }
        }

        // Unit drops — idempotent grant.
        if (loot.UnitDrops is not null)
        {
            foreach (var drop in loot.UnitDrops)
            {
                if (_random.NextDouble() < Scale(drop.Chance))
                    await _legionService.GrantUnitAsync(playerId, drop.UnitId, ct);
            }
        }

        // Legion drops — idempotent grant.
        if (loot.LegionDrops is not null)
        {
            foreach (var drop in loot.LegionDrops)
            {
                if (_random.NextDouble() < Scale(drop.Chance))
                    await _legionService.GrantLegionAsync(playerId, drop.LegionId, ct);
            }
        }

        // Gear drops — idempotent upsert. (Discernment quality-upgrade for gear is deferred with the
        // raid-threshold loot work; current quest gear is the Orange-ceiling Pano set, no upgrade headroom.)
        if (loot.GearDrops is not null)
        {
            foreach (var drop in loot.GearDrops)
                if (_random.NextDouble() < (drop.RareScaling ? RareScale(drop.Chance) : Scale(drop.Chance)))
                    await _equipment.GrantGearAsync(playerId, drop.GearDefinitionId, drop.Quantity, ct);
        }
    }

    // resolve a fired chance-drop to its upgraded item on a successful
    // Discernment-quality roll. Returns the original id when there's no upgrade or the roll misses.
    private string ResolveQualityUpgrade(string itemId, double qualityChance)
    {
        if (qualityChance <= 0) return itemId;
        var def = _itemDefs.GetById(itemId);
        if (def is null || string.IsNullOrEmpty(def.UpgradesTo)) return itemId;
        return _random.NextDouble() < qualityChance ? def.UpgradesTo : itemId;
    }

    private async Task GrantItemAsync(
        Guid playerId, string itemDefId, int quantity,
        List<ItemGrantDTO> itemsGranted, CancellationToken ct)
    {
        var existing = await _inventory.GetAsync(playerId, itemDefId, ct);
        bool wasNewDistinct = existing is null;
        if (existing is not null)
        {
            existing.AddQuantity(quantity);
            await _inventory.UpdateAsync(existing, ct);
        }
        else
        {
            var newItem = PlayerInventoryItem.Create(playerId, itemDefId, quantity);
            await _inventory.CreateAsync(newItem, ct);
        }

        var def = _itemDefs.GetById(itemDefId);
        if (def is not null)
        {
            itemsGranted.Add(new ItemGrantDTO
            {
                ItemId   = itemDefId,
                ItemName = def.Name,
                Quantity = quantity,
                Rarity   = def.Rarity.ToString(),
                ArtKey   = def.ArtKey,
            });

            // TICKET 46 — Collector achievement (distinct-item count). Only recount when a NEW distinct
            // item was added (a quantity bump never changes the distinct count). The service recounts the
            // absolute distinct-owned total per Collector key, so re-granting never inflates. Best-effort.
            if (wasNewDistinct)
            {
                try { await _achievements.RecountCollectorCountersAsync(playerId, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { /* best-effort — never break the grant */ }
            }
        }
    }

    private static QuestResultResponse Fail(QuestFailureCode code, string reason)
        => new() { Success = false, FailureCode = code, FailureReason = reason };
}
