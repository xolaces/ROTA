namespace ROTA.Application.Models;

// One campaign boss battle hit's damage, worked out by the raid damage code, plus the player's Hoard
// gold multiplier so the hit's gold matches a raid hit's.
public sealed record CampaignBossDamage(long Damage, bool IsCrit, double CritMultiplier, double HoardGoldMultiplier);
