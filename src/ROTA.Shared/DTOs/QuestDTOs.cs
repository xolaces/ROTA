namespace ROTA.Shared.DTOs;

public class QuestAvailabilityResponse
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Chapter { get; set; }
    // Chapter → Zone → Node hierarchy. ZoneIndex/NodeIndex are 0-based; the boss is the last
    // NodeIndex in its zone. The client groups nodes by chapter→zone for the map view.
    public int ZoneIndex { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public int NodeIndex { get; set; }
    /// <summary>
    /// How many nodes this zone has, counting the ones not returned because they are still locked,
    /// so the map can place node NodeIndex where it belongs from the first visit.
    /// </summary>
    public int ZoneNodeCount { get; set; }
    public string NodeType { get; set; } = string.Empty;
    public int BaseEnergyCost { get; set; }
    // co-scaled display values at Normal difficulty: the per-chapter (capped at chapter 16) +
    // zone-depth scaling applied to the base energy cost and base XP. The client shows these (×selected
    // difficulty) so the player sees the real cost/reward; the server recomputes on attempt.
    public int EffectiveEnergyCost { get; set; }
    // long — mirrors the long XP roll (int32-overflow-audit); energy cost stays int (bounded).
    public long EffectiveXpReward { get; set; }
    public int GoldReward { get; set; }
    public int ExperienceReward { get; set; }
    public int GemReward { get; set; }
    public string? PrerequisiteQuestId { get; set; }
    public int CompletionCount { get; set; }
    public DateTimeOffset? LastCompletedAt { get; set; }
    // Node depletion: Progress counts down from 100→0 over repeated attempts; the node
    // is Cleared at 0, which unlocks the next node. Client renders the depletion bar + cleared state.
    public double Progress { get; set; }
    public bool IsCleared { get; set; }
    public bool IsBossNode { get; set; }
    /// <summary>
    /// True when the player may attempt this node. The service only returns nodes whose
    /// prerequisite is satisfied, so every returned node is unlocked. The client gates the
    /// Attempt button on this flag — it must be sent explicitly (a missing field deserializes
    /// to false on the client and disables every Attempt button).
    /// </summary>
    public bool IsUnlocked { get; set; }

    /// <summary>
    /// the highest difficulty the player may ATTEMPT on this node ("Normal".."Nightmare";
    /// Hard unlocks after a Normal clear, etc.). The client must render higher tiers as locked
    /// and unselectable; the server still enforces the gate authoritatively on attempt.
    /// </summary>
    public string HighestUnlockedDifficulty { get; set; } = "Normal";

    /// <summary>
    /// True when this node's zone boss has been beaten at the difficulty this list was asked for. The
    /// boss opens only once every other node is cleared, so the whole zone was done. The client ticks
    /// these zones, and a chapter whose zones are all ticked is complete.
    /// </summary>
    public bool ZoneSwept { get; set; }

    /// <summary>
    /// How many zones this node's chapter has, counting ones still locked, for "2 of 4 zones".
    /// </summary>
    public int ChapterZoneCount { get; set; }
}

public class QuestAttemptRequest
{
    public string Difficulty { get; set; } = "Normal";
}

public class QuestResultResponse
{
    public bool Success { get; set; }
    public QuestFailureCode FailureCode { get; set; }
    public string? FailureReason { get; set; }
    // int32-overflow-audit Unit 2 — reward amounts widened to long/bigint (gold/XP/gems can lap int32
    // late-game). NewLevel stays int (Player.Level is int).
    public long GoldGranted { get; set; }
    public long ExperienceGranted { get; set; }
    public long GemsGranted { get; set; }
    public int NewLevel { get; set; }
    public long NewExperience { get; set; }
    public long NewGold { get; set; }
    public int CompletionCount { get; set; }
    public string Difficulty { get; set; } = string.Empty;
    public string DifficultyColor { get; set; } = string.Empty;
    public List<ItemGrantDTO> ItemsGranted { get; set; } = new();

    // XP progression detail. XpGained widened to long (int32-overflow-audit Unit 2 follow-up) to match
    // ExperienceGranted and the long XP roll — they share xpReward.
    public long XpGained { get; set; }
    public long CurrentLevelXp { get; set; }
    public int XpToNextLevel { get; set; }
    public int LevelsGained { get; set; }

    // Node depletion: the node's remaining Progress after this attempt, whether it is
    // now fully Cleared, and whether THIS attempt is the one that cleared it (for a client callout).
    public double NodeProgress { get; set; }
    public bool NodeCleared { get; set; }
    public bool NodeJustCleared { get; set; }
    // T44/45 (revises T26): true when this attempt completed a ZONE boss and reset that zone's nodes
    // back to fresh (the deplete→clear→boss→reset farming cycle, now scoped to the boss's own zone
    // rather than the whole chapter).
    public bool ZoneReset { get; set; }
    // The Energy pool after this attempt, so the client patches its bar without re-fetching the
    // whole profile on every click (0/0 from an older server: fall back to the profile).
    public int NewEnergyValue { get; set; }
    public int NewEnergyMax { get; set; }
    // TooFast only: how long until the next attempt is accepted.
    public int RetryAfterMs { get; set; }
    // 0.5.7.0: set when this clear would have dropped the boss's sigil. The sigil now waits behind
    // this boss battle instead of going straight into the bag.
    public CampaignBossBattleDto? BossBattle { get; set; }
}

public enum QuestFailureCode
{
    None               = 0,
    QuestNotFound      = 1,
    PrerequisiteNotMet = 2,
    InsufficientEnergy = 3,
    PlayerNotFound     = 4,
    PlayerBanned       = 5,
    DifficultyLocked   = 6,
    // the node is cleared (locked) and can't be attempted until the zone boss resets it.
    NodeCleared        = 7,
    // a zone boss can't be attempted until every preceding NON-boss node in its zone has been
    // cleared (HasEverCleared). Guard runs before any energy spend.
    ZoneBossLocked     = 8,
    // the previous attempt was under QuestConfig.MinAttemptIntervalMs ago (→ HTTP 429, RetryAfterMs set).
    TooFast            = 9,
    // 0.5.7.0: a boss battle already waits for this boss at this difficulty; beat it first (→ 409).
    BossBattleWaiting  = 10,
}
