using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ROTA.Application.Interfaces;
using ROTA.Domain.Enums;

namespace ROTA.Api.SignalR;

/// <summary>
/// Maintenance closes the game for players, but the gate only sees new requests: a chat socket opened
/// before it stays open, and an idle player never learns the game is closed. Every few seconds while
/// maintenance is on, this tells each player's open chat connection ("Maintenance", with the owner's
/// line) so the client covers the game at once, then closes the connection. New ones are already
/// refused by the gate. Admin and Developer accounts stay connected: they pass the gate, so the owner
/// can check a build before reopening.
/// </summary>
public sealed class MaintenanceDropService : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    private readonly IServiceNoticeStore _notices;
    private readonly IHubContext<ChatHub> _hub;
    private readonly ChatConnections _connections;
    private readonly ILogger<MaintenanceDropService> _log;
    private readonly int _closeAfterMs;

    public MaintenanceDropService(IServiceNoticeStore notices, IHubContext<ChatHub> hub,
        ChatConnections connections, ILogger<MaintenanceDropService> log, int closeAfterMs = 1500)
    {
        _notices = notices;
        _hub = hub;
        _connections = connections;
        _log = log;
        _closeAfterMs = closeAfterMs;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Maintenance sweep failed"); }

            try { await Task.Delay(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass. While maintenance is on, warns and closes every player's chat connection;
    /// returns how many it closed.</summary>
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        var notice = await _notices.GetAsync(ct);
        if (!notice.Maintenance) return 0;

        var players = _connections.Open().Where(c => !IsStaff(c)).ToList();
        if (players.Count == 0) return 0;

        foreach (var c in players)
        {
            try { await _hub.Clients.Client(c.ConnectionId).SendAsync("Maintenance", notice.MaintenanceMessage ?? "", ct); }
            catch (Exception) { /* closing the connection below is what matters */ }
        }

        // A moment for the message to reach the client before its socket goes.
        if (_closeAfterMs > 0) await Task.Delay(_closeAfterMs, ct);

        foreach (var c in players)
        {
            c.Abort();
            _connections.Remove(c.ConnectionId);
        }
        _log.LogInformation("Maintenance: closed {Count} player chat connection(s).", players.Count);
        return players.Count;
    }

    private static bool IsStaff(HubCallerContext c)
        => c.User?.IsInRole(nameof(PlayerRoles.Admin)) == true
        || c.User?.IsInRole(nameof(PlayerRoles.Developer)) == true;
}
