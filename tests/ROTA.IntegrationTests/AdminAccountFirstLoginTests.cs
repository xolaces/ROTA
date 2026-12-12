using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ROTA.Application.Interfaces;
using ROTA.Infrastructure.Persistence;
using ROTA.Shared.DTOs;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace ROTA.IntegrationTests;

// An account the owner makes (admin CLI create-account) against real Postgres and Redis: it logs in with
// the temporary password, its profile asks for a new one, and changing the password ends that.
public class AdminAccountFirstLoginTests : IAsyncLifetime
{
    private const string Temporary = "Temp-Pass-1234";
    private const string Chosen = "Own-Choice-5678";

    private PostgreSqlContainer _postgres = null!;
    private RedisContainer _redis = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(TestContainerImages.Postgres)
            .WithDatabase("rota_admin_account_test")
            .WithUsername("test")
            .WithPassword("test")
            .Build();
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
                        // The gate stays on: an owner-made account needs no beta key.
                        ["BetaGate:Enabled"]                    = "true",
                    }));
            });

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RotaDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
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

    private async Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password)
        => await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = email, Password = password });

    [Fact]
    public async Task AnOwnerMadeAccount_AsksForANewPassword_UntilOneIsChosen()
    {
        var email = "family_" + Guid.NewGuid().ToString("N")[..8] + "@rota.test";
        var username = "Family_" + Guid.NewGuid().ToString("N")[..6];
        using (var scope = _factory.Services.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthService>();
            var made = await auth.CreateAccountByAdminAsync(email, username, Temporary);
            made.Status.Should().Be(AdminAccountStatus.Created);
            (await auth.CreateAccountByAdminAsync(email, username + "x", Temporary)).Status
                .Should().Be(AdminAccountStatus.Duplicate, "the email is taken now");
        }

        var client = _factory.CreateClient();
        var login = await LoginAsync(client, email, Temporary);
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var tokens = (await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        tokens.RequiresTermsAcceptance.Should().BeTrue("the player accepts the terms themselves");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);

        var profile = (await client.GetFromJsonAsync<PlayerProfileResponse>("/api/players/me"))!;
        profile.MustChangePassword.Should().BeTrue();
        profile.Username.Should().Be(username);

        var change = await client.PostAsJsonAsync("/api/auth/change-password",
            new ChangePasswordRequest { CurrentPassword = Temporary, NewPassword = Chosen });
        change.StatusCode.Should().Be(HttpStatusCode.OK, await change.Content.ReadAsStringAsync());
        var fresh = (await change.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fresh.AccessToken);

        (await client.GetFromJsonAsync<PlayerProfileResponse>("/api/players/me"))!
            .MustChangePassword.Should().BeFalse();
        (await LoginAsync(_factory.CreateClient(), email, Temporary)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "the temporary password is gone");
        (await LoginAsync(_factory.CreateClient(), email, Chosen)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
