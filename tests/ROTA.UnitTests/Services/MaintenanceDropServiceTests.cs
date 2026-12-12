using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ROTA.Api.SignalR;
using ROTA.Application.Interfaces;

namespace ROTA.UnitTests.Services;

/// <summary>
/// 0.5.6.1 — maintenance drops players. While it is on, every player's open chat connection is told
/// ("Maintenance", with the owner's line) and closed; Admin and Developer connections stay.
/// </summary>
public class MaintenanceDropServiceTests
{
    private sealed class FakeNotices : IServiceNoticeStore
    {
        public ServiceNotice Notice = ServiceNotice.None;
        public Task<ServiceNotice> GetAsync(CancellationToken ct = default) => Task.FromResult(Notice);
        public Task SetMaintenanceAsync(bool on, string? message, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetMotdAsync(string? text, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static Mock<HubCallerContext> Connection(string id, string? role = null)
    {
        var ctx = new Mock<HubCallerContext>();
        ctx.Setup(c => c.ConnectionId).Returns(id);
        var claims = role is null ? Array.Empty<Claim>() : new[] { new Claim(ClaimTypes.Role, role) };
        ctx.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
        return ctx;
    }

    private static (MaintenanceDropService svc, ChatConnections open, Mock<ISingleClientProxy> proxy, FakeNotices notices)
        Build(params Mock<HubCallerContext>[] connections)
    {
        var open = new ChatConnections();
        foreach (var c in connections) open.Add(Guid.NewGuid(), c.Object);

        var proxy = new Mock<ISingleClientProxy>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Client(It.IsAny<string>())).Returns(proxy.Object);
        var hub = new Mock<IHubContext<ChatHub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        var notices = new FakeNotices();
        var svc = new MaintenanceDropService(notices, hub.Object, open,
            NullLogger<MaintenanceDropService>.Instance, closeAfterMs: 0);
        return (svc, open, proxy, notices);
    }

    [Fact]
    public async Task Open_NobodyIsTouched()
    {
        var player = Connection("p1");
        var (svc, open, proxy, _) = Build(player);

        (await svc.SweepAsync()).Should().Be(0);

        player.Verify(c => c.Abort(), Times.Never);
        open.Open().Should().HaveCount(1);
        proxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Closed_PlayersAreToldAndClosed_StaffStay()
    {
        var player = Connection("p1");
        var other  = Connection("p2", "Player");
        var admin  = Connection("a1", "Admin");
        var dev    = Connection("d1", "Developer");
        var (svc, open, proxy, notices) = Build(player, other, admin, dev);
        notices.Notice = new ServiceNotice(true, "Back at 9.", null);

        (await svc.SweepAsync()).Should().Be(2);

        player.Verify(c => c.Abort(), Times.Once);
        other.Verify(c => c.Abort(), Times.Once);
        admin.Verify(c => c.Abort(), Times.Never);
        dev.Verify(c => c.Abort(), Times.Never);
        open.Open().Select(c => c.ConnectionId).Should().BeEquivalentTo(new[] { "a1", "d1" });
        proxy.Verify(p => p.SendCoreAsync("Maintenance",
            It.Is<object?[]>(a => a.Length == 1 && (string?)a[0] == "Back at 9."),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Closed_ASecondSweepFindsNothingLeft()
    {
        var player = Connection("p1");
        var (svc, _, _, notices) = Build(player);
        notices.Notice = new ServiceNotice(true, null, null);

        (await svc.SweepAsync()).Should().Be(1);
        (await svc.SweepAsync()).Should().Be(0);
        player.Verify(c => c.Abort(), Times.Once);
    }
}
