namespace ROTA.Application.Models;

public class LegionConfig
{
    // Master dominance dial: tune down by playtest to keep legion below ~90% of a hit.
    // Applied in combat (RaidService) and to LegionPowerResult.PowerPerHit, the number the Legion
    // screen shows. appsettings.json sets 0.75 since 0.5.2.5 (owner): at 1.0 a full legion was 70-80% of a hit;
    // 0.75 aims for roughly 65-80%, substantial without being the whole hit.
    public double PowerScaling { get; set; } = 1.0;

    // Given once to every player, the first time the Legion screen loads (0.5.2.5). A row that ever
    // existed counts as given, even one crafted away, so nothing here can be claimed twice.
    public List<string> StarterLegionIds { get; set; } = new() { "legion_warband" };
    public List<string> StarterUnitIds   { get; set; } = new() { "troop_militia" };

    // Unit-type coefficients: General {Atk:2.0, Def:0.4}, Troop {Atk:1.44, Def:0.36}
    // These mirror DotD's per-unit-type coefficients.
    public Dictionary<string, UnitCoefficients> UnitCoefficients { get; set; } = new()
    {
        ["General"] = new UnitCoefficients { Atk = 2.00, Def = 0.40 },
        ["Troop"]   = new UnitCoefficients { Atk = 1.44, Def = 0.36 },
    };

    // Aggregate cap on unit-ability proc bonuses: cap = MaxUnitProcBonus × preProc.
    // Separate from MagicConfig.MaxAggregateProcBonus (each has its own cap).
    public double MaxUnitProcBonus { get; set; } = 5.0;
}

public class UnitCoefficients
{
    public double Atk { get; set; }
    public double Def { get; set; }
}
