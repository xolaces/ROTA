using ROTA.Domain.Enums;

namespace ROTA.Application.Configuration;

// Campaign boss battles (0.5.7.0, appsettings "CampaignBossConfig"). A battle is sized for one player:
// about one full Stamina bar of hits at the level a player usually reaches that boss on Normal. The
// first table came from a campaign-only run with an even stat build and no legion or gear, so a
// player who also raids finds them a little softer. Tune here; no client release is needed.
public class CampaignBossConfig
{
    // Normal-difficulty health per zone boss, keyed by the boss node's quest id.
    public Dictionary<string, long> NormalHpByBoss { get; set; } = new();

    // Used for a boss missing from the table above.
    public long DefaultNormalHp { get; set; } = 10_000;

    // The same steps raids use for difficulty.
    public Dictionary<string, double> DifficultyHpMultipliers { get; set; } = new()
    {
        ["Normal"]    = 1.0,
        ["Hard"]      = 1.4,
        ["Legendary"] = 2.0,
        ["Nightmare"] = 3.6,
    };

    public long HpFor(string questId, QuestDifficulty difficulty)
    {
        long normal = NormalHpByBoss.TryGetValue(questId, out var hp) && hp > 0 ? hp : DefaultNormalHp;
        double mult = DifficultyHpMultipliers.TryGetValue(difficulty.ToString(), out var m) && m > 0 ? m : 1.0;
        return Math.Max(1L, (long)Math.Round(normal * mult));
    }
}
