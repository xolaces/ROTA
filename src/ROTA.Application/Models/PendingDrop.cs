namespace ROTA.Application.Models;

// a deferred raid collection drop (magic / unit / legion / gear). Rolled on the killing hit and
// stored as JSON on the participant row, then GRANTED via the matching service when the participant
// presses Loot. Inventory items use ItemsEarnedJson; gold + XP are NOT deferred (on-hit rewards).
// Kind "Stat" is points added straight to a stat: Id is Attack, Defense or Discernment, Quantity the total.
public sealed class PendingDrop
{
    public const string StatKind = "Stat";

    public string Kind { get; set; } = string.Empty;   // "Magic" | "Unit" | "Legion" | "Gear" | "Stat"
    public string Id { get; set; } = string.Empty;
    public int Quantity { get; set; } = 1;
}
