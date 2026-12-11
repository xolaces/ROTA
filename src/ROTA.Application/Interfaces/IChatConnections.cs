namespace ROTA.Application.Interfaces;

/// <summary>
/// Closes a player's open chat connections. A chat socket checks the sign-in only when it opens, so
/// without this a ban, logout everywhere, password change or role change left an open socket reading
/// and posting as that player (audit 2026-12-11, O1).
/// </summary>
public interface IChatConnections
{
    void CloseAllFor(Guid playerId);
}
