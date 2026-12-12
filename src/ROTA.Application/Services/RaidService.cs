using System.Text.Json;
using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

// BETA
public sealed class RaidService : IRaidService
{
    private static readonly IReadOnlyDictionary<RaidDifficulty, double> HpMultipliers =
        new Dictionary<RaidDifficulty, double>
        {
            [RaidDifficulty.Normal]    = 1.0,
            [RaidDifficulty.Hard]      = 1.4,
            [RaidDifficulty.Legendary] = 2.0,
            [RaidDifficulty.Nightmare] = 3.6,
        };

    // Participant caps per raid size (Personal cap=1 enforced by the access gate, not this map)
    private static readonly IReadOnlyDictionary<RaidSize, int> ParticipantCaps =
        new Dictionary<RaidSize, int>
        {
            [RaidSize.Personal] = 1,
            [RaidSize.Small]    = 10,
            [RaidSize.Medium]   = 25,
            [RaidSize.Large]    = 50,
            [RaidSize.Titanic]  = 250,
        };

    // Contribution tier multipliers — applied to ALL rewards
    private static readonly IReadOnlyDictionary<string, decimal> TierMultipliers =
        new Dictionary<string, decimal>
        {
            ["Legendary1"]  = 1.50m,
            ["Legendary2"]  = 1.25m,
            ["Legendary3"]  = 1.15m,
            ["Epic"]        = 1.10m,   // places 4 to 10
            ["Rare"]        = 1.00m,
            ["Participant"] = 1.00m,   // under the table's minimum share: full pay, but no gem roll
        };

    /// <summary>Places that earn a bonus. Everyone below them is paid as listed (owner, 2026-12-10).</summary>
    private const int BonusPlaces = 10;

    private static readonly IReadOnlyDictionary<RaidDifficulty, string> DifficultyColors =
        new Dictionary<RaidDifficulty, string>
        {
            [RaidDifficulty.Normal]    = "Green",
            [RaidDifficulty.Hard]      = "Yellow",
            [RaidDifficulty.Legendary] = "Red",
            [RaidDifficulty.Nightmare] = "Purple",
        };

    private readonly IActiveRaidRepository _raids;
    private readonly IRaidParticipantRepository _participants;
    private readonly IPlayerRepository _players;
    private readonly IPlayerResourceRepository _resources;
    private readonly IEnergyService _energy;
    private readonly IGemService _gems;
    private readonly IStatService _stats;
    private readonly IPlayerInventoryRepository _inventory;
    private readonly IItemDefinitionProvider _itemDefs;
    private readonly ILootTableProvider _lootTables;
    private readonly IAuditLogRepository _auditLog;
    private readonly IRaidDefinitionProvider _raidDefinitions;
    private readonly IRaidHitCache _hitCache;
    private readonly IEquipmentService _equipment;
    private readonly IRaidMagicRepository _raidMagics;
    private readonly IMagicDefinitionProvider _magicDefs;
    private readonly IMagicService _magicService;
    private readonly MagicConfig _magicConfig;
    // legion combat deps
    private readonly IPlayerLegionRepository        _playerLegions;
    private readonly IPlayerLegionSlotRepository    _legionSlots;
    private readonly IUnitDefinitionProvider        _unitDefs;
    private readonly ILegionDefinitionProvider      _legionDefs;
    private readonly LegionConfig                   _legionConfig;
    // commander gear
    private readonly IPlayerCommanderGearRepository _commanderGear;
    private readonly IGearDefinitionProvider        _gearDefs;
    // unit/legion drop grants
    private readonly ILegionService _legionService;
    // leaderboard write hooks
    private readonly ILeaderboardService _leaderboards;
    private readonly CombatConfig _combatConfig;
    private readonly IActionPacer? _pacer;   // patch 0.5.0 — least time between raid hits
    // Shared boss-gem reward rules (flat amount + chapter-scaled drop chance) — unified across quest
    // bosses and raid bosses. Lives in QuestConfig; raids read it for parity.
    private readonly QuestConfig _questConfig;
    private readonly RaidConfig _raidConfig;
    // Gauntlet combat amplifiers (trophies, off-cap auras, strikes, scoring).
    private readonly IPlayerGauntletTrophyRepository _trophyRepo;
    private readonly IGauntletContentProvider        _gauntletContent;
    private readonly IPlayerEventMagicRepository      _playerEventMagics;
    private readonly IPlayerMagicHonorRepository      _playerMagicHonors;
    private readonly IStrikeRepository                _strikes;
    private readonly IGauntletScoringService          _gauntletScoring;
    private readonly IGauntletBattalionService        _battalion;   // System 24 (D8) — Gauntlet strike power
    private readonly GauntletConfig                   _gauntletConfig;
    // per-Gauntlet-raid-defeat Token reward (credited inside the advisory-lock tx).
    private readonly IGauntletCurrencyRepository       _gauntletCurrency;
    // System 21 Slice 3b — guild raids: membership gate + contribution accrual; pooled-sigil summon.
    private readonly IGuildMembershipRepository _guildMemberships;
    private readonly IGuildEconomyRepository    _guildEconomy;
    // Ticket 50 — accepted-friend lookup for the FriendsOnly visibility tier in GetActiveRaidsAsync.
    private readonly IFriendshipRepository _friendships;
    // mastery challenge-counter hooks (enlisted in the advisory-lock tx).
    private readonly IMasteryService _mastery;
    // TICKET 46 — achievement metric hook (RaidCompletions, recorded on a kill inside the tx).
    private readonly IAchievementService _achievements;
    private readonly Random _random;

    public RaidService(
        IActiveRaidRepository raids,
        IRaidParticipantRepository participants,
        IPlayerRepository players,
        IPlayerResourceRepository resources,
        IEnergyService energy,
        IGemService gems,
        IStatService stats,
        IPlayerInventoryRepository inventory,
        IItemDefinitionProvider itemDefs,
        ILootTableProvider lootTables,
        IAuditLogRepository auditLog,
        IRaidDefinitionProvider raidDefinitions,
        IRaidHitCache hitCache,
        IEquipmentService equipment,
        IRaidMagicRepository raidMagics,
        IMagicDefinitionProvider magicDefs,
        IMagicService magicService,
        IOptions<MagicConfig> magicConfig,
        IPlayerLegionRepository playerLegions,
        IPlayerLegionSlotRepository legionSlots,
        IUnitDefinitionProvider unitDefs,
        ILegionDefinitionProvider legionDefs,
        IOptions<LegionConfig> legionConfig,
        IPlayerCommanderGearRepository commanderGear,
        IGearDefinitionProvider gearDefs,
        ILegionService legionService,
        ILeaderboardService leaderboards,
        IOptions<CombatConfig> combatConfig,
        IPlayerGauntletTrophyRepository trophyRepo,
        IGauntletContentProvider gauntletContent,
        IPlayerEventMagicRepository playerEventMagics,
        IPlayerMagicHonorRepository playerMagicHonors,
        IStrikeRepository strikes,
        IGauntletScoringService gauntletScoring,
        IOptions<GauntletConfig> gauntletConfig,
        IGauntletCurrencyRepository gauntletCurrency,
        IGuildMembershipRepository guildMemberships,
        IGuildEconomyRepository guildEconomy,
        IMasteryService mastery,
        IAchievementService achievements,
        IFriendshipRepository friendships,
        IGauntletBattalionService battalion,
        IOptions<QuestConfig> questConfig,
        IOptions<RaidConfig> raidConfig,
        Random? random = null,
        IActionPacer? pacer = null)
    {
        _pacer = pacer;
        _raids           = raids;
        _participants    = participants;
        _players         = players;
        _resources       = resources;
        _energy          = energy;
        _gems            = gems;
        _stats           = stats;
        _inventory       = inventory;
        _itemDefs        = itemDefs;
        _lootTables      = lootTables;
        _auditLog        = auditLog;
        _raidDefinitions = raidDefinitions;
        _hitCache        = hitCache;
        _equipment       = equipment;
        _raidMagics      = raidMagics;
        _magicDefs       = magicDefs;
        _magicService    = magicService;
        _magicConfig     = magicConfig.Value;
        _playerLegions   = playerLegions;
        _legionSlots     = legionSlots;
        _unitDefs        = unitDefs;
        _legionDefs      = legionDefs;
        _legionConfig    = legionConfig.Value;
        _commanderGear   = commanderGear;
        _gearDefs        = gearDefs;
        _legionService   = legionService;
        _leaderboards    = leaderboards;
        _combatConfig    = combatConfig.Value;
        _questConfig     = questConfig.Value;
        _raidConfig      = raidConfig.Value;
        _trophyRepo        = trophyRepo;
        _gauntletContent   = gauntletContent;
        _playerEventMagics = playerEventMagics;
        _playerMagicHonors = playerMagicHonors;
        _strikes           = strikes;
        _gauntletScoring   = gauntletScoring;
        _gauntletConfig    = gauntletConfig.Value;
        _gauntletCurrency  = gauntletCurrency;
        _guildMemberships  = guildMemberships;
        _guildEconomy      = guildEconomy;
        _mastery           = mastery;
        _achievements      = achievements;
        _friendships       = friendships;
        _battalion         = battalion;
        _random          = random ?? Random.Shared;
    }

    public async Task<IReadOnlyList<ActiveRaidResponse>> GetActiveRaidsAsync(
        Guid playerId, CancellationToken ct = default)
    {
        var allRaids = await _raids.GetAllActiveAsync(ct);

        // Ticket 50 — visibility TIERS replace the old IsPublic bool. The list is the set of raids
        // INDEXED for this caller. NOTE: "active raid" (alive + hittable by its GUID) is DISTINCT from
        // "listed raid" — a Private/GuildOnly/FriendsOnly raid is still joinable by id (the invite token),
        // it just doesn't appear in someone else's list. The id-join path is GetRaidByIdAsync.
        //
        // Tiers (a non-Personal raid in Active lifecycle, plus the caller's own raids):
        //   Public       → everyone
        //   GuildOnly    → members of the summoner's guild (compared in-memory off the Include-loaded
        //                  SummonedByPlayer.GuildId — zero extra per-raid queries)
        //   FriendsOnly  → the summoner's accepted friends
        //   own raid     → always visible to the summoner (so they can re-open/share their private summons)
        //
        // The caller's guildId + accepted-friend set are resolved ONCE here, before the in-memory filter.
        // Lootable/Looted raids never list (LifecycleState == Active gate).
        var callerMembership = await _guildMemberships.FindByPlayerAsync(playerId, ct);
        Guid? callerGuildId  = callerMembership?.GuildId;

        var acceptedFriends = await _friendships.ListForPlayerAsync(playerId, FriendshipStatus.Accepted, ct);
        var acceptedFriendIds = new HashSet<Guid>(acceptedFriends.Select(f => f.OtherSide(playerId)));

        // Gauntlet ladder stages (GauntletEventId != null) are EXCLUDED from the
        // regular list: they are Personal + caller-owned (so the own-raids branch would otherwise
        // surface them) but are accessed exclusively via GET /api/gauntlet/ladder. Excluding them
        // keeps the normal raid screen free of ladder clutter. (Join-by-id is unaffected — a Gauntlet
        // stage is solo + summoner-gated there too.) Guild raids likewise live on the guild screen.
        var activeRaids = allRaids
            .Where(r => r.GauntletEventId is null
                        && r.GuildId is null
                        && r.LifecycleState == RaidLifecycleState.Active
                        && (r.SummonedByPlayerId == playerId   // own raids always visible (any tier)
                            || (r.Size != RaidSize.Personal
                                && (r.Visibility == RaidVisibility.Public
                                    || (r.Visibility == RaidVisibility.GuildOnly
                                        && callerGuildId is not null
                                        && r.SummonedByPlayer?.GuildId == callerGuildId)
                                    || (r.Visibility == RaidVisibility.FriendsOnly
                                        && acceptedFriendIds.Contains(r.SummonedByPlayerId))))))
            .ToList();
        var result = new List<ActiveRaidResponse>(activeRaids.Count);
        var now = DateTimeOffset.UtcNow;

        foreach (var raid in activeRaids)
            result.Add(await MapToResponseAsync(raid, playerId, activeRaids.Count, now, ct));

        // also surface the caller's defeated raids with UNCLAIMED deferred rewards (Lootable), so
        // they can return and loot after leaving without claiming. Disjoint from the Active list above
        // (different lifecycle). Gauntlet/guild raids are excluded — those are claimed on their own screens.
        var lootable = await _raids.GetLootableUnclaimedForPlayerAsync(playerId, ct);
        if (lootable is not null)
            foreach (var raid in lootable)
                if (raid.GauntletEventId is null && raid.GuildId is null)
                    result.Add(await MapToResponseAsync(raid, playerId, raid.ParticipantCount, now, ct));

        return result;
    }

    // Shared ActiveRaidResponse projection — used by the list, get-by-id, and share paths so the
    // caller-stat mapping (YourTotalDamage/YourHitCount/YourCurrentTier) stays identical everywhere.
    // totalParticipants only feeds the (placeholder) live-tier computation. A caller that already
    // holds the participant row passes it, so a row deleted in the same call still maps.
    private async Task<ActiveRaidResponse> MapToResponseAsync(
        ActiveRaid raid, Guid callerId, int totalParticipants, DateTimeOffset now, CancellationToken ct,
        RaidParticipant? participant = null)
    {
        var definition = _raidDefinitions.GetById(raid.RaidDefinitionId);
        participant ??= await _participants.FindByRaidAndPlayerAsync(raid.Id, callerId, ct);

        // A defeated raid's clock no longer means anything; what expires now is the claim.
        var expiresAt = raid.LifecycleState == RaidLifecycleState.Lootable
            ? raid.ExpiresAt.AddDays(_raidConfig.LootClaimDays)
            : raid.ExpiresAt;

        return new ActiveRaidResponse
        {
            ActiveRaidId          = raid.Id,
            RaidDefinitionId      = raid.RaidDefinitionId,
            Name                  = definition?.Name ?? raid.RaidDefinitionId,
            CurrentHp             = raid.CurrentHp,
            MaxHp                 = raid.MaxHp,
            HpPercent             = raid.MaxHp > 0 ? (double)raid.CurrentHp / raid.MaxHp * 100.0 : 0,
            IsDefeated            = raid.IsDefeated,
            ExpiresAt             = expiresAt,
            TimerRemainingSeconds = (long)Math.Max(0, (expiresAt - now).TotalSeconds),
            SummonedByUsername    = raid.SummonedByPlayer?.Username ?? string.Empty,
            ParticipantCount      = raid.ParticipantCount,
            Joined                = participant is not null || raid.SummonedByPlayerId == callerId,
            YourTotalDamage       = participant?.TotalDamageDealt ?? 0,
            YourHitCount          = participant?.HitCount ?? 0,
            Tier                  = definition?.Tier ?? "Standard",
            Difficulty            = raid.Difficulty.ToString(),
            DifficultyColor       = DifficultyColors[raid.Difficulty],
            Size                  = raid.Size.ToString(),
            YourCurrentTier       = ComputeTier(participant?.TotalDamageDealt ?? 0, totalParticipants, participant, null),
            // Ticket 50 — visibility tier + lifecycle state on the wire; IsPublic kept as a derived
            // convenience (= Visibility == Public) so the currently-shipped client keeps working.
            Visibility            = raid.Visibility.ToString(),
            LifecycleState        = raid.LifecycleState.ToString(),
            IsPublic              = raid.Visibility == RaidVisibility.Public,
        };
    }

