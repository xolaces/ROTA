using ROTA.Domain.Enums;

namespace ROTA.Domain.Entities;

// A campaign boss battle waiting for its player (0.5.7.0). When clearing a zone boss would drop its
// sigil, the clear starts one of these instead; the player hits it with raid damage, and the sigil is
// theirs when it falls. One waits per player, boss and difficulty. It is not a raid: no participants,
// no chat, no list, no timer. The row is deleted when the boss falls.
public class CampaignBossBattle
{
    // Required by EF Core
    private CampaignBossBattle() { }

    public static CampaignBossBattle Create(
        Guid playerId, string questId, QuestDifficulty difficulty,
        string sigilItemId, string raidDefinitionId, long maxHp)
    {
        if (maxHp <= 0) throw new ArgumentOutOfRangeException(nameof(maxHp), "A boss battle needs health.");
        var now = DateTimeOffset.UtcNow;
        return new CampaignBossBattle
        {
            Id               = Guid.NewGuid(),
            PlayerId         = playerId,
            QuestId          = questId,
            Difficulty       = difficulty,
            SigilItemId      = sigilItemId,
            RaidDefinitionId = raidDefinitionId,
            MaxHp            = maxHp,
            CurrentHp        = maxHp,
            HitCount         = 0,
            CreatedAt        = now,
            UpdatedAt        = now,
        };
    }

    public Guid Id { get; private set; }
    public Guid PlayerId { get; private set; }
    public string QuestId { get; private set; } = string.Empty;
    public QuestDifficulty Difficulty { get; private set; }
    public string SigilItemId { get; private set; } = string.Empty;
    // The raid the sigil summons: its name, painting and tags (for legion tag affinity).
    public string RaidDefinitionId { get; private set; } = string.Empty;
    public long MaxHp { get; private set; }
    public long CurrentHp { get; private set; }
    public int HitCount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsDefeated => CurrentHp <= 0;

    public void TakeHit(long damage)
    {
        CurrentHp = Math.Max(0, CurrentHp - Math.Max(0, damage));
        HitCount++;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
