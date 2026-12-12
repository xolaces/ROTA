using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using ROTA.Application.Interfaces;

namespace ROTA.Api.SignalR;

/// <summary>Keeps each open chat connection so the server can close a player's sockets itself.</summary>
public sealed class ChatConnections : IChatConnections
{
    private readonly ConcurrentDictionary<string, (Guid PlayerId, HubCallerContext Context)> _open = new();

    public void Add(Guid playerId, HubCallerContext context) => _open[context.ConnectionId] = (playerId, context);

    public void Remove(string connectionId) => _open.TryRemove(connectionId, out _);

    /// <summary>Every open connection right now (a copy, safe to walk while sockets come and go).</summary>
    public IReadOnlyList<HubCallerContext> Open() => _open.Values.Select(v => v.Context).ToList();

    public void CloseAllFor(Guid playerId)
    {
        foreach (var (id, entry) in _open)
        {
            if (entry.PlayerId != playerId) continue;
            entry.Context.Abort();
            _open.TryRemove(id, out _);
        }
    }
}
