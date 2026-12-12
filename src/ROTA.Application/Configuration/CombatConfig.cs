namespace ROTA.Application.Configuration;

public class CombatConfig
{
    // Owner 2026-09-03 — crit saturation moved out by 100x. The CAPS are unchanged (crit chance still
    // tops out at +10pp, crit damage at +1.0x); only the per-point rate changed, so the same ceiling is
    // now reached at 100x the Discernment. Rationale: every Discernment sink saturated inside the first
    // 0.5% of an endgame that runs to 15M-100M Discernment, which made the stat dead for the whole
    // late game and made Attack strictly better past ~5k. Saturation points:
    //   crit chance  MaxCritChanceBonus / CritChancePerDiscernment = 0.10 / 1e-6 = 100,000 Discernment
    //   crit damage  MaxCritDamageBonus / CritDamagePerDiscernment = 1.00 / 2e-6 = 500,000 Discernment
    // NOTE the low-end cost: at 1,000 Discernment crit bonus is now +0.1pp, not the old capped +10pp.
    // Early crit is effectively base until a few tens of thousands of Discernment.
    public double BaseCritChance { get; set; } = 0.05;
    public double MaxCritChanceBonus { get; set; } = 0.10;
    public double CritChancePerDiscernment { get; set; } = 0.000001;
    public double BaseCritMultiplier { get; set; } = 1.5;
    public double MaxCritDamageBonus { get; set; } = 1.0;
    public double CritDamagePerDiscernment { get; set; } = 0.000002;

    // On-hit raid XP = summed Uniform[XpPerStaminaRollMin, XpPerStaminaRollMax] per stamina spent
    // (ResourceReward.RollSummed). Dawn-faithful: raids are the PREMIUM leveling path —
    // 1-5 XP/stamina (avg 3.0), ~2× the quest energy rate (QuestConfig.XpPerEnergyRoll* = 1.5 fixed). The
    // higher per-point XP offsets stamina's 2× LSI build cost, and raids also drop the gear/gold/loot — but
    // they're gated by combat power. ⇒ avg ~60 on a 20-stamina hit (range 20-100).
    public double XpPerStaminaRollMin { get; set; } = 1.0;
    public double XpPerStaminaRollMax { get; set; } = 5.0;

    // XP per point for a World-raid hit paid with Energy (owner, 2026-11-16): the same as a quest's
    // XP per energy (QuestConfig.XpPerEnergyRoll*), so Energy is worth the same XP wherever it is spent.
    public double EnergyHitXpPerPointMin { get; set; } = 1.5;
    public double EnergyHitXpPerPointMax { get; set; } = 1.5;

    // On-hit raid GOLD = staminaCost × Uniform[GoldPerStaminaRollMin, GoldPerStaminaRollMax]
    // (mirrors the XP roll). Replaces the old flat RaidDefinition.GoldPerStamina multiplier.
    public double GoldPerStaminaRollMin { get; set; } = 3.0;
    public double GoldPerStaminaRollMax { get; set; } = 8.0;

    // ── T56 — health cost per hit ───────────────────────────────────────────────────────────────
    // Ordinary/guild raids pay a flat health cost by difficulty. The Gauntlet pays a Defense-scaled
    // mob-damage curve that ramps past GauntletHealthRampStage (~stage 200) to reflect late-game
    // difficulty. Health regenerates via the class rate; running out does NOT block a hit (PHASE-2:
    // optional 0-health gate). All values are appsettings-overridable for tuning.
    public Dictionary<string, int> RaidHealthCostByDifficulty { get; set; } = new()
    {
        ["Normal"] = 5, ["Hard"] = 10, ["Legendary"] = 20, ["Nightmare"] = 40,
    };
    public int RaidHealthCostDefault { get; set; } = 5;

    // World raids hit back (owner, 2026-12-10): for each base hit (x20 is twenty), this share of your max
    // Health plus the flat cost above, never more than the cap for one press, then softened by Defense on
    // the Gauntlet's rule below.
    public double WorldRaidHealthPercent { get; set; } = 0.02;
    public int    WorldRaidHealthMax { get; set; } = 25_000;

    // Early players (owner, 2026-12-12): below this level no hit takes more than this much Health:
    // world, guild and ordinary raids, the Gauntlet and campaign boss battles alike, whatever the hit
    // size. Defense still softens a cost first where it applies.
    public int EarlyHealthCapBelowLevel { get; set; } = 250;
    public int EarlyHealthCapPerHit { get; set; } = 5;

    /// <summary>A hit's Health cost after the early-player cap.</summary>
    public int CapEarlyHealthCost(int cost, int level)
        => level < EarlyHealthCapBelowLevel ? Math.Min(cost, EarlyHealthCapPerHit) : cost;

    /// <summary>
    /// The least time between two raid hits by one player, in milliseconds (0 = no limit). One hit
    /// is one request whatever its size, so x20 is unaffected. Quests have had the same 0.8 s since
    /// 2026-10-12; raids had none, and a live log showed hits 0.115 s apart (2026-11-13).
    /// </summary>
    public int MinRaidHitIntervalMs { get; set; } = 800;

    public double GauntletHealthBaseDamage { get; set; } = 8.0;
    public double GauntletHealthPerStage { get; set; } = 0.25;
    public int    GauntletHealthRampStage { get; set; } = 200;
    public double GauntletHealthRampPerStage { get; set; } = 2.0;
    // Defense reduces incoming Gauntlet damage by a FRACTION per point (capped), so high defense
    // softens but never zeroes the hit — damage stays noticeable at every stage.
    public double GauntletHealthDefenseReductionPerPoint { get; set; } = 0.001;
    public double GauntletHealthDefenseReductionMax { get; set; } = 0.8;

    // System 22 Phase A follow-up — Hoard scales raid threshold/kill CHANCE drops (item/magic/unit/
    // legion) exactly like ProcessQuestLootAsync scales quest chance drops. The boosted chance is
    // clamped at MaxThresholdDropChance, and the clamp never *lowers* a base that is already higher
    // (a base 1.0 "always" drop stays 1.0). Mirrors QuestConfig.MaxDropChance. Guaranteed (unconditional
    // gear) drops never pass through this scaling.
    public double MaxThresholdDropChance { get; set; } = 0.95;
}
