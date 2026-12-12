namespace ROTA.Domain.Enums;

/// <summary>
/// The four Gauntlet leagues, by level (owner-locked 2026-06-10: 1–999 / 1000–2499 /
/// 2500–4999 / 5000+; the Ancient bracket was added because late-game power differences are
/// huge). Renamed 2026-12-11 after the Gauntlet bosses' titles; the stored value is the number,
/// so existing entries keep their league. The band a player falls into is locked at first entry
/// for the cycle. Boundaries are tunable via <c>GauntletConfig.LeagueBounds</c>.
/// </summary>
public enum GauntletLeague
{
    /// <summary>Levels 1–999.</summary>
    Warden = 0,

    /// <summary>Levels 1000–2499.</summary>
    Sentinel = 1,

    /// <summary>Levels 2500–4999.</summary>
    Vanguard = 2,

    /// <summary>Levels 5000+ — the late-game bracket.</summary>
    Ancient = 3,
}