    // System 21 Slice 3b — the caller's guild's active raids (guild screen). Scoped to the caller's
    // guild_id; reuses the shared MapToResponseAsync projection. Returns empty when the caller is
    // guild-less (the guild is resolved server-side, never from client input).
    public async Task<IReadOnlyList<ActiveRaidResponse>> GetGuildRaidsAsync(
        Guid playerId, CancellationToken ct = default)
    {
        var membership = await _guildMemberships.FindByPlayerAsync(playerId, ct);
        if (membership is null)
            return Array.Empty<ActiveRaidResponse>();

        var allRaids = await _raids.GetAllActiveAsync(ct);
        var guildRaids = allRaids.Where(r => r.GuildId == membership.GuildId).ToList();
        var result = new List<ActiveRaidResponse>(guildRaids.Count);
        var now = DateTimeOffset.UtcNow;
        foreach (var raid in guildRaids)
            result.Add(await MapToResponseAsync(raid, playerId, guildRaids.Count, now, ct));

        // A defeated guild raid the caller has not looted yet stays on the guild screen — it is the
        // only place a guild raid is claimed.
        var lootable = await _raids.GetLootableUnclaimedForPlayerAsync(playerId, ct);
        foreach (var raid in lootable)
            if (raid.GuildId == membership.GuildId)
                result.Add(await MapToResponseAsync(raid, playerId, raid.ParticipantCount, now, ct));
        return result;
    }

    // System 21 Slice 3b — officer-gated guild-raid summon. Consumes 1 sigil from the guild pool
    // (atomic + balance-guarded — no overspend under concurrent summons) then creates a Large guild
    // raid stamped with guild_id. All members can then hit it (spending GuildStamina); rewards flow
    // through the existing contribution-tier engine + GuildMembership.ContributionTotal accrual.
    // KNOWN DEBT (accepted Phase-2 multi-step pattern): the pool debit and raid insert are not in one
    // DB transaction. The debit is atomic (no overspend); a crash between the two would, at worst, lose
    // one pooled sigil with no raid (favors the house, not exploitable) — never a free raid.
    public async Task<SummonGuildRaidResult> SummonGuildRaidAsync(
        Guid playerId, string raidDefinitionId, RaidDifficulty difficulty, CancellationToken ct = default)
    {
        var membership = await _guildMemberships.FindByPlayerAsync(playerId, ct);
        if (membership is null)
            return SummonGuildRaidResult.Fail(GuildRaidFailureCode.NotInGuild, "You are not a member of a guild.");
        if (membership.Rank < GuildRank.Officer)
            return SummonGuildRaidResult.Fail(GuildRaidFailureCode.PermissionDenied,
                "Only officers or the leader may summon a guild raid.");

        var definition = _raidDefinitions.GetById(raidDefinitionId);
        if (definition is null || !string.Equals(definition.Tier, "Guild", StringComparison.OrdinalIgnoreCase))
            return SummonGuildRaidResult.Fail(GuildRaidFailureCode.DefinitionNotFound,
                $"Guild raid '{raidDefinitionId}' not found.");

        long finalHp = (long)(definition.BaseHp * HpMultipliers[difficulty]);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(definition.TimerHours);
        // Large = participant cap 50 = the guild member cap, so every member can join the fight.
        var raid = ActiveRaid.Create(raidDefinitionId, playerId, finalHp, expiresAt, difficulty, RaidSize.Large);
        raid.LinkGuild(membership.GuildId);

        // Consume 1 pooled sigil — atomic + balance-guarded. referenceId ties the debit to this raid id.
        var poolRef = $"guildsummon:{raid.Id}";
        var spend = await _guildEconomy.TrySpendPoolAsync(membership.GuildId, 1, poolRef, ct);
        if (spend == GuildPoolSpendOutcome.Insufficient)
            return SummonGuildRaidResult.Fail(GuildRaidFailureCode.InsufficientPool,
                "The guild sigil pool is empty — donate sigils before summoning.");
        if (spend == GuildPoolSpendOutcome.AlreadyCharged)
            // Fresh raid id ⇒ this can't normally happen; treat defensively as a conflict.
            return SummonGuildRaidResult.Fail(GuildRaidFailureCode.Conflict, "Summon conflicted; retry.");

        await _raids.CreateAsync(raid, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "GuildRaidSummon", null,
            $"guild={membership.GuildId} raid={raid.Id} def={raidDefinitionId} [{difficulty}] hp={finalHp} sigilRef={poolRef}",
            null), ct);

