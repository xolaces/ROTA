using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Infrastructure.Persistence;
using ROTA.Shared.DTOs;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

// Maintenance mode through the real pipeline: Redis-held switch, the middleware's place after
// authentication (an Admin token must pass), and the paths that stay open while the game is closed.
public class MaintenanceModeTests : IAsyncLifetime
{
    private const string Password = "Test-Password-1!";
    private const string Line = "Back at nine.";

    private PostgreSqlContainer _postgres = null!;
    private RedisContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _anon = null!;
    private HttpClient _player = null!;
    private HttpClient _admin = null!;
    private HttpClient _dev = null!;

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_maintenance_test").WithUsername("test").WithPassword("test").Build();
        _redis = new RedisBuilder(TestContainerImages.Redis).Build();
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.UseContentRoot(FindApiContentRoot());
                host.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
                        ["ConnectionStrings:Redis"]             = _redis.GetConnectionString(),
                        ["Seed:AdminPassword"]                  = "",
                        ["RateLimitConfig:AuthRequestsPerWindow"]   = "100000",
                        ["RateLimitConfig:PlayerRequestsPerWindow"] = "100000",
                    }));
            });

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RotaDbContext>().Database.MigrateAsync();

        _anon = _factory.CreateClient();
        await CreatePlayerAsync("maint_player", admin: false);
        await CreatePlayerAsync("maint_admin", admin: true);
        await CreatePlayerAsync("maint_dev", admin: false, dev: true);
        _player = await SignInAsync("maint_player");
        _admin  = await SignInAsync("maint_admin");
        _dev    = await SignInAsync("maint_dev");
    }

    public async Task DisposeAsync()
    {
        _anon?.Dispose(); _player?.Dispose(); _admin?.Dispose(); _dev?.Dispose();
        _factory?.Dispose();
        if (_redis is not null) await _redis.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    private static string FindApiContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ROTA.slnx")))
            dir = dir.Parent;
        if (dir is null) throw new InvalidOperationException("Could not locate the repo root (ROTA.slnx).");
        return Path.Combine(dir.FullName, "src", "ROTA.Api");
    }

    private async Task CreatePlayerAsync(string username, bool admin, bool dev = false)
    {
        using var scope = _factory.Services.CreateScope();
        var players = scope.ServiceProvider.GetRequiredService<IPlayerRepository>();
        var p = Player.Create(username, $"{username}@rota.test", BCrypt.Net.BCrypt.HashPassword(Password, 12));
        if (admin) p.GrantRole(PlayerRoles.Admin);
        if (dev) p.GrantRole(PlayerRoles.Developer);
        await players.CreateAsync(p);
    }

    private async Task<HttpClient> SignInAsync(string username)
    {
        var client = _factory.CreateClient();
        var res = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest { Email = $"{username}@rota.test", Password = Password });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var auth = await res.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return client;
    }

    // Set through the DI singleton so its five-second cache is reset with the write.
    private Task SetMaintenance(bool on)
        => _factory.Services.GetRequiredService<IServiceNoticeStore>().SetMaintenanceAsync(on, on ? Line : null);

    [Fact]
    public async Task WhileClosed_PlayersGet503_TheOpenPathsAnswer_AndAnAdminGetsIn()
    {
        await SetMaintenance(true);
        try
        {
            // A signed-in player is turned away with the owner's line.
            var res = await _player.GetAsync("/api/players/me");
            res.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            res.Headers.RetryAfter.Should().NotBeNull();
            using (var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
            {
                body.RootElement.GetProperty("maintenance").GetBoolean().Should().BeTrue();
                body.RootElement.GetProperty("message").GetString().Should().Be(Line);
            }

            // The status endpoint and health stay open; status reports the switch.
            var status = await _anon.GetAsync("/api/status");
            status.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync()))
                body.RootElement.GetProperty("maintenance").GetBoolean().Should().BeTrue();
            (await _anon.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);

            // Login stays open (an admin has to be able to sign in to check the build).
            using (var fresh = await SignInAsync("maint_player")) { }

            // An Admin token passes: the gate runs after authentication.
            (await _admin.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await SetMaintenance(false);
        }

        (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK,
            "switching maintenance off reopens the game at once");
    }

    [Fact]
    public async Task TheInGameSwitch_IsAdminOnly_AndStaysReachableWhileClosed()
    {
        try
        {
            // A player can neither read nor flip it.
            (await _player.GetAsync("/api/maintenance")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await _player.PostAsJsonAsync("/api/maintenance", new { on = true, message = Line }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK,
                "a refused switch changes nothing");

            // The admin closes the game from the client.
            var on = await _admin.PostAsJsonAsync("/api/maintenance", new { on = true, message = Line });
            on.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await on.Content.ReadAsStringAsync()))
            {
                body.RootElement.GetProperty("maintenance").GetBoolean().Should().BeTrue();
                body.RootElement.GetProperty("message").GetString().Should().Be(Line);
            }
            (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

            // While closed, the admin still reads and flips the switch.
            using (var body = JsonDocument.Parse(await (await _admin.GetAsync("/api/maintenance")).Content.ReadAsStringAsync()))
                body.RootElement.GetProperty("maintenance").GetBoolean().Should().BeTrue();
            var off = await _admin.PostAsJsonAsync("/api/maintenance", new { on = false });
            off.StatusCode.Should().Be(HttpStatusCode.OK);
            using (var body = JsonDocument.Parse(await off.Content.ReadAsStringAsync()))
                body.RootElement.GetProperty("maintenance").GetBoolean().Should().BeFalse();

            (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK,
                "the in-game switch reopens the game at once");

            // A dev account can do the same, and plays on while the game is closed.
            (await _dev.PostAsJsonAsync("/api/maintenance", new { on = true })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await _dev.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _dev.PostAsJsonAsync("/api/maintenance", new { on = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _player.GetAsync("/api/players/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await SetMaintenance(false);
        }
    }

    // A chat socket through the real WebSocket path, the way the WebGL client holds one: the socket is
    // one long request, already past the gate, so only the server closing it ends it.
    private HubConnection ChatFor(HttpClient signedIn)
    {
        var token = signedIn.DefaultRequestHeaders.Authorization!.Parameter;
        return new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/chat?access_token=" + token, o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (ctx, ct) =>
                    await _factory.Server.CreateWebSocketClient().ConnectAsync(ctx.Uri, ct);
            })
            .Build();
    }

    [Fact]
    public async Task Closing_TellsEachPlayersOpenChat_AndClosesIt_WhileStaffStay()
    {
        await using var player = ChatFor(_player);
        await using var admin  = ChatFor(_admin);

        var told   = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.On<string>("Maintenance", line => told.TrySetResult(line));
        player.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        bool adminTold = false;
        admin.On<string>("Maintenance", _ => adminTold = true);

        await player.StartAsync();
        await admin.StartAsync();

        await SetMaintenance(true);
        try
        {
            (await told.Task.WaitAsync(TimeSpan.FromSeconds(20))).Should().Be(Line,
                "a connected player is told the game closed, with the owner's line");
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            player.State.Should().Be(HubConnectionState.Disconnected);

            admin.State.Should().Be(HubConnectionState.Connected, "staff pass maintenance and stay connected");
            adminTold.Should().BeFalse();

            // Coming back while closed is refused.
            await using var again = ChatFor(_player);
            var reconnect = () => again.StartAsync();
            await reconnect.Should().ThrowAsync<Exception>();
        }
        finally
        {
            await SetMaintenance(false);
        }
    }
}
