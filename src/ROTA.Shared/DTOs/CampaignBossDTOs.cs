namespace ROTA.Shared.DTOs;

// A campaign boss battle waiting for the player (0.5.7.0). Clearing a zone boss when its sigil would
// drop starts one; beating it gives the sigil.
public class CampaignBossBattleDto
{
    public Guid Id { get; set; }
    // The boss node it came from, and where that sits in the campaign.
    public string QuestId { get; set; } = string.Empty;
    public string QuestName { get; set; } = string.Empty;
    public int Chapter { get; set; }
    public int ZoneIndex { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public string Difficulty { get; set; } = "Normal";
    // The boss as its raid: name and painting.
    public string BossName { get; set; } = string.Empty;
    public string ArtKey { get; set; } = string.Empty;
    public long MaxHp { get; set; }
    public long CurrentHp { get; set; }
    public int HitCount { get; set; }
    // What a x1 hit costs. A x5 hit costs five times the Stamina and the same Health.
    public int StaminaPerHit { get; set; }
    public int HealthPerHit { get; set; }
    // The prize.
    public string SigilItemId { get; set; } = string.Empty;
    public string SigilName { get; set; } = string.Empty;
    public string SigilArtKey { get; set; } = string.Empty;
    public string SigilRarity { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class CampaignBossHitRequest
{
    public int HitSize { get; set; } = 1;
}

public class CampaignBossHitResponse
{
    public bool Success { get; set; }
    public CampaignBossHitFailureCode FailureCode { get; set; }
    public string? FailureReason { get; set; }
    // TooFast only: how long until the next hit is accepted.
    public int RetryAfterMs { get; set; }

    public long DamageDealt { get; set; }
    public bool IsCrit { get; set; }
    public double CritMultiplier { get; set; }
    public long CurrentHp { get; set; }
    public long MaxHp { get; set; }
    public int HitCount { get; set; }
    public bool IsDefeated { get; set; }

    public int NewStaminaValue { get; set; }
    public int NewStaminaMax { get; set; }
    public int NewHealthValue { get; set; }
    public int NewHealthMax { get; set; }
    public int HealthLost { get; set; }

    public long XpGained { get; set; }
    public long GoldGained { get; set; }
    public int NewPlayerLevel { get; set; }
    public long NewPlayerExperience { get; set; }
    public long NewPlayerGold { get; set; }
    public int XpToNextLevel { get; set; }
    public int LevelsGained { get; set; }

    // Set on the hit that beats the boss: the sigil, now in the bag.
    public ItemGrantDTO? Sigil { get; set; }
}

public enum CampaignBossHitFailureCode
{
    None                = 0,
    NotFound            = 1,  // no such battle for this player (already won, or never existed) → 404
    InvalidHitSize      = 2,  // only x1 and x5 → 400
    InsufficientStamina = 3,  // → 422
    HealthEmpty         = 4,  // Health is at 0; nothing is spent → 422
    TooFast             = 5,  // under CombatConfig.MinRaidHitIntervalMs since the last hit → 429
}