        var poolBalance = await _guildEconomy.GetPoolBalanceAsync(membership.GuildId, ct);
        return SummonGuildRaidResult.Ok(new SummonRaidResponse
        {
            ActiveRaidId          = raid.Id,
            Name                  = definition.Name,
            MaxHp                 = raid.MaxHp,
            ExpiresAt             = raid.ExpiresAt,
            TimerRemainingSeconds = (long)(expiresAt - DateTimeOffset.UtcNow).TotalSeconds,
            Difficulty            = difficulty.ToString(),
            DifficultyColor       = DifficultyColors[difficulty],
            Size                  = RaidSize.Large.ToString(),
        }, poolBalance);
    }

    public async Task<SummonRaidResult> SummonRaidAsync(
        Guid playerId, string raidDefinitionId, RaidDifficulty difficulty,
        RaidSize size = RaidSize.Large, CancellationToken ct = default)
    {
        var definition = _raidDefinitions.GetById(raidDefinitionId);
        if (definition is null)
            return new SummonRaidResult
            {
                FailureCode   = SummonRaidFailureCode.DefinitionNotFound,
                FailureReason = $"Raid definition '{raidDefinitionId}' not found.",
            };

        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null)
            return new SummonRaidResult
            {
                FailureCode   = SummonRaidFailureCode.PlayerNotFound,
                FailureReason = "Player not found.",
            };

        if (definition.DevOnly && (player.Roles & (PlayerRoles.Developer | PlayerRoles.Admin)) == 0)
            return new SummonRaidResult
            {
                FailureCode   = SummonRaidFailureCode.DeveloperOnly,
                FailureReason = "Only a developer can summon this raid.",
            };

        // Personal raids use a solo-balanced HP pool; fall back to BaseHp when PersonalBaseHp is unset.
        long baseHp = size == RaidSize.Personal && definition.PersonalBaseHp > 0
            ? definition.PersonalBaseHp
            : definition.BaseHp;
        long finalHp = (long)(baseHp * _raidConfig.BaseHpMultiplierFor(raidDefinitionId)
            * HpMultipliers[difficulty] * _raidConfig.HpMultiplierFor(size));
        var expiresAt = DateTimeOffset.UtcNow.AddHours(definition.TimerHours);
        var raid = ActiveRaid.Create(raidDefinitionId, playerId, finalHp, expiresAt, difficulty, size);
        await _raids.CreateAsync(raid, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "RaidSummon", null,
            $"Summoned '{definition.Name}' [{difficulty}] [{size}] (id={raid.Id}). HP={raid.MaxHp}, expires={expiresAt:O}",
            null), ct);

        return new SummonRaidResult
        {
            Success  = true,
            Response = new SummonRaidResponse
            {
                ActiveRaidId          = raid.Id,
                Name                  = definition.Name,
                MaxHp                 = raid.MaxHp,
                ExpiresAt             = raid.ExpiresAt,
                TimerRemainingSeconds = (long)(expiresAt - DateTimeOffset.UtcNow).TotalSeconds,
                Difficulty            = difficulty.ToString(),
                DifficultyColor       = DifficultyColors[difficulty],
                Size                  = size.ToString(),
            },
        };
    }

    public async Task<ActiveRaidResponse?> GetRaidByIdAsync(
        Guid activeRaidId, Guid callerId, CancellationToken ct = default)
    {
        // Join-by-UID: the GUID is the access token, so the visibility TIER is NOT checked here.
        var raid = await _raids.FindByIdWithSummonerAsync(activeRaidId, ct);

        // Not resolvable at all: missing / deleted (repo already filters IsDeleted) / expired.
        if (raid is null || raid.IsDeleted || raid.ExpiresAt <= DateTimeOffset.UtcNow)
            return null;

        // Ticket 50 — a defeated raid is normally not joinable, BUT the summoner may resolve a Lootable
        // raid so the client can show the loot/dismiss screen. Looted raids resolve for no one (they've
        // been dismissed). Non-summoners still get null on any defeated raid.
        // TICKET-3-061126 — once the summoner has CLAIMED, the raid is gone for them too: a claimed
        // Lootable raid must not stay reachable by id (the list already drops it via RewardedAt).
        if (raid.IsDefeated)
        {
            bool summonerViewingLootable =
                raid.LifecycleState == RaidLifecycleState.Lootable && raid.SummonedByPlayerId == callerId;
            if (!summonerViewingLootable)
                return null;

            var callerParticipant = await _participants.FindByRaidAndPlayerAsync(activeRaidId, callerId, ct);
            if (callerParticipant is not null && callerParticipant.RewardsClaimed)
                return null;
        }

        // Don't leak someone else's Personal (solo) raid — only the summoner may resolve it.
        if (raid.Size == RaidSize.Personal && raid.SummonedByPlayerId != callerId)
            return null;

        return await MapToResponseAsync(raid, callerId, totalParticipants: 1, DateTimeOffset.UtcNow, ct);
    }

    public async Task<ShareRaidResult> ShareRaidAsync(
        Guid callerId, Guid activeRaidId, RaidVisibility visibility = RaidVisibility.Public,
        CancellationToken ct = default)
    {
        var raid = await _raids.FindByIdWithSummonerAsync(activeRaidId, ct);

        // Treat missing / deleted / defeated / expired uniformly as NotFound.
        if (raid is null || raid.IsDeleted || raid.IsDefeated || raid.ExpiresAt <= DateTimeOffset.UtcNow)
            return new ShareRaidResult
            {
                FailureCode   = ShareRaidFailureCode.NotFound,
                FailureReason = "Raid not found.",
            };

        if (raid.SummonedByPlayerId != callerId)
            return new ShareRaidResult
            {
                FailureCode   = ShareRaidFailureCode.NotSummoner,
                FailureReason = "Only the summoner can share this raid.",
            };

        if (raid.Size == RaidSize.Personal)
            return new ShareRaidResult
            {
                FailureCode   = ShareRaidFailureCode.CannotSharePersonal,
                FailureReason = "Personal raids are solo and cannot be shared.",
            };

        // Ticket 50 — there is no un-share path: sharing only moves between Public/GuildOnly/FriendsOnly.
        // A Private target is meaningless here (the raid is already effectively private when unshared);
        // coerce it to Public for back-compat with the no-body share call.
        if (visibility == RaidVisibility.Private)
            visibility = RaidVisibility.Public;

        // GuildOnly requires the summoner to actually be in a guild (resolved server-side, never trusted
        // from the client). Friends/Public have no such precondition.
        if (visibility == RaidVisibility.GuildOnly)
        {
            var membership = await _guildMemberships.FindByPlayerAsync(callerId, ct);
            if (membership is null)
                return new ShareRaidResult
                {
                    FailureCode   = ShareRaidFailureCode.NotInGuild,
                    FailureReason = "You must be in a guild to share a raid guild-only.",
                };
        }

        raid.ShareTo(visibility);
        await _raids.UpdateAsync(raid, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            callerId, "RaidShared", null,
            $"Shared raid {raid.Id} ({raid.RaidDefinitionId}) [{raid.Size}] to the [{visibility}] list.",
            null), ct);

        var response = await MapToResponseAsync(raid, callerId, totalParticipants: 1, DateTimeOffset.UtcNow, ct);
        return new ShareRaidResult { Success = true, Raid = response };
    }

    // Ticket 50 + T57 — per-PARTICIPANT loot CLAIM. T57 reverses T50's "rewards already granted on the
    // killing hit, Loot is a pure dismiss": rewards (gold/gems/stat-points/items) are now COMPUTED on the
    // killing hit but GRANTED here, when each participant presses Loot. XP/level-ups stay immediate at
    // kill. Each participant claims exactly once (RewardedAt latches), and a claimed participation is
    // not kept: the row is deleted in the same transaction as the grants, and the last claimant takes
    // the raid row with them. Gauntlet stages are the exception — the ladder reads its own history, so
    // they keep the older Lootable→Looted flip.
    public async Task<LootRaidResult> LootRaidAsync(
        Guid callerId, Guid activeRaidId, CancellationToken ct = default)
    {
        var raid = await _raids.FindByIdWithSummonerAsync(activeRaidId, ct);
        // Missing / deleted / fully dismissed (legacy Looted) → gone from the player's perspective.
        if (raid is null || raid.IsDeleted || raid.LifecycleState == RaidLifecycleState.Looted)
            return new LootRaidResult
            {
                FailureCode   = LootRaidFailureCode.NotFound,
                FailureReason = "Raid not found.",
            };

        // Must be defeated (Lootable) to claim — a still-Active raid can't be looted.
        if (raid.LifecycleState != RaidLifecycleState.Lootable)
            return new LootRaidResult
            {
                FailureCode   = LootRaidFailureCode.NotLootable,
                FailureReason = "This raid is still active — defeat it before looting.",
            };

        // Only a participant has rewards to claim.
        var participant = await _participants.FindByRaidAndPlayerAsync(activeRaidId, callerId, ct);
        if (participant is null)
            return new LootRaidResult
            {
                FailureCode   = LootRaidFailureCode.NotFound,
                FailureReason = "You did not take part in this raid.",
            };

        // Grant the deferred rewards exactly once. T57: gold + XP are NOT here — they were granted
        // on-hit (the killing hit). Loot grants EVERYTHING else: gems, stat-points, inventory items,
        // and the magic/unit/legion/gear collection drops.
        //
        // The claim is race- and crash-safe: the latch is a conditional UPDATE (rewarded_at IS NULL)
        // and every grant rides the SAME advisory-lock transaction (keyed on the participant row), so
        // two concurrent Loot presses serialize — the loser latches zero rows and grants nothing —
        // and a crash mid-grant rolls the latch back together with the rewards (nothing lost,
        // nothing duplicated). A re-press after a committed claim skips here via RewardsClaimed.
        if (!participant.RewardsClaimed)
        {
            var claimed = await _raids.AtomicWithAdvisoryLockAsync(participant.Id, async () =>
            {
                if (!await _participants.TryClaimRewardsAsync(participant.Id, DateTimeOffset.UtcNow, ct))
                    return false; // a concurrent claim won the latch — grant nothing, summary still returned

                if (participant.GemsEarned > 0)
                    await _gems.GrantGemsAsync(callerId, participant.GemsEarned,
                        GemTransactionType.RaidReward, $"raid:{raid.Id}:{callerId}", ct);
                if (participant.StatPointsEarned > 0)
                    await _stats.AddUnassignedPointsAsync(callerId, participant.StatPointsEarned, ct);
                if (!string.IsNullOrEmpty(participant.ItemsEarnedJson))
                {
                    var pendingItems = JsonSerializer.Deserialize<List<ItemGrantDTO>>(participant.ItemsEarnedJson)
                                       ?? new List<ItemGrantDTO>();
                    var throwaway = new List<ItemGrantDTO>();
                    foreach (var it in pendingItems)
                        await GrantInventoryItemAsync(callerId, it.ItemId, it.Quantity, throwaway, ct);
                }
                // deferred collection drops (idempotent grants).
                if (!string.IsNullOrEmpty(participant.PendingDropsJson))
                {
                    var drops = JsonSerializer.Deserialize<List<PendingDrop>>(participant.PendingDropsJson)
                                ?? new List<PendingDrop>();
                    foreach (var d in drops)
                    {
                        switch (d.Kind)
                        {
                            case "Magic":  await _magicService.GrantMagicAsync(callerId, d.Id, ct); break;
                            case "Unit":   await _legionService.GrantUnitAsync(callerId, d.Id, ct); break;
                            case "Legion": await _legionService.GrantLegionAsync(callerId, d.Id, ct); break;
                            case "Gear":   await _equipment.GrantGearAsync(callerId, d.Id, d.Quantity, ct); break;
                        }
                    }

                    var (attack, defense, discernment) = StatDrops(drops);
                    if (attack + defense + discernment > 0)
                        await _stats.AddCombatStatsAsync(callerId, attack, defense, discernment, ct);
                }

                await _auditLog.AppendAsync(AuditLog.Create(
                    callerId, "RaidLootClaimed", null,
                    $"Claimed deferred rewards for raid {raid.Id} ({raid.RaidDefinitionId}): " +
                    $"gems +{participant.GemsEarned}, SP +{participant.StatPointsEarned}.", null), ct);

                // The audit line above is the record; the row has nothing left to say.
                if (raid.GauntletEventId is null)
                    await _participants.DeleteAsync(participant.Id, ct);
                return true;
            }, ct);

            // In-memory only, for the response below — the durable latch was the conditional UPDATE.
            participant.MarkRewardsClaimed(DateTimeOffset.UtcNow);

            // Only the caller that WON the latch tidies up — its commit is what the queries below see.
            if (claimed)
            {
                if (raid.GauntletEventId is null)
                {
                    // The last claimant takes the raid with them. One conditional statement, so two
                    // claimants finishing together cannot both try.
                    await _raids.DeleteIfEmptyAsync(activeRaidId, ct);
                }
                else
                {
                    var allParticipants = await _participants.GetAllForRaidAsync(activeRaidId, ct);
                    var stillUnclaimed  = allParticipants.Any(p => p.RewardedAt == null);
                    if (!stillUnclaimed && raid.LifecycleState == RaidLifecycleState.Lootable)
                    {
                        raid.Loot();
                        await _raids.UpdateAsync(raid, ct);
                    }
                }
            }
        }

        var rewards  = BuildClaimedRewards(participant);
        var response = await MapToResponseAsync(raid, callerId, totalParticipants: raid.ParticipantCount, DateTimeOffset.UtcNow, ct, participant);
        return new LootRaidResult { Success = true, Raid = response, Rewards = rewards };
    }

    public async Task<IReadOnlyList<RaidParticipantRankDto>> GetParticipantsAsync(
        Guid activeRaidId, int top, CancellationToken ct = default)
    {
        if (top < 1)   top = 1;
        if (top > 100) top = 100;

        var rows = await _participants.GetTopByDamageAsync(activeRaidId, top, ct);
        var result = new List<RaidParticipantRankDto>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            result.Add(new RaidParticipantRankDto
            {
                Rank        = i + 1,
                PlayerId    = r.PlayerId,
                DisplayName = r.DisplayName,
                TotalDamage = r.TotalDamageDealt,
                HitCount    = r.HitCount,
            });
        }
        return result;
    }

    public async Task<RaidHitResult> HitRaidAsync(
        Guid playerId, Guid activeRaidId, int hitSize, string idempotencyKey,
        ResourceType? resource = null, CancellationToken ct = default)
    {
        // 1. Load raid — fast pre-check before any expensive work.
        var raid = await _raids.FindByIdAsync(activeRaidId, ct);
        if (raid is null)
            return HitFail(RaidHitFailureCode.RaidNotFound, "Raid not found.");

        // 2. Timer expired (pre-spend, no cost to player).
        if (raid.ExpiresAt <= DateTimeOffset.UtcNow)
            return HitFail(RaidHitFailureCode.RaidExpired,
                "The raid has faded into the void — no rewards, no stamina spent.");

        // 3. Already defeated (pre-spend, no cost to player).
        if (raid.IsDefeated)
            return HitFail(RaidHitFailureCode.RaidAlreadyDefeated,
                "The creature has already fallen. Your blade finds only silence — no stamina spent.");

        // 3a. Personal raid access gate — only the summoner may strike their own sigil raid.
        if (raid.Size == RaidSize.Personal && raid.SummonedByPlayerId != playerId)
            return HitFail(RaidHitFailureCode.AccessDenied,
                "This is a private raid. Only the summoner may strike it.");

        // 3a-guild. Guild raid access gate (System 21 Slice 3b) — only members of the owning guild may
        //           strike. Guild raids are non-Personal (Large), so the Personal gate above never applies.
        if (raid.GuildId is not null)
        {
            var striker = await _guildMemberships.FindByGuildAndPlayerAsync(raid.GuildId.Value, playerId, ct);
            if (striker is null)
                return HitFail(RaidHitFailureCode.AccessDenied,
                    "Only members of this guild may strike its raid.");
        }

        // 3b. Participant cap enforcement (pre-spend — no stamina cost on rejection).
        //     Personal raids are already gated above (access gate = effective cap of 1).
        //     A small over-cap race is acceptable — not security-critical.
        if (raid.Size != RaidSize.Personal)
        {
            var existingEntry = await _participants.FindByRaidAndPlayerAsync(activeRaidId, playerId, ct);
            if (existingEntry is null && raid.ParticipantCount >= ParticipantCaps[raid.Size])
                return HitFail(RaidHitFailureCode.RaidFull, "This raid is at its participant cap.");
        }

        // 4. Validate hit size BEFORE reserving the idempotency slot — a rejected request must not
        //    burn the client's key for 24h (the placeholder would answer every retry with
        //    "already in progress" until the TTL expired).
        // SECURITY (exploit audit 2026-06-14, finding B): the Gauntlet fork is a FLAT single strike
        // with hitSize-independent damage, so a multi-hit size would multiply the XP/gold reward basis
        // (staminaCost) for one strike. Force hitSize to 1 on the Gauntlet path.
        bool isGauntlet = raid.GauntletEventId is not null;
        if (isGauntlet && hitSize != 1)
            return HitFail(RaidHitFailureCode.InvalidHitSize, "Gauntlet strikes are always a single hit.");
        if (hitSize != 1 && hitSize != 5 && hitSize != 20)
            return HitFail(RaidHitFailureCode.InvalidHitSize, "Hit size must be 1, 5, or 20.");

        // Pacing: one hit per MinRaidHitIntervalMs per player, across all raids. It runs after the
        // cheap validation above and before anything is reserved, locked or spent, so an early click
        // costs one Redis round trip. A network retry of a hit that already landed can be answered
        // 429 here; the client waits and retries, and then gets the cached response below.
        if (_pacer is not null && _combatConfig.MinRaidHitIntervalMs > 0)
        {
            var wait = await _pacer.TryBeginAsync(
                "raidhit", playerId, TimeSpan.FromMilliseconds(_combatConfig.MinRaidHitIntervalMs), ct);
            if (wait is { } left)
            {
                var fail = HitFail(RaidHitFailureCode.TooFast, "Too fast. Your next hit is ready in a moment.");
                fail.RetryAfterMs = Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds));
                return fail;
            }
        }

        // 5. Atomic idempotency: reserve the slot (SET NX) or return cached response.
        //    Closes the check-then-set race from the previous GetAsync/SetAsync pattern.
        //    Audit fix: scope the cache key to THIS player + raid. The client-supplied key is a bare
        //    string (e.g. a per-session counter), so an unscoped "raidhit:{key}" let player B's "1"
        //    collide with player A's "1" — B's hit would silently return A's cached response. An empty
        //    key (no idempotency requested) gets a fresh GUID so successive hits never self-collide;
        //    an oversized key is hashed (deterministic, so retries still dedupe) to bound Redis keys.
        var clientKey = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey;
        if (clientKey.Length > 100)
            clientKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(clientKey)));
        var scopedKey = $"{playerId:N}:{activeRaidId:N}:{clientKey}";
        var (slotAcquired, existingResponse) = await _hitCache.TryAcquireSlotAsync(scopedKey, ct);
        if (!slotAcquired)
        {
            if (existingResponse is not null)
                return new RaidHitResult { Success = true, Response = existingResponse };
            // Concurrent in-flight duplicate. It used to answer RaidNotFound (404), which told the
            // client the raid was gone when it was only busy.
            return HitFail(RaidHitFailureCode.InProgress, "That strike is already being resolved.");
        }

        var definition = _raidDefinitions.GetById(raid.RaidDefinitionId)
            ?? throw new InvalidOperationException($"Raid definition '{raid.RaidDefinitionId}' not found.");

        // 6. Stamina cost — computed here so it's available for audit log and on-hit calcs
        //    even though the actual deduction happens inside the advisory-lock transaction.
        int staminaCost = hitSize * definition.StaminaCostPerHit;

        // 6b. Which pool pays. Guild raids: GuildStamina. World raids (owner, 2026-09-16): Stamina,
        //     Energy or GuildStamina, the player's pick, all at the same per-hit cost — so the XP and
        //     gold basis (staminaCost) is the same whichever pool drains. Everything else: Stamina.
        //     The Gauntlet spends Strikes and never reads this.
        bool isWorldRaid = string.Equals(definition.Tier, "World", StringComparison.OrdinalIgnoreCase);
        var pool = raid.GuildId is not null ? ResourceType.GuildStamina : resource ?? ResourceType.Stamina;
        bool poolAllowed = pool switch
        {
            ResourceType.Stamina      => raid.GuildId is null,
            ResourceType.GuildStamina => raid.GuildId is not null || isWorldRaid,
            ResourceType.Energy       => isWorldRaid,
            _                         => false,
        };
        if (!isGauntlet && !poolAllowed)
            return HitFail(RaidHitFailureCode.InvalidResource,
                isWorldRaid ? "World raids take Stamina, Energy or Guild Stamina."
                            : "This raid takes Stamina only.");

        // 6a. Gauntlet fork (System 16 Slice 4 / D6) — Gauntlet raids spend a FLAT 1 STRIKE per hit
        //     (hitSize forced to 1 at step 4) instead of a pool; non-Gauntlet raids spend `pool`.
        //     The debit happens inside the advisory-lock tx (atomic with the hit). isGauntlet is
        //     resolved at step 4.
        // Gauntlet strikes are a FLAT 1 ticket: hit sizes don't apply on the
        // Gauntlet fork, and strikeCost is only ever read on the Gauntlet (strike-spend) path.
        int strikeCost = 1;
        // SECURITY (exploit audit 2026-06-14, finding A — CRITICAL): key the strike-spend reference off
        // the SAME normalized scopedKey the Redis slot uses (empty→fresh GUID, oversized→SHA256), NOT the
        // raw client key. Otherwise a blank/constant IdempotencyKey produced a CONSTANT strikeRef while
        // the Redis layer (fresh GUID per blank key) let every hit proceed → SpendAsync returned
        // AlreadyCharged → full battalion damage for ZERO strikes (free ladder climb). scopedKey already
        // dedupes a genuine client retry at the Redis slot before SpendAsync is reached.
        string strikeRef = $"strikespend:{scopedKey}";

        // 7. Apply hit atomically.
        //    AtomicApplyHitAsync begins a PostgreSQL transaction then acquires an advisory
        //    lock on raidId (pg_advisory_xact_lock), which blocks any concurrent call for
        //    the same raid until the transaction ends.  After the lock is held the entity
        //    is reloaded from the DB so the loser always sees the winner's committed state
        //    (IsDefeated=true) and returns false before touching stamina.
        //
        //    Stamina spend is now INSIDE this transaction.  PlayerResourceRepository.AtomicUpdateAsync
        //    detects the ambient transaction and reuses it, so the stamina deduction and the
        //    raid damage commit or roll back together — no phantom stamina loss on crash.
        bool timerOnly           = raid.MaxHp == 0;
        bool raceCondition       = false;
        bool staminaInsufficient = false;
        bool strikesInsufficient = false;   // System 16 Slice 4 — Gauntlet strike spend failed
        bool guildStaminaInsufficient = false; // System 21 Slice 3b — guild-raid GuildStamina spend failed
        bool energyInsufficient  = false;   // World raid paid in Energy — spend failed
        bool strikeAlreadyLanded = false;   // this key's strike row exists: the hit already happened
        bool healthEmpty         = false;   // Health is at 0 on a raid that costs Health: no hit, nothing spent
        bool costsHealth         = RaidCostsHealth(isGauntlet, raid, definition);
        long offCapBonus       = 0;       // System 16 Slice 4 — off-cap Wrath/Blessing aura bonus
        long damageFinal         = 0;
        long finalHp             = 0;
        bool finalDefeated       = false;
        bool isCrit              = false;
        double appliedCritMult   = 1.0;
        bool procFired           = false;
        long procBonus           = 0;
        long magicProcBonus      = 0;
        var  magicProcs          = new List<MagicProcDTO>();
        double magicCritBonus    = 0.0; // flat crit-chance addition from CritChanceFlat magics
        long legionPowerTerm        = 0;   // scaled legion contribution added to preProc
        long wrathLegionBonus       = 0;   // System 22 — Wrath mastery's marginal legion power (display)
        double legionTagAffinityPercent = 0;   // best matching legion-vs-raid-tag bonus, % (display)
        string? legionTagAffinityMatch  = null; // which tag it matched on, for the combat log
        long bulwarkBonus           = 0;   // System 22 — Bulwark mastery's marginal guild-raid damage (display)
        long unitProcBonus          = 0;   // capped total unit-ability proc bonus
        var  unitProcs              = new List<MagicProcDTO>();
        bool commanderProcFired     = false;
        long commanderProcBonus     = 0;   // damage bonus from commander gear proc
        RaidParticipant? participantFinal = null;
        RaidRewards? rewards = null;
        long xpGained        = 0;   // int32-overflow-audit Unit 2 — widened (RaidHitResponse.XpGained is long)
        long goldGained      = 0;
        var  onHitDrops      = new List<ItemGrantDTO>();
        int  healthLost      = 0;
        // Running player totals after the hit (captured inside the lock; used to build the response).
        long newPlayerExperience = 0;
        int  newPlayerLevel      = 0;
        long newPlayerGold       = 0;

        async Task<bool> ApplyHitAsync(ActiveRaid lockedRaid)
        {
            // Re-check under lock — covers the window between the pre-spend check and now.
            if (lockedRaid.IsDefeated || lockedRaid.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                raceCondition = true;
                return false;
            }

            // An empty Health bar stops the hit (0.5.2.5). Checked before anything is spent, on every
            // raid that takes Health back. The drain below still clamps at 0, so the hit that empties
            // the bar lands; the next one is refused until Health refills.
            if (costsHealth
                && await _energy.GetCurrentEnergyAsync(playerId, ResourceType.Health, ct) <= 0)
            {
                healthEmpty = true;
                return false;
            }

            // Spend the action currency inside the advisory-lock transaction.
            // Gauntlet raids (System 16 Slice 4) spend STRIKES via the tx-safe StrikeRepository.SpendAsync
            // (it participates in this ambient tx, so the debit commits/rolls back atomically with the
            // hit and never touches the change tracker). Non-Gauntlet raids spend Stamina exactly as
            // before — AtomicUpdateAsync detects the ambient tx and participates in it, so a failed or
            // rolled-back hit also rolls back the spend. Only ONE currency is ever spent per hit.
            if (isGauntlet)
            {
                var strikeOutcome = await _strikes.SpendAsync(playerId, strikeCost, strikeRef, ct);
                if (strikeOutcome == StrikeSpendOutcome.Insufficient)
                {
                    strikesInsufficient = true;
                    return false;   // no stamina is spent on the Gauntlet path
                }
                // The strike row commits in the same transaction as the damage, so finding it means this
                // hit already landed. That happens when the replay slot is gone (it lives 10 minutes, or
                // the process stopped before caching the answer). Applying it again was a free strike.
                if (strikeOutcome == StrikeSpendOutcome.AlreadyCharged)
                {
                    strikeAlreadyLanded = true;
                    return false;
                }
            }
            else
            {
                // The chosen pool (step 6b) — GuildStamina on guild raids (System 21 Slice 3b, cost =
                // hit size since guild_raids.json sets StaminaCostPerHit=1), the player's pick on World
                // raids, Stamina elsewhere. Same tx-safe AtomicUpdateAsync path for all three, so the
                // debit commits/rolls back atomically with the hit. Strikes never apply.
                var spent = await _energy.SpendEnergyAsync(playerId, pool, staminaCost, ct);
                if (!spent)
                {
                    switch (pool)
                    {
                        case ResourceType.GuildStamina: guildStaminaInsufficient = true; break;
                        case ResourceType.Energy:       energyInsufficient       = true; break;
                        default:                        staminaInsufficient      = true; break;
                    }
                    return false;
                }
            }

            // Load player stats for the damage formula (after successful spend — skipped on failure).
            var player = await _players.FindByIdWithStatsAsync(playerId, ct)
                ?? throw new InvalidOperationException($"Player {playerId} not found after stamina spend.");

            // Compute effective stats — base + gear bonuses + conditional bonuses.
            var combat = await _equipment.GetEffectiveCombatDataAsync(
                playerId, player.Stats!.BaseAttack, player.Stats.BaseDefense, ct);

            // What the boss takes back. Best-effort drain inside the hit tx, clamped at 0. The empty-Health
            // gate at the top of ApplyHitAsync refuses the next hit once this reaches 0.
            int healthCost = _combatConfig.CapEarlyHealthCost(
                ComputeHealthCost(isGauntlet, lockedRaid, definition, hitSize,
                    player.Stats.BaseMaxHealth, combat.EffectiveDefense),
                player.Level);
            if (healthCost > 0)
                healthLost = await _energy.DrainAsync(playerId, ResourceType.Health, healthCost, ct);

            // mastery modifiers (combat: Wrath +% legion power, Bulwark +% guild-raid
            // damage; loot: Hoard +% gold). ONE mastery-state read for the whole hit; a mastery-less player
            // gets all-neutral → a byte-for-byte unchanged hit.
            var masteryMods = await _mastery.GetModifiersAsync(playerId, ct);

            var roll = await RollHitDamageAsync(
                playerId, activeRaidId, isGauntlet, player, combat, masteryMods,
                definition, hitSize, lockedRaid.GuildId, ct);
            var appliedMagics        = roll.AppliedMagics;
            damageFinal              = roll.Damage;
            isCrit                   = roll.IsCrit;
            appliedCritMult          = roll.CritMultiplier;
            procFired                = roll.ProcFired;
            procBonus                = roll.ProcBonus;
            magicProcBonus           = roll.MagicProcBonus;
            magicProcs.AddRange(roll.MagicProcs);
            magicCritBonus           = roll.MagicCritBonus;
            legionPowerTerm          = roll.LegionPowerTerm;
            wrathLegionBonus         = roll.WrathLegionBonus;
            legionTagAffinityPercent = roll.LegionTagAffinityPercent;
            legionTagAffinityMatch   = roll.LegionTagAffinityMatch;
            bulwarkBonus             = roll.BulwarkBonus;
            unitProcBonus            = roll.UnitProcBonus;
            unitProcs.AddRange(roll.UnitProcs);
            commanderProcFired       = roll.CommanderProcFired;
            commanderProcBonus       = roll.CommanderProcBonus;

            lockedRaid.TakeDamage(damageFinal);

            // Upsert participant — CreateAsync/UpdateAsync call SaveChanges on the shared
            // DbContext, flushing all tracked changes within the open transaction.
            var existingPart = await _participants.FindByRaidAndPlayerAsync(activeRaidId, playerId, ct);
            bool isNew = existingPart is null;
            if (isNew)
            {
                participantFinal = RaidParticipant.Create(activeRaidId, playerId);
                if (timerOnly) await _raids.AddParticipantAsync(activeRaidId, ct);
                else           lockedRaid.IncrementParticipantCount();
            }
            else
            {
                participantFinal = existingPart;
            }
            participantFinal!.RecordHit(damageFinal);

            // leaderboard write hook (inside advisory-lock tx).
            // Rides the same ambient transaction as RecordHit: the board increments and the
            // damage commit are atomic.  NOT reached on the Redis cached-replay path (the early-
            // return at step 4 fires before AtomicApplyHitAsync is entered).  No second damage
            // computation — damageFinal is the authoritative value already computed above.
            await _leaderboards.RecordRaidHitAsync(playerId, damageFinal, DateTimeOffset.UtcNow, ct);

            // mastery challenge counters (RaidHit + RaidDamageDealt), enlisted in
            // this advisory-lock tx exactly like the leaderboard hook. Replay-safe for free: the Redis
            // cached-replay early-return fires before AtomicApplyHitAsync is entered.
            await _mastery.RecordActivityAsync(playerId, MasteryActivityType.RaidHit, 1, ct: ct);
            await _mastery.RecordActivityAsync(playerId, MasteryActivityType.RaidDamageDealt, damageFinal, ct: ct);

            // (D) Gauntlet score update (System 16 Slice 4) — GAUNTLET RAIDS ONLY. Rides this ambient
            // advisory-lock tx (atomic with the hit/RecordHit). Reads nothing extra: damageFinal is the
            // authoritative value already accumulated into TotalDamageDealt above. No-op if the player
            // has no GauntletEntry (hasn't joined the event) — correct: you must join to be scored.
            // Non-Gauntlet hits never call it.
            if (lockedRaid.GauntletEventId is not null)
                await _gauntletScoring.UpdateScoreAsync(
                    playerId, lockedRaid.GauntletEventId.Value, damageFinal, DateTimeOffset.UtcNow, ct);

            if (isNew)
                await _participants.CreateAsync(participantFinal, ct);
            else
                await _participants.UpdateAsync(participantFinal, ct);

            // System 21 Slice 3b — accrue this hit's damage to the member's lifetime guild contribution
            // (the "damage dealt" metric), inside the advisory-lock tx (atomic with the hit/RecordHit).
            // Guild raids only; the access gate already required current membership, so this is a no-op
            // only in the rare race where the striker left the guild mid-hit.
            if (lockedRaid.GuildId is not null)
            {
                var contributor = await _guildMemberships.FindByGuildAndPlayerAsync(
                    lockedRaid.GuildId.Value, playerId, ct);
                if (contributor is not null)
                {
                    contributor.AddContribution(damageFinal);
                    await _guildMemberships.UpdateAsync(contributor, ct);
                    // guild-raid contribution mastery counter (enlisted in this tx).
                    await _mastery.RecordActivityAsync(
                        playerId, MasteryActivityType.GuildRaidContribution, damageFinal, ct: ct);
                }
            }

            // On-hit XP and gold — granted every hit, inside the advisory lock.
            // XP scales with STAMINA SPENT, not player level (level only raises XpToNextLevel). Owner
            // 2026-06-14: SUMMED per-stamina roll — each point of stamina independently rolls Uniform
            // [min, max] and the rolls are summed (batching-invariant, tight spread ⇒ ~50 on a 20-stamina
            // hit). Defaults [1.0, 5.0]. Quests run the same model over energy (QuestService.RollEnergyXp).
            // A World-raid hit paid with Energy earns Energy's quest rate, not Stamina's (owner,
            // 2026-11-16), so a point of Energy is worth the same XP wherever it is spent.
            bool energyPaid = !isGauntlet && pool == ResourceType.Energy;
            xpGained = Math.Max(1L, ResourceReward.RollSummed(
                _random, staminaCost,
                energyPaid ? _combatConfig.EnergyHitXpPerPointMin : _combatConfig.XpPerStaminaRollMin,
                energyPaid ? _combatConfig.EnergyHitXpPerPointMax : _combatConfig.XpPerStaminaRollMax));
            // Gold mirrors the XP roll — staminaCost × Uniform[min,max] (default 3-8/stamina).
            double goldMin  = _combatConfig.GoldPerStaminaRollMin;
            double goldMax  = _combatConfig.GoldPerStaminaRollMax;
            double goldRoll = goldMin + _random.NextDouble() * (goldMax - goldMin);
            // Hoard +% gold (global). Applied to the on-hit gold; the GoldEarned
            // mastery counter below then reflects the boosted amount. Neutral (×1.0) for non-Hoard players.
            goldGained = Math.Max(1, (long)Math.Round(staminaCost * goldRoll * masteryMods.Loot.HoardGoldMultiplier));

            // GoldProc and XpProc magics — modify grants before they're applied.
            // Stacks=false: only the first proc of that effectType is applied per hit.
            bool goldProcFired = false;
            bool xpProcFired   = false;
            foreach (var rm in appliedMagics)
            {
                var mDef = _magicDefs.GetById(rm.MagicDefinitionId);
                if (mDef is null) continue;

                if (mDef.EffectType == MagicEffectType.GoldProc)
                {
                    if (!mDef.Stacks && goldProcFired) continue;
                    if (_random.NextDouble() < mDef.ProcChance)
                    {
                        goldGained    += (long)(mDef.ProcAmount * goldGained);
                        goldProcFired  = true;
                    }
                }
                else if (mDef.EffectType == MagicEffectType.XpProc)
                {
                    if (!mDef.Stacks && xpProcFired) continue;
                    if (_random.NextDouble() < mDef.ProcChance)
                    {
                        xpGained    = Math.Max(1L, (long)Math.Round(xpGained * mDef.ProcAmount));
                        xpProcFired = true;
                    }
                }
            }

            // xmin-retry chokepoint: a simultaneous quest completion writing the same players
            // row no longer loses this hit's gold/XP (or vice versa). Same tracked instance as
            // `player`, so the response totals below reflect the committed values.
            var hitLevelUps = await _players.MutateWithRetryAsync(playerId, pl =>
            {
                var ups = pl.AddExperience(xpGained, lvl => _stats.XpToNextLevel(lvl));
                pl.AddGold(goldGained);
                return ups;
            }, ct);

            // On-hit drops: straight into the bag, not held for Loot. One roll per point spent, like XP, so
            // a x20 hit is worth exactly twenty x1 hits.
            if (!isGauntlet)
                foreach (var (drop, quantity) in RollOnHitDrops(definition, raid.Difficulty, staminaCost, masteryMods.Loot.HoardDropMultiplier))
                {
                    await _inventory.AddAsync(playerId, drop.ItemId, quantity, ct);
                    BuildItemGrantDTO(drop.ItemId, quantity, onHitDrops);
                }

            // gold-earned mastery counter (on-hit gold, enlisted in this tx).
            await _mastery.RecordActivityAsync(playerId, MasteryActivityType.GoldEarned, goldGained, ct: ct);

            // Fire level-up side effects for each level gained (mirrors DistributeKillRewardsAsync)
            foreach (var newLevel in hitLevelUps)
                await _stats.GrantLevelUpPointsAsync(playerId, newLevel, ct);

            // Kill detection and reward distribution — fully inside the advisory lock.
            // On a killing hit, these kill rewards stack on top of the on-hit grant above.
            // World raids are a timer-only ladder and intentionally carry MaxHp == 0. Their CurrentHp == 0
            // is the resting state, not a death, so the kill gate must require a real health pool.
            bool isKill = lockedRaid.CanBeKilledByDamage();
            if (isKill)
            {
                lockedRaid.MarkDefeated();

                // RaidKill mastery counter for the killer (caller). Idempotent via a
                // per-(raid,player) referenceId so a re-processed kill never double-counts; enlisted in this tx.
                await _mastery.RecordActivityAsync(
                    playerId, MasteryActivityType.RaidKill, 1, $"mastery:kill:{activeRaidId}:{playerId}", ct);

                // TICKET 46 — RaidCompletions achievement counter for the killer, mirroring the mastery
                // kill hook. Idempotent via the same per-(raid,player) referenceId; enlisted in this tx.
                await _achievements.RecordProgressAsync(
                    playerId, AchievementMetric.RaidCompletions, 1, $"ach:raidkill:{activeRaidId}:{playerId}", ct);

                // Owner 2026-09-03 — the PER-RAID clear ladder, alongside the global tally above. The
                // referenceId carries the active-raid id (unique per spawn) and the player, so one kill
                // advances each tier exactly once even if this block is re-entered; the ladder is routed
                // by raid DEFINITION id, so every spawn of the same raid feeds the same chain.
                await _achievements.RecordRaidClearAsync(
                    playerId, lockedRaid.RaidDefinitionId, $"ach:raidclear:{activeRaidId}:{playerId}", ct);

                // per-Gauntlet-raid-defeat reward. GAUNTLET RAIDS ONLY (gated on
                // GauntletEventId). Gauntlet raids are Personal/solo, so the killer is the lone
                // contributor — credit playerId. Both grants ride THIS advisory-lock tx (atomic with
                // the kill / MarkDefeated) and are plain append CreateAsync (EF Add+SaveChanges, no
                // ChangeTracker.Clear — tx-safe inside the lock). Each is guarded by a ReferenceExists
                // pre-check against a per-(raid,player) referenceId so a re-processed kill (e.g. a
                // crashed-then-retried hit that re-enters this block) never double-credits — the same
                // money-bug discipline as the settlement payout.
                if (lockedRaid.GauntletEventId is not null)
                {
                    var strikeDefeatRef = $"gauntletdefeat:{activeRaidId}:{playerId}:strikes";
                    if (!await _strikes.ReferenceExistsAsync(
                            playerId, StrikeTransactionType.RaidDefeat, strikeDefeatRef, ct))
                    {
                        await _strikes.CreateAsync(StrikeTransaction.Create(
                            playerId, _gauntletConfig.StrikesPerDefeat,
                            StrikeTransactionType.RaidDefeat, strikeDefeatRef), ct);
                    }

                    var tokenDefeatRef = $"gauntletdefeat:{activeRaidId}:{playerId}:token";
                    if (!await _gauntletCurrency.ReferenceExistsAsync(
                            playerId, GauntletCurrency.Token,
                            GauntletCurrencyTransactionType.RaidDefeatReward, tokenDefeatRef, ct))
                    {
                        await _gauntletCurrency.CreateAsync(GauntletCurrencyTransaction.Create(
                            playerId, GauntletCurrency.Token, 1,
                            GauntletCurrencyTransactionType.RaidDefeatReward, tokenDefeatRef), ct);
                    }

                    // record the ladder-stage defeat (the PRIMARY ranking metric: highest
                    // stage completed). Atomic GREATEST in SQL, rides this advisory-lock tx;
                    // naturally idempotent (a re-processed kill can never raise the peak twice).
                    var stageDef = _gauntletContent.GetGauntletRaidByDefinitionId(lockedRaid.RaidDefinitionId);
                    if (stageDef is not null)
                        await _gauntletScoring.RecordStageDefeatAsync(
                            playerId, lockedRaid.GauntletEventId.Value, stageDef.LadderStage, ct);
                }

                // GetAllForRaidAsync sees the participant saved above (same tx).
                var allParticipants = await _participants.GetAllForRaidAsync(activeRaidId, ct);
                // System 22 Phase A follow-up — Hoard scales the KILLER's chance-based threshold drops
                // (item/magic/unit/legion). masteryMods is the killer's, already loaded once above inside
                // this lock, so no extra per-hit read. The Gauntlet never drops threshold loot, but it
                // also gets no Hoard scaling here (neutral 1.0) for safety.
                double killerHoardDrop = isGauntlet ? 1.0 : masteryMods.Loot.HoardDropMultiplier;
                rewards = await DistributeKillRewardsAsync(
                    playerId, player, lockedRaid, definition, allParticipants, killerHoardDrop, ct);
            }

            // Capture running totals after on-hit grant + any kill rewards (player mutated in both).
            newPlayerExperience = player.Experience;
            newPlayerLevel      = player.Level;
            newPlayerGold       = player.Gold;

            finalHp       = lockedRaid.CurrentHp;
            finalDefeated = lockedRaid.IsDefeated;
            return true;
        }

        // A World raid has no shared health to protect, so its players hit side by side instead of queueing.
        var applied = timerOnly
            ? await _raids.AtomicApplyTimerHitAsync(activeRaidId, playerId, ApplyHitAsync, ct)
            : await _raids.AtomicApplyHitAsync(activeRaidId, ApplyHitAsync, ct);

        // 8. Handle failure outcomes.
        //    Stamina is deducted inside the advisory-lock transaction, so rollback (race or error)
        //    also rolls back the spend — no refund is needed.
        if (!applied)
        {
            if (healthEmpty)
                return HitFail(RaidHitFailureCode.HealthEmpty, "You're out of Health. Wait for it to refill.");

            if (staminaInsufficient)
                return HitFail(RaidHitFailureCode.InsufficientStamina, "Insufficient stamina.");

            // Gauntlet strike spend rolled back with the tx; no damage, no score.
            if (strikesInsufficient)
                return HitFail(RaidHitFailureCode.InsufficientStrikes, "Insufficient strikes.");

            if (strikeAlreadyLanded)
                return HitFail(RaidHitFailureCode.InProgress, "That strike already landed.");

            // System 21 Slice 3b — guild-raid GuildStamina spend rolled back with the tx; no damage.
            if (guildStaminaInsufficient)
                return HitFail(RaidHitFailureCode.InsufficientGuildStamina, "Insufficient guild stamina.");

            if (energyInsufficient)
                return HitFail(RaidHitFailureCode.InsufficientEnergy, "Insufficient energy.");

            return raceCondition
                ? HitFail(RaidHitFailureCode.RaidAlreadyDefeated,
                    "The creature fell just before your strike landed. The battle is over.")
                : HitFail(RaidHitFailureCode.RaidNotFound,
                    "Raid no longer available.");
        }

        // 9. Audit the successful hit.
        string critSuffix      = isCrit ? $" CRIT x{appliedCritMult:F2}" : string.Empty;
        string procSuffix      = procFired ? $" PROC +{procBonus}" : string.Empty;
        string magicSuffix     = magicProcBonus > 0 ? $" MAGIC +{magicProcBonus}({magicProcs.Count})" : string.Empty;
        string legionSuffix    = legionPowerTerm > 0 ? $" LEGION +{legionPowerTerm}" : string.Empty;
        string unitSuffix      = unitProcBonus  > 0 ? $" UNITPROC +{unitProcBonus}({unitProcs.Count})" : string.Empty;
        string commanderSuffix = commanderProcFired ? $" CMDR +{commanderProcBonus}" : string.Empty;
        // Gauntlet off-cap aura + strike-spend audit suffixes (Gauntlet raids only).
        string offCapSuffix    = offCapBonus > 0 ? $" OFFCAP +{offCapBonus}" : string.Empty;
        string strikeSuffix    = isGauntlet ? $" STRIKES -{strikeCost}" : $" {pool.ToString().ToUpperInvariant()} -{staminaCost}";
        await _auditLog.AppendAsync(AuditLog.Create(
            playerId, "RaidHit", null,
            $"Hit raid {activeRaidId} ({definition.Name}) [{raid.Difficulty}] for {damageFinal} dmg (x{hitSize}){critSuffix}{procSuffix}{magicSuffix}{legionSuffix}{unitSuffix}{commanderSuffix}{offCapSuffix}{strikeSuffix}. " +
            $"HP: {finalHp}/{raid.MaxHp}. Kill: {finalDefeated}",
            null), ct);

        // The hit response's stamina fields report the pool that actually decremented (GuildStamina
        // on guild raids, the player's pick on World raids) — otherwise the bar for the drained pool
        // appears frozen until a profile re-fetch. ResourceSpent names it for the client.
        var newStaminaValue = await _energy.GetCurrentEnergyAsync(playerId, pool, ct);
        var staminaResource = await _resources.GetAsync(playerId, pool, ct);
        int newStaminaMax   = staminaResource?.MaxValue ?? 0;
        // Health is drained per hit; surface the live value/max so the client can patch the
        // health bar without a profile re-fetch (otherwise it freezes after the first hit).
        var newHealthValue  = await _energy.GetCurrentEnergyAsync(playerId, ResourceType.Health, ct);
        var healthResource  = await _resources.GetAsync(playerId, ResourceType.Health, ct);
        int newHealthMax    = healthResource?.MaxValue ?? 0;
        string callerTier   = rewards?.ContributionTier ?? "Participant";
        // post-spend Strike balance (0 for non-Gauntlet raids; they spend Stamina).
        long newStrikeBalance = isGauntlet ? await _strikes.GetBalanceAsync(playerId, ct) : 0;

        var response = new RaidHitResponse
        {
            Success         = true,
            DamageDealt     = damageFinal,
            CurrentHp       = finalHp,
            MaxHp           = raid.MaxHp,
            HpPercent       = raid.MaxHp > 0 ? (double)finalHp / raid.MaxHp * 100.0 : 0,
            IsDefeated      = finalDefeated,
            YourTotalDamage = participantFinal!.TotalDamageDealt,
            YourHitCount    = participantFinal.HitCount,
            NewStaminaValue = newStaminaValue,
            NewStaminaMax   = newStaminaMax,
            ResourceSpent   = pool.ToString(),
            NewHealthValue  = newHealthValue,
            NewHealthMax    = newHealthMax,
            HealthLost      = healthLost,
            Rewards         = rewards,
            ExpiresAt       = raid.ExpiresAt,
            Difficulty      = raid.Difficulty.ToString(),
            DifficultyColor = DifficultyColors[raid.Difficulty],
            YourCurrentTier = callerTier,
            OnHitDrops      = onHitDrops,
            XpGained        = xpGained,
            GoldGained      = goldGained,
            // Running totals after this hit (incl. any kill rewards) so the client header/state can
            // reflect the new XP/level/gold without a profile re-fetch on the hot hit path.
            NewPlayerExperience = newPlayerExperience,
            NewPlayerLevel      = newPlayerLevel,
            NewPlayerGold       = newPlayerGold,
            IsCrit          = isCrit,
            CritMultiplier  = appliedCritMult,
            ProcFired       = procFired,
            ProcBonus       = procBonus,
            MagicProcBonus  = magicProcBonus,
            MagicProcs      = magicProcs,
            MagicCritBonus  = magicCritBonus,
            LegionPower          = legionPowerTerm,
            UnitProcBonus        = unitProcBonus,
            UnitProcs            = unitProcs,
            CommanderProcFired   = commanderProcFired,
            CommanderProcBonus   = commanderProcBonus,
            // Gauntlet amplifier surfacing (0 on non-Gauntlet raids).
            OffCapAuraBonus      = offCapBonus,
            NewStrikeBalance     = newStrikeBalance,
            // mastery combat surfacing (0 when no Wrath legion bonus / non-guild raid).
            WrathLegionBonus     = wrathLegionBonus,
            LegionTagAffinityPercent = legionTagAffinityPercent,
            LegionTagAffinityMatch   = legionTagAffinityMatch,
            BulwarkBonus         = bulwarkBonus,
        };

        // 10. Store the completed response — replaces the "pending" placeholder. Uses the same
        //     player+raid-scoped key reserved in step 4.
        await _hitCache.StoreResultAsync(scopedKey, response, ct);

        return new RaidHitResult { Success = true, Response = response };
    }

    // One hit's damage: the RNG band, character base, legion (trophy, tag affinity, PowerScaling), gear
    // procs, magic procs, unit procs, the commander proc, crit, then flat damage. Raids call it inside
    // their advisory lock; campaign boss battles call it through RollCampaignBossDamageAsync with no raid
    // (no applied magics, no guild). The order of the random draws is the order raids have always used.
    private async Task<HitDamageRoll> RollHitDamageAsync(
        Guid playerId, Guid? raidId, bool isGauntlet, Player player, EffectiveCombatData combat,
        MasteryModifiers masteryMods, RaidDefinition definition, int hitSize, Guid? guildId,
        CancellationToken ct)
    {
        long damageFinal              = 0;
        bool isCrit                   = false;
        double appliedCritMult        = 1.0;
        bool procFired                = false;
        long procBonus                = 0;
        long magicProcBonus           = 0;
        var  magicProcs               = new List<MagicProcDTO>();
        double magicCritBonus         = 0.0;
        long legionPowerTerm          = 0;
        long wrathLegionBonus         = 0;
        double legionTagAffinityPercent = 0;
        string? legionTagAffinityMatch  = null;
        long bulwarkBonus             = 0;
        long unitProcBonus            = 0;
        var  unitProcs                = new List<MagicProcDTO>();
        bool commanderProcFired       = false;
        long commanderProcBonus       = 0;

        var multiplier = 0.85 + _random.NextDouble() * 0.30; // uniform [0.85, 1.15]

        // Gauntlet FULL-REPLACE: the strike-damage base IS battalion power × the
        // RNG band (owner decision — NO character base, legion, procs, trophy, auras, or PowerScaling).
        // Crit still applies below; every additive block further down is gated off for the Gauntlet.
        long battalionPower = isGauntlet
            ? await _battalion.ComputePowerAsync(playerId, combat.EffectiveAttack, combat.EffectiveDefense, ct)
            : 0L;

        // Applied magics are read ONCE, here, because a FlatAttackAura has to reach baseValue
        // below while the damage-proc loop further down needs the same list. Still inside the
        // advisory lock, so the "we see the current applied-magic list" guarantee is unchanged.
        var appliedMagics = isGauntlet || raidId is null
            ? (IReadOnlyList<RaidMagic>)System.Array.Empty<RaidMagic>()
            : await _raidMagics.GetForRaidAsync(raidId.Value, ct);

        // FlatAttackAura (pinnacle-only) — always-on flat Attack for EVERY hit on this raid, not
        // just the applier's. It enters through Attack rather than as a damage bonus, so it flows
        // through (ATK x 4 + DEF) x hitSize exactly like the player's own stats and cannot
        // interact multiplicatively with anything.
        long auraFlatAttack = 0;
        foreach (var rm in appliedMagics)
        {
            var def = _magicDefs.GetById(rm.MagicDefinitionId);
            if (def is not null && def.EffectType == MagicEffectType.FlatAttackAura)
                auraFlatAttack += (long)def.ProcAmount;
        }

        long baseValue = ((combat.EffectiveAttack + auraFlatAttack) * 4L) + combat.EffectiveDefense;
        long charBase  = isGauntlet
            ? Math.Max(1L, (long)(battalionPower * multiplier))
            : Math.Max(1, (long)((double)baseValue * hitSize * multiplier));

        // Legion power — uses the SAME RNG multiplier and hitSize as charBase (no second roll).
        // Computed inline from the directly-injected repos; does NOT call
        // LegionService.ComputeLegionPowerAsync (that method returns raw power without
        // hitSize/multiplier/PowerScaling, so reusing it would give the wrong result).
        // Gauntlet (D8) skips the legion entirely — battalion power already IS the base, so the
        // legion block, its trophy/PowerScaling stages, and the unit-proc block below all no-op.
        var activeLegion = isGauntlet ? null : await _playerLegions.GetActiveAsync(playerId, ct);
        if (activeLegion is not null)
        {
            var legionContentDef = _legionDefs.GetById(activeLegion.LegionDefinitionId);
            var filledSlots      = await _legionSlots.GetForLegionAsync(
                playerId, activeLegion.LegionDefinitionId, ct);

            double unitSum          = 0;
            double totalLegionBonus = legionContentDef?.PowerBonus ?? 0;  // legion def's own bonus %

            foreach (var slot in filledSlots)
            {
                var unitDef = _unitDefs.GetById(slot.UnitDefinitionId);
                if (unitDef is null) continue;

                var coeffKey = unitDef.UnitType == UnitType.General ? "General" : "Troop";
                var coeffs   = _legionConfig.UnitCoefficients.TryGetValue(coeffKey, out var c)
                    ? c : new UnitCoefficients { Atk = 1.44, Def = 0.36 };

                unitSum += coeffs.Atk * unitDef.BaseAttack + coeffs.Def * unitDef.BaseDefense;

                if (unitDef.UnitType == UnitType.General)
                    totalLegionBonus += unitDef.LegionBonus;
            }

            // (Wrath, System 22 Phase A) — adds its percent into the legion bonus sum, exactly like a
            // General's LegionBonus, so it flows once through bonusFraction (additive). LOCKED RULE:
            // Wrath NEVER applies in the Gauntlet (GetModifiersAsync has no raid context, so the gate
            // lives here). Applied BEFORE the trophy stage + PowerScaling so it touches legion power once.
            // (This block never runs on the Gauntlet: activeLegion is null there.)
            double wrathPercent = masteryMods.Combat.WrathLegionPercent;
            totalLegionBonus += wrathPercent;

            double bonusFraction  = totalLegionBonus / 100.0;
            double rawLegionPower = unitSum * (1.0 + bonusFraction);

            // (A) Gauntlet Trophy multiplier (System 16 Slice 4) — highest-only, applies to EVERY
            // raid (DotD: trophies "boost the power of all your legions"). Loaded here, inside the
            // active-legion block, so legion-less players never run the query (and get zero change).
            // Own several → only the best fraction applies (NOT additive); no trophies → ×1.0 → a
            // byte-for-byte unchanged hit. Inserted BEFORE PowerScaling, per the locked spec.
            var ownedTrophies = await _trophyRepo.GetForPlayerAsync(playerId, ct);
            double maxTrophyFraction = 0.0;
            foreach (var owned in ownedTrophies)
            {
                var trophyDef = _gauntletContent.GetTrophyById(owned.GauntletTrophyId);
                if (trophyDef is not null && trophyDef.LegionPowerBonusFraction > maxTrophyFraction)
                    maxTrophyFraction = trophyDef.LegionPowerBonusFraction;
            }
            rawLegionPower *= 1.0 + maxTrophyFraction;

            // (B) Legion tag affinity — a legion built to fight this KIND of thing fights it better.
            // Resolved HIGHEST-ONLY across the raid's tags, never summed: a raid can carry several
            // (a Glutbound goblin warband is both Goblin and Shadow) and a legion can answer
            // several, but summing would let a broad legion beat a specialist at its own specialty.
            // Same rule, and the same reason, as the trophy stage directly above.
            //
            // An untagged raid matches nothing and multiplies by 1.0, so the byte-for-byte
            // unchanged hit is the DEFAULT rather than a special case.
            double tagAffinityPercent = 0.0;
            string? matchedTag = null;
            if (legionContentDef is not null
                && legionContentDef.TagAffinities.Count > 0
                && definition.Tags.Count > 0)
            {
                foreach (var tag in definition.Tags)
                {
                    if (legionContentDef.TagAffinities.TryGetValue(tag, out var pct)
                        && pct > tagAffinityPercent)
                    {
                        tagAffinityPercent = pct;
                        matchedTag = tag;
                    }
                }
            }
            legionTagAffinityPercent = tagAffinityPercent;
            legionTagAffinityMatch   = matchedTag;
            rawLegionPower *= 1.0 + tagAffinityPercent / 100.0;

            // Apply PowerScaling (combat-only dial); multiply by same hitSize and multiplier.
            legionPowerTerm = Math.Max(0,
                (long)(rawLegionPower * _legionConfig.PowerScaling * hitSize * multiplier));

            // Wrath marginal (display only): rawLegionPower is linear in bonusFraction, so Wrath's
            // contribution is unitSum × (wrathPercent/100) carried through the same trophy + scaling stages.
            wrathLegionBonus = Math.Max(0, (long)(unitSum * (wrathPercent / 100.0)
                * (1.0 + maxTrophyFraction) * _legionConfig.PowerScaling * hitSize * multiplier));
        }

        // preProc = charBase + legionPower. Mount proc, magic procs, and unit procs all
        // scale off this combined base so mounts stay significant (as in DotD).
        long preProc = charBase + legionPowerTerm;
        damageFinal  = preProc;

        // Gear procs — the mount's and any other worn piece's, each rolled once per hit, each
        // adding procPercent × pre-proc base damage. Not on the Gauntlet path (D8).
        if (!isGauntlet)
        {
            foreach (var proc in combat.ProcsToRoll)
            {
                if (_random.NextDouble() >= proc.ProcChance) continue;
                var bonus = Math.Max(0, (long)(preProc * proc.ProcPercent));
                procBonus   += bonus;
                damageFinal += bonus;
                procFired    = true;
            }
        }

        // Magic DamageProcs — each applied magic with effectType=DamageProc rolls
        // independently; all bonuses accumulate against preProc then are capped.
        // Loaded inside the advisory lock so we see the current applied-magic list.
        // Gauntlet (D8) applies no magics — an empty list zeroes BOTH the magic damage procs here
        // and the CritChanceFlat magic-crit loop below, so the Gauntlet crit is pure Discernment.
        long magicBonusRaw = 0;
        foreach (var raidMagic in appliedMagics)
        {
            var magicDef = _magicDefs.GetById(raidMagic.MagicDefinitionId);
            if (magicDef is null || magicDef.EffectType != MagicEffectType.DamageProc) continue;

            double chance = magicDef.ProcChance;
            double amount = magicDef.ProcAmount;

            // Ownership-scaling conditions: evaluate only when declared.
            // Starter magics all have empty conditions — this branch defers inventory load.
            if (magicDef.Conditions.Count > 0)
            {
                var inventoryItems = await _inventory.GetAllForPlayerAsync(playerId, ct);
                var ownedById = inventoryItems.ToDictionary(
                    i => i.ItemDefinitionId, i => i.Quantity);
                var ownedByTag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var inv in inventoryItems)
                {
                    var itemDef = _itemDefs.GetById(inv.ItemDefinitionId);
                    if (itemDef is null) continue;
                    foreach (var tag in itemDef.Tags)
                    {
                        ownedByTag.TryGetValue(tag, out int c);
                        ownedByTag[tag] = c + inv.Quantity;
                    }
                }
                var evaluated = ConditionalBonusEvaluator.Evaluate(
                    magicDef.Conditions, ownedById, ownedByTag, new HashSet<string>());
                chance = Math.Min(1.0, chance + evaluated.ProcChanceFlat);
                amount += evaluated.ProcAmountFlat;
            }

            if (_random.NextDouble() < chance)
            {
                long bonus = Math.Max(0, (long)(amount * preProc));
                magicBonusRaw += bonus;
                magicProcs.Add(new MagicProcDTO { Name = magicDef.Name, Bonus = bonus });
            }
        }

        // Cap aggregate magic proc bonus at MaxAggregateProcBonus × preProc.
        long magicBonusCap = (long)(_magicConfig.MaxAggregateProcBonus * preProc);
        magicProcBonus  = Math.Min(magicBonusRaw, magicBonusCap);
        damageFinal    += magicProcBonus;

        // (B) Off-cap Wrath/Blessing auras — REMOVED from the Gauntlet (System 24 D8 full-replace).
        // They were Gauntlet-ONLY, so there is no longer any off-cap aura path at all; offCapBonus
        // stays 0. (Former owners' honor still gates the rank-magic hand-off elsewhere — not here.)

        // Unit-ability procs — for each filled legion slot whose unit has a non-passive
        // DamageProc-style ability, roll procChance independently. Passive abilities
        // (IsPassive=true) are already folded into legionPower; rolling them here would
        // double-count. Uses a separate cap (MaxUnitProcBonus × preProc) distinct from
        // the magic cap so the two pools don't interfere.
        if (activeLegion is not null)
        {
            var unitFilledSlots = await _legionSlots.GetForLegionAsync(
                playerId, activeLegion.LegionDefinitionId, ct);
            long unitBonusRaw = 0;
            foreach (var slot in unitFilledSlots)
            {
                var unitDef = _unitDefs.GetById(slot.UnitDefinitionId);
                if (unitDef?.Ability is null || unitDef.IsPassive) continue;

                double chance = unitDef.Ability.ProcChance;
                double amount = unitDef.Ability.ProcAmount;

                if (unitDef.Ability.Conditions.Count > 0)
                {
                    var invItems  = await _inventory.GetAllForPlayerAsync(playerId, ct);
                    var ownedById = invItems.ToDictionary(i => i.ItemDefinitionId, i => i.Quantity);
                    var ownedByTag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var inv in invItems)
                    {
                        var itemDef = _itemDefs.GetById(inv.ItemDefinitionId);
                        if (itemDef is null) continue;
                        foreach (var tag in itemDef.Tags)
                        {
                            ownedByTag.TryGetValue(tag, out int cnt);
                            ownedByTag[tag] = cnt + inv.Quantity;
                        }
                    }
                    var evaluated = ConditionalBonusEvaluator.Evaluate(
                        unitDef.Ability.Conditions, ownedById, ownedByTag, new HashSet<string>());
                    chance = Math.Min(1.0, chance + evaluated.ProcChanceFlat);
                    amount += evaluated.ProcAmountFlat;
                }

                if (_random.NextDouble() < chance)
                {
                    long bonus  = Math.Max(0, (long)(amount * preProc));
                    unitBonusRaw += bonus;
                    unitProcs.Add(new MagicProcDTO { Name = unitDef.Name, Bonus = bonus });
                }
            }
            long unitBonusCap = (long)(_legionConfig.MaxUnitProcBonus * preProc);
            unitProcBonus = Math.Min(unitBonusRaw, unitBonusCap);
            damageFinal  += unitProcBonus;
        }

        // Commander gear proc (Slice 5 — procs-only).
        // The commander's BonusAttack/BonusDefense are NOT added to charBase — they never
        // reach EffectiveCombatData because the row is in player_commander_gear, not
        // player_equipment. Only the ProcChance/ProcPercent are read here.
        // The proc fires off preProc (same as the mount proc) and is added to damageFinal.
        var commanderRow = isGauntlet ? null : await _commanderGear.FindAsync(playerId, ct);
        if (commanderRow is not null && !commanderRow.IsDeleted)
        {
            var gearDef = _gearDefs.GetById(commanderRow.GearDefinitionId);
            if (gearDef?.ProcChance is not null && gearDef.ProcPercent is not null
                && _random.NextDouble() < gearDef.ProcChance.Value)
            {
                commanderProcBonus  = Math.Max(0, (long)(preProc * gearDef.ProcPercent.Value));
                damageFinal        += commanderProcBonus;
                commanderProcFired  = true;
            }
        }

        // CritChanceFlat magics — always-on (ProcChance is ignored); sum all applied.
        foreach (var rm in appliedMagics)
        {
            var mDef = _magicDefs.GetById(rm.MagicDefinitionId);
            if (mDef?.EffectType == MagicEffectType.CritChanceFlat)
                magicCritBonus += mDef.ProcAmount;
        }

        // Apply discernment crit — adjusted by magic CritChanceFlat, capped at 1.0.
        // int32-overflow-audit Unit 2 — DiscernmentInvestment is long; crit math is bounded (clamped
        // GetCritProfile takes a long, so no narrowing happens here. It used to take an int, and
        // the (int) cast that fed it was the thinnest numeric margin in the game: endgame Discernment
        // runs to ~100M against an int32 ceiling of 2.1B, and a wrap would have silently clamped crit
        // back to base rather than failing loudly.
        var crit = _stats.GetCritProfile(player.Stats.DiscernmentInvestment);
        double adjustedCritChance = Math.Min(1.0, crit.Chance + magicCritBonus);
        isCrit = _random.NextDouble() < adjustedCritChance;
        if (isCrit)
        {
            damageFinal      = Math.Max(1, (long)(damageFinal * crit.Multiplier));
            appliedCritMult  = crit.Multiplier;
        }
        else
        {
            appliedCritMult = 1.0;
        }

        // Conditional flat damage percent — applied last, after crit. (Bulwark, System 22 Phase A)
        // stacks additively here on GUILD RAIDS ONLY, already hard-capped in GetCombatModifiersAsync.
        double bulwarkFraction = guildId is not null ? masteryMods.Combat.BulwarkGuildDamageFraction : 0.0;
        // Gauntlet (D8) full-replace: no gear FlatDamagePercent / Bulwark on the Gauntlet path.
        double flatDamageFraction = isGauntlet ? 0.0 : combat.FlatDamagePercent + bulwarkFraction;
        if (flatDamageFraction > 0)
        {
            long beforeFlat = damageFinal;
            damageFinal = Math.Max(1, (long)(damageFinal * (1.0 + flatDamageFraction)));
            // Bulwark marginal (display only): the flat bonuses are additive in the multiplier.
            bulwarkBonus = bulwarkFraction > 0 ? (long)(beforeFlat * bulwarkFraction) : 0;
        }

        return new HitDamageRoll
        {
            Damage                   = damageFinal,
            IsCrit                   = isCrit,
            CritMultiplier           = appliedCritMult,
            ProcFired                = procFired,
            ProcBonus                = procBonus,
            MagicProcBonus           = magicProcBonus,
            MagicProcs               = magicProcs,
            MagicCritBonus           = magicCritBonus,
            LegionPowerTerm          = legionPowerTerm,
            WrathLegionBonus         = wrathLegionBonus,
            LegionTagAffinityPercent = legionTagAffinityPercent,
            LegionTagAffinityMatch   = legionTagAffinityMatch,
            BulwarkBonus             = bulwarkBonus,
            UnitProcBonus            = unitProcBonus,
            UnitProcs                = unitProcs,
            CommanderProcFired       = commanderProcFired,
            CommanderProcBonus       = commanderProcBonus,
            AppliedMagics            = appliedMagics,
        };
    }

    private sealed class HitDamageRoll
    {
        public long Damage { get; init; }
        public bool IsCrit { get; init; }
        public double CritMultiplier { get; init; }
        public bool ProcFired { get; init; }
        public long ProcBonus { get; init; }
        public long MagicProcBonus { get; init; }
        public List<MagicProcDTO> MagicProcs { get; init; } = new();
        public double MagicCritBonus { get; init; }
        public long LegionPowerTerm { get; init; }
        public long WrathLegionBonus { get; init; }
        public double LegionTagAffinityPercent { get; init; }
        public string? LegionTagAffinityMatch { get; init; }
        public long BulwarkBonus { get; init; }
        public long UnitProcBonus { get; init; }
        public List<MagicProcDTO> UnitProcs { get; init; } = new();
        public bool CommanderProcFired { get; init; }
        public long CommanderProcBonus { get; init; }
        public IReadOnlyList<RaidMagic> AppliedMagics { get; init; } = System.Array.Empty<RaidMagic>();
    }

    // A campaign boss battle hit's damage, worked out exactly as a raid hit's: the player's stats, gear,
    // legion, procs and crit. A boss battle is not a raid, so no magics are applied and no guild bonus.
    public async Task<CampaignBossDamage> RollCampaignBossDamageAsync(
        Guid playerId, string raidDefinitionId, int hitSize, CancellationToken ct = default)
    {
        var definition = _raidDefinitions.GetById(raidDefinitionId)
            ?? throw new InvalidOperationException($"Raid definition '{raidDefinitionId}' not found.");
        var player = await _players.FindByIdWithStatsAsync(playerId, ct)
            ?? throw new InvalidOperationException($"Player {playerId} not found.");
        var combat = await _equipment.GetEffectiveCombatDataAsync(
            playerId, player.Stats!.BaseAttack, player.Stats.BaseDefense, ct);
        var masteryMods = await _mastery.GetModifiersAsync(playerId, ct);

        var roll = await RollHitDamageAsync(
            playerId, null, false, player, combat, masteryMods, definition, hitSize, null, ct);

        return new CampaignBossDamage(
            roll.Damage, roll.IsCrit, roll.CritMultiplier, masteryMods.Loot.HoardGoldMultiplier);
    }

    // KILL REWARD DISTRIBUTION

    // per-hit health cost. Ordinary/guild raids pay a flat cost by difficulty. The Gauntlet pays a curve
    // that ramps past the configured stage (~200), and a World raid pays by the size of the hit and of your
    // own Health; Defense softens both, and both always take at least 1.
    private int ComputeHealthCost(bool isGauntlet, ActiveRaid raid, RaidDefinition definition, int hitSize,
        int maxHealth, long effectiveDefense)
    {
        double Soften(double raw) => Math.Max(1, Math.Round(raw * (1.0 - Math.Min(
            _combatConfig.GauntletHealthDefenseReductionMax,
            effectiveDefense * _combatConfig.GauntletHealthDefenseReductionPerPoint))));

        if (isGauntlet)
        {
            int stage = ParseGauntletStage(raid.RaidDefinitionId);
            double raw = _combatConfig.GauntletHealthBaseDamage
                       + stage * _combatConfig.GauntletHealthPerStage
                       + Math.Max(0, stage - _combatConfig.GauntletHealthRampStage) * _combatConfig.GauntletHealthRampPerStage;
            return (int)Soften(raw);
        }
        int flat = _combatConfig.RaidHealthCostByDifficulty.TryGetValue(raid.Difficulty.ToString(), out var c)
            ? c
            : _combatConfig.RaidHealthCostDefault;
        // The cap comes before Defense, so Defense still helps a player whose Health is past it.
        return definition.Tier == "World"
            ? (int)Soften(Math.Min(_combatConfig.WorldRaidHealthMax,
                hitSize * (maxHealth * _combatConfig.WorldRaidHealthPercent + flat)))
            : flat;
    }

    // Whether a hit on this raid takes any Health. The Gauntlet and World raids always take at least 1
    // (Soften floors at 1); other raids take their difficulty's flat cost, which config may set to 0.
    private bool RaidCostsHealth(bool isGauntlet, ActiveRaid raid, RaidDefinition definition)
    {
        if (isGauntlet || definition.Tier == "World") return true;
        int flat = _combatConfig.RaidHealthCostByDifficulty.TryGetValue(raid.Difficulty.ToString(), out var c)
            ? c
            : _combatConfig.RaidHealthCostDefault;
        return flat > 0;
    }

    // Parse N from a "gauntlet_stage_N" definition id; 0 when it isn't a Gauntlet stage.
    private static int ParseGauntletStage(string raidDefinitionId)
    {
        const string prefix = "gauntlet_stage_";
        if (!string.IsNullOrEmpty(raidDefinitionId)
            && raidDefinitionId.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(raidDefinitionId.Substring(prefix.Length), out var n))
            return n;
        return 0;
    }

    // ── World-raid expiry settlement ──────────────────────────────────────────────────────────────
    //
    // A timer-only raid (MaxHp == 0) has no health pool, so nothing can ever kill it — its clock running
    // out IS its ending. Until this existed nothing ran at that moment: HitRaidAsync started rejecting
    // hits, the raid sat in Active forever, and every participant's banked ladder damage went unpaid.
    //
    // Settlement reuses the kill path wholesale rather than reimplementing the ladder. It computes and
    // STASHES onto each participant row exactly as a kill does, then flips the raid to Lootable so the
    // ordinary per-participant Loot claim grants it. No new reward code, and no new claim path.
    public async Task<int> SettleExpiredRaidsAsync(int maxRaids = 50, CancellationToken ct = default)
    {
        var due = await _raids.GetExpiredUnsettledTimerRaidsAsync(DateTimeOffset.UtcNow, maxRaids, ct);

        int settled = 0;
        foreach (var raid in due)
        {
            if (ct.IsCancellationRequested) break;
            // Each raid settles in its OWN lock and its own transaction. One raid whose definition has
            // been pulled from content must not strand the rest of the backlog.
            if (await SettleOneExpiredRaidAsync(raid.Id, ct))
                settled++;
        }
        return settled;
    }

    // Removes raids with nothing left to do (see IActiveRaidRepository.GetSpentAsync). Unclaimed loot
    // on a Lootable raid past its claim window is forfeited, and one audit line per such raid says so;
    // a failed raid or a legacy Looted row goes quietly. Each raid is removed under its own advisory
    // lock so a claim landing at the same moment either finishes first or finds the raid gone.
    public async Task<int> PurgeSpentRaidsAsync(int maxRaids = 50, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await _raids.GetSpentAsync(now, now.AddDays(-_raidConfig.LootClaimDays), maxRaids, ct);

        int removed = 0;
        foreach (var raid in due)
        {
            if (ct.IsCancellationRequested) break;
            var gone = await _raids.AtomicWithAdvisoryLockAsync(raid.Id, async () =>
            {
                if (raid.LifecycleState == RaidLifecycleState.Lootable)
                {
                    var unclaimed = (await _participants.GetAllForRaidAsync(raid.Id, ct))
                        .Count(p => p.RewardedAt == null);
                    if (unclaimed > 0)
                        await _auditLog.AppendAsync(AuditLog.Create(
                            raid.SummonedByPlayerId, "RaidLootForfeited", null,
                            $"Raid {raid.Id} ({raid.RaidDefinitionId}) left the claim window with " +
                            $"{unclaimed} unclaimed participant(s); removed.", null), ct);
                }
                return await _raids.DeleteAsync(raid.Id, ct);
            }, ct);
            if (gone) removed++;
        }
        return removed;
    }

    // Returns true only for the sweep that actually settled this raid. Everything below runs inside the
    // raid's advisory lock, so it serialises against a concurrent hit on the same raid AND against a
    // second app instance sweeping the same row.
    private async Task<bool> SettleOneExpiredRaidAsync(Guid raidId, CancellationToken ct)
        => await _raids.AtomicWithAdvisoryLockAsync(raidId, async () =>
        {
            // Re-read INSIDE the lock. The row was selected before we held it, so anything could have
            // happened in between — including another instance settling it.
            var raid = await _raids.FindByIdAsync(raidId, ct);
            if (raid is null || raid.IsDeleted) return false;

            // An ordinary health-pool raid that runs out of time FAILED. Failure pays nothing, so it is
            // deliberately left in Active rather than settled.
            if (raid.MaxHp > 0) return false;

            if (raid.ExpiresAt > DateTimeOffset.UtcNow) return false;
            if (raid.LifecycleState != RaidLifecycleState.Active) return false;

            var definition = _raidDefinitions.GetById(raid.RaidDefinitionId);
            if (definition is null) return false;

            var participants = await _participants.GetAllForRaidAsync(raidId, ct);
            if (participants.Count > 0)
            {
                // No killer: Guid.Empty / null caller, and a neutral 1.0 Hoard multiplier so nobody
                // collects the killer's drop bonus for a raid nobody killed.
                await DistributeKillRewardsAsync(
                    callerPlayerId:            Guid.Empty,
                    callerPlayer:              null,
                    raid:                      raid,
                    definition:                definition,
                    allParticipants:           participants,
                    callerHoardDropMultiplier: 1.0,
                    ct:                        ct);
            }

            // The latch. Guarded to Active, and it commits in the same transaction as the stashes above,
            // so a crash between the two is impossible: either both land or neither does. A raid with no
            // participants still settles, otherwise it would be re-swept on every tick forever.
            if (!raid.TryMarkExpiredSettled()) return false;
            await _raids.UpdateAsync(raid, ct);
            return true;
        }, ct);

    // callerPlayerId / callerPlayer are the KILLER. On an expiry settlement there is no killer, and the
    // sweeper passes Guid.Empty / null: every participant then resolves hoardForThisPlayer to 1.0 (nobody
    // earned the killer's Hoard bonus) and the caller-facing RaidRewards tail is skipped, because there is
    // no caller to return it to. Everything else — tiering, the ladder, the stash — is identical.
    private async Task<RaidRewards> DistributeKillRewardsAsync(
        Guid callerPlayerId,
        Player? callerPlayer,
        ActiveRaid raid,
        RaidDefinition definition,
        IReadOnlyList<RaidParticipant> allParticipants,
        double callerHoardDropMultiplier,
        CancellationToken ct)
    {
        // System 22 Phase A follow-up — Hoard scales CHANCE-based threshold drops, mirroring
        // ProcessQuestLootAsync.Scale: chance × Hoard, clamped at MaxThresholdDropChance, where the
        // clamp never *lowers* an already-higher base (a base ≥ the cap, e.g. 1.0, is unchanged).
        // MINIMAL SAFE SLICE (per the ticket): only the KILLER's drops are Hoard-scaled — their mastery
        // multiplier is already in hand from the hit's single GetModifiersAsync read. Scaling every
        // participant's drops would need a mastery read per participant INSIDE the advisory-lock tx
        // (the exact per-participant kill-loop cost System 22 deferred), so non-killer participants keep
        // their base chance (HoardDropMultiplier 1.0 → no-op).
        var sorted = allParticipants.OrderByDescending(p => p.TotalDamageDealt).ToList();
        long totalDamage = sorted.Sum(p => p.TotalDamageDealt);

        // Assign tiers
        var tierAssignments = new Dictionary<Guid, (string tier, decimal multiplier)>();
        double minPct = _lootTables.GetById(definition.LootTableId)
            ?.Difficulties?.GetValueOrDefault(raid.Difficulty.ToString())?.MinContributionPercent ?? 0.1;

        for (int i = 0; i < sorted.Count; i++)
        {
            var p = sorted[i];
            string tierKey;
            if (i == 0)      tierKey = "Legendary1";
            else if (i == 1) tierKey = "Legendary2";
            else if (i == 2) tierKey = "Legendary3";
            else
            {
                // A token hit does not buy a place: in a quiet raid it would be 4th of 4.
                double pct = totalDamage > 0 ? (double)p.TotalDamageDealt / totalDamage * 100.0 : 0;
                tierKey = pct < minPct ? "Participant" : i < BonusPlaces ? "Epic" : "Rare";
            }
            tierAssignments[p.PlayerId] = (tierKey, TierMultipliers[tierKey]);
        }

        string callerTier = "Participant";
        decimal callerMultiplier = TierMultipliers[callerTier];
        int callerGemsGranted = 0;
        int callerUnassignedSP = 0;
        (int Attack, int Defense, int Discernment) callerCombatStats = default;
        var callerItems = new List<ItemGrantDTO>();
        IReadOnlyList<int> callerLevelUps = Array.Empty<int>();

        // Unified boss-gem chance scales by the raid's chapter, parsed from its zone-boss id
        // ("raid_c3z1b" → 3). Non-chapter raids (World/Event/Guild) → the full-goal chapter (max chance).
        var chMatch = System.Text.RegularExpressions.Regex.Match(definition.Id ?? "", @"c(\d+)z\d+");
        int raidChapter = chMatch.Success ? int.Parse(chMatch.Groups[1].Value) : _questConfig.GemChanceFullChapter;

        // Pay in player-id order. Two raids with the same players dying together paid them in
        // whatever order the database returned, and could lock each other's rows in opposite orders
        // (audit 2026-12-11, F14).
        foreach (var p in allParticipants.OrderBy(x => x.PlayerId))
        {
            var (tier, multiplier) = tierAssignments.GetValueOrDefault(p.PlayerId, ("Participant", TierMultipliers["Participant"]));
            string displayTier = tier.StartsWith("Legendary") ? "Legendary" : tier;

            Player? participantPlayer = p.PlayerId == callerPlayerId
                ? callerPlayer
                : await _players.FindByIdAsync(p.PlayerId, ct);
            if (participantPlayer is null) continue;

            // Gold scaled by difficulty (same multiplier as HP) then by tier.
            double diffMult = HpMultipliers[raid.Difficulty];
            long gold = (long)Math.Round(definition.BaseGoldReward * diffMult * (double)multiplier);
            // triage boss-raid-kill-xp-inflated: NO on-kill XP bonus. The killing hit already earns its
            // normal per-hit (stamina-spent) XP in HitRaidAsync; the kill itself grants ZERO extra XP.
            int xp = 0;

            // XP + GOLD are IMMEDIATE on-hit rewards (the killing hit grants both, alongside the
            // per-hit on-hit gold/XP). EVERYTHING ELSE — gems, stat-points, items, and the magic/unit/
            // legion/gear drops — is DEFERRED: computed + stored on the participant row now, GRANTED when
            // that participant presses Loot.
            // xmin-retry chokepoint: each participant may be mid-quest/mid-hit elsewhere; a
            // stale full-column save here silently lost their gold/XP (kill-reward last-write-wins).
            var levelUps = await _players.MutateWithRetryAsync(p.PlayerId, pl =>
            {
                pl.AddGold(gold);
                return pl.AddExperience(xp, lvl => _stats.XpToNextLevel(lvl));
            }, ct);

            // Fire level-up side effects for each level gained
            foreach (var newLevel in levelUps)
                await _stats.GrantLevelUpPointsAsync(p.PlayerId, newLevel, ct);

            // Gems — UNIFIED boss-gem model: a flat BossGemRewardAmount on a
            // per-chapter-scaled CHANCE (by the raid's chapter + difficulty), identical to quest bosses.
            // Replaces the old BaseGemReward × contribution-tier grant (that JSON field is now vestigial).
            // Rare+ contributors only. T57: COMPUTED now, GRANTED at Loot (idempotent ref reused there).
            int participantGemsGranted = 0;
            if (displayTier is not "Participant"
                && _random.NextDouble() < _questConfig.ResolveBossGemChance(raidChapter, raid.Difficulty.ToString()))
            {
                participantGemsGranted = _questConfig.BossGemRewardAmount;
                if (p.PlayerId == callerPlayerId)
                    callerGemsGranted = participantGemsGranted;
            }

            // Loot table — stat points, items, and collection drops (cumulative thresholds). T57: ALL of
            // these are DEFERRED to Loot — rolled now, granted on the participant's claim.
            int unassignedSP = 0;
            int attackPoints = 0, defensePoints = 0, discernmentPoints = 0;
            var items = new List<ItemGrantDTO>();
            var rolled = new Dictionary<string, int>();   // what the rungs rolled, before the place bonus
            var pendingDrops = new List<PendingDrop>();
            if (!string.IsNullOrEmpty(definition.LootTableId))
            {
                var lt = _lootTables.GetById(definition.LootTableId);
                if (lt?.Difficulties is not null
                    && lt.Difficulties.TryGetValue(raid.Difficulty.ToString(), out var diffLoot)
                    && diffLoot.ThresholdRewards is not null)
                {
                    double contribPct = totalDamage > 0
                        ? (double)p.TotalDamageDealt / totalDamage * 100.0
                        : 0;

                    // System 22 Phase A follow-up — only the killer's chance drops are Hoard-scaled
                    // (see ScaleDropChance). Every other participant keeps their base chance.
                    double hoardForThisPlayer = p.PlayerId == callerPlayerId ? callerHoardDropMultiplier : 1.0;

                    // A rung keyed on absolute damage pays on damage, whatever raid it sits in; one
                    // keyed on a share pays on the share. Until 2026-09-11 only timer-only (World)
                    // raids honoured the damage key, while every campaign table had carried damage
                    // rungs since wire_drop_tables.py wrote them as fractions of the HP pool — so on
                    // a campaign raid every participant cleared every rung, guaranteed mount
                    // included, off a single hit. The key each rung carries is the key it pays on.
                    //
                    // Cumulative either way: a player banks every rung they passed, not just the
                    // highest. On the damage ladder that is the point — nothing is lost when the
                    // timer beats you to the next rung.
                    var qualified = diffLoot.ThresholdRewards
                        .Where(t => t.DamageThreshold > 0
                            ? p.TotalDamageDealt >= t.DamageThreshold
                            : contribPct >= t.ContributionPercent)
                        .OrderBy(t => t.DamageThreshold)
                        .ThenBy(t => t.ContributionPercent);

                    foreach (var threshold in qualified)
                    {
                        unassignedSP      += threshold.UnassignedStatPoints;
                        attackPoints      += threshold.AttackPoints;
                        defensePoints     += threshold.DefensePoints;
                        discernmentPoints += threshold.DiscernmentPoints;

                        // roll only; the items are GRANTED to inventory at Loot.
                        foreach (var drop in threshold.ItemDrops)
                            if (_random.NextDouble() < ScaleDropChance(drop.Chance, hoardForThisPlayer))
                                rolled[drop.ItemId] = rolled.GetValueOrDefault(drop.ItemId) + drop.Quantity;

                        // magic/unit/legion/gear drops are DEFERRED: rolled now, stored as PendingDrop,
                        // granted (idempotently) at Loot.
                        foreach (var drop in threshold.MagicDrops)
                            if (_random.NextDouble() < ScaleDropChance(drop.Chance, hoardForThisPlayer))
                                pendingDrops.Add(new PendingDrop { Kind = "Magic", Id = drop.MagicId, Quantity = 1 });

                        foreach (var drop in threshold.UnitDrops)
                            if (_random.NextDouble() < ScaleDropChance(drop.Chance, hoardForThisPlayer))
                                pendingDrops.Add(new PendingDrop { Kind = "Unit", Id = drop.UnitId, Quantity = 1 });

                        foreach (var drop in threshold.LegionDrops)
                            if (_random.NextDouble() < ScaleDropChance(drop.Chance, hoardForThisPlayer))
                                pendingDrops.Add(new PendingDrop { Kind = "Legion", Id = drop.LegionId, Quantity = 1 });

                        // Gear drops are unconditional at a qualifying threshold (no chance roll) — a
                        // GUARANTEED drop, so it is intentionally NOT Hoard-scaled.
                        foreach (var drop in threshold.GearDrops)
                            pendingDrops.Add(new PendingDrop { Kind = "Gear", Id = drop.GearDefinitionId, Quantity = drop.Quantity });
                    }

                    // The place bonus goes on the totals. Rung by rung it vanished in the rounding: a tenth
                    // of a +1 rung is nothing, however many of them a player passes.
                    int Placed(int total) => (int)Math.Round(total * multiplier, MidpointRounding.AwayFromZero);
                    unassignedSP      = Placed(unassignedSP);
                    attackPoints      = Placed(attackPoints);
                    defensePoints     = Placed(defensePoints);
                    discernmentPoints = Placed(discernmentPoints);
                    foreach (var (itemId, quantity) in rolled)
                        BuildItemGrantDTO(itemId, Math.Max(1, Placed(quantity)), items);
                }
            }

            // stat points are DEFERRED (granted at Loot), not added here. Skill points have their own
            // column; points that go straight into a stat ride with the pending drops.
            if (attackPoints > 0)
                pendingDrops.Add(new PendingDrop { Kind = PendingDrop.StatKind, Id = nameof(StatType.Attack), Quantity = attackPoints });
            if (defensePoints > 0)
                pendingDrops.Add(new PendingDrop { Kind = PendingDrop.StatKind, Id = nameof(StatType.Defense), Quantity = defensePoints });
            if (discernmentPoints > 0)
                pendingDrops.Add(new PendingDrop { Kind = PendingDrop.StatKind, Id = nameof(StatType.Discernment), Quantity = discernmentPoints });

            // Persist the COMPUTED (pending) reward summary onto the participant row — same advisory-lock
            // transaction. RewardedAt stays null until the participant claims via Loot. Gold/XP were just
            // granted (on-hit), but GoldEarned/XpEarned are still stored for the completed-raid history.
            var itemsJson = items.Count > 0
                ? JsonSerializer.Serialize(items)
                : string.Empty;
            var pendingDropsJson = pendingDrops.Count > 0
                ? JsonSerializer.Serialize(pendingDrops)
                : string.Empty;
            p.RecordPendingRewards(
                tier:             displayTier,
                gold:             gold,
                xp:               xp,
                gems:             participantGemsGranted,
                statPoints:       unassignedSP,
                itemsJson:        itemsJson,
                pendingDropsJson: pendingDropsJson);
            await _participants.UpdateAsync(p, ct);

            if (p.PlayerId == callerPlayerId)
            {
                callerTier         = displayTier;
                callerMultiplier   = multiplier;
                callerUnassignedSP = unassignedSP;
                callerCombatStats  = (attackPoints, defensePoints, discernmentPoints);
                callerItems        = items;
                callerLevelUps     = levelUps;
            }
        }

        bool settledByExpiry = callerPlayer is null;
        await _auditLog.AppendAsync(AuditLog.Create(
            callerPlayerId,
            settledByExpiry ? "RaidExpirySettled" : "RaidKill",
            null,
            settledByExpiry
                ? $"Raid {raid.Id} ({definition.Name}) [{raid.Difficulty}] expired. {allParticipants.Count} participants settled on the damage ladder."
                : $"Raid {raid.Id} ({definition.Name}) [{raid.Difficulty}] defeated. {allParticipants.Count} participants rewarded.",
            null), ct);

        // No caller means nobody is waiting on a response. Every participant's rewards are already stashed
        // on their row above; they collect via the ordinary Loot claim.
        if (callerPlayer is null)
            return new RaidRewards();

        var caller = callerPlayer;
        return new RaidRewards
        {
            GoldGranted              = (long)Math.Round(definition.BaseGoldReward * HpMultipliers[raid.Difficulty] * (double)callerMultiplier),
            ExperienceGranted        = 0,   // triage boss-raid-kill-xp-inflated: no on-kill XP bonus — per-hit (stamina-spent) XP only

            GemsGranted              = callerGemsGranted,
            NewPlayerGold            = caller.Gold,
            NewPlayerExperience      = caller.Experience,
            NewPlayerLevel           = caller.Level,
            ContributionTier         = callerTier,
            TierMultiplier           = callerMultiplier,
            UnassignedStatPointsGranted = callerUnassignedSP,
            AttackPointsGranted      = callerCombatStats.Attack,
            DefensePointsGranted     = callerCombatStats.Defense,
            DiscernmentPointsGranted = callerCombatStats.Discernment,
            ItemsGranted             = callerItems,
            XpToNextLevel            = _stats.XpToNextLevel(caller.Level),
            CurrentLevelXp           = caller.Experience,
            LevelsGained             = callerLevelUps.Count,
        };
    }

    // HELPERS

    private static string ComputeTier(long damage, int totalParticipants, RaidParticipant? p, IReadOnlyList<RaidParticipant>? all)
        => "Participant"; // placeholder for live tier shown before kill

    private async Task GrantInventoryItemAsync(
        Guid playerId, string itemDefId, int quantity,
        List<ItemGrantDTO> itemsGranted, CancellationToken ct)
    {
        var existing = await _inventory.GetAsync(playerId, itemDefId, ct);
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
        }
    }

    /// <summary>What this hit found. Nothing is rolled on a raid without on-hit drops.</summary>
    private IEnumerable<(ItemDropChance Drop, int Quantity)> RollOnHitDrops(
        RaidDefinition definition, RaidDifficulty difficulty, int pointsSpent, double hoardMultiplier)
    {
        if (string.IsNullOrEmpty(definition.LootTableId)
            || _lootTables.GetById(definition.LootTableId)?.Difficulties is not { } difficulties
            || !difficulties.TryGetValue(difficulty.ToString(), out var loot)
            || loot.OnHitDrops is not { Count: > 0 } drops)
            yield break;

        foreach (var drop in drops)
        {
            double chance = ScaleDropChance(drop.Chance, hoardMultiplier);
            int found = 0;
            for (int i = 0; i < pointsSpent; i++)
                if (_random.NextDouble() < chance) found += drop.Quantity;
            if (found > 0) yield return (drop, found);
        }
    }

    // Hoard scales a drop chance, clamped so it never lowers one that already sits above the cap.
    private double ScaleDropChance(double baseChance, double hoardMultiplier)
        => Math.Min(baseChance * hoardMultiplier, Math.Max(baseChance, _combatConfig.MaxThresholdDropChance));

    // build the loot DTO WITHOUT granting to inventory. The roll OUTCOME is fixed + stored at kill
    // (in items_earned_json); the actual inventory grant happens at Loot. Mirrors the DTO tail of
    // GrantInventoryItemAsync.
    private void BuildItemGrantDTO(string itemDefId, int quantity, List<ItemGrantDTO> into)
    {
        var def = _itemDefs.GetById(itemDefId);
        if (def is not null)
            into.Add(new ItemGrantDTO
            {
                ItemId   = itemDefId,
                ItemName = def.Name,
                Quantity = quantity,
                Rarity   = def.Rarity.ToString(),
                ArtKey   = def.ArtKey,
            });
    }

    // the Loot CLAIM summary: only what Loot actually grants (gems / stat-points / items). Gold +
    // XP are 0 here because they were on-hit rewards (granted on the killing hit), not claimed at Loot.
    private RaidRewards BuildClaimedRewards(RaidParticipant p)
    {
        var items = string.IsNullOrEmpty(p.ItemsEarnedJson)
            ? new List<ItemGrantDTO>()
            : (JsonSerializer.Deserialize<List<ItemGrantDTO>>(p.ItemsEarnedJson) ?? new List<ItemGrantDTO>());
        var (attack, defense, discernment) = string.IsNullOrEmpty(p.PendingDropsJson)
            ? (0, 0, 0)
            : StatDrops(JsonSerializer.Deserialize<List<PendingDrop>>(p.PendingDropsJson) ?? new List<PendingDrop>());
        return new RaidRewards
        {
            GoldGranted                 = 0,   // on-hit reward, not claimed at Loot
            ExperienceGranted           = 0,   // on-hit reward, not claimed at Loot
            GemsGranted                 = p.GemsEarned,
            ContributionTier            = p.ContributionTier,
            // RaidRewards.UnassignedStatPointsGranted stays int (not in Unit-2 scope); a per-claim SP
            // award is bounded well within int32, so the narrowing is safe.
            UnassignedStatPointsGranted = (int)p.StatPointsEarned,
            AttackPointsGranted         = attack,
            DefensePointsGranted        = defense,
            DiscernmentPointsGranted    = discernment,
            ItemsGranted                = items,
        };
    }

    private static (int Attack, int Defense, int Discernment) StatDrops(IEnumerable<PendingDrop> drops)
    {
        int attack = 0, defense = 0, discernment = 0;
        foreach (var d in drops)
        {
            if (d.Kind != PendingDrop.StatKind) continue;
            if (d.Id == nameof(StatType.Attack))           attack      += d.Quantity;
            else if (d.Id == nameof(StatType.Defense))     defense     += d.Quantity;
            else if (d.Id == nameof(StatType.Discernment)) discernment += d.Quantity;
        }
        return (attack, defense, discernment);
    }

    private static RaidHitResult HitFail(RaidHitFailureCode code, string reason)
        => new() { FailureCode = code, FailureReason = reason };
}
