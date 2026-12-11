using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Moq;
using ROTA.Api.Authorization;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using Xunit;

namespace ROTA.UnitTests.Security;

public class StandardCheckFixTests
{
    private static ClaimsPrincipal SignedIn(Guid id, params string[] roles)
    {
        var claims = new List<Claim> { new("sub", id.ToString()) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static async Task<bool> PassesAsync(Player? stored, ClaimsPrincipal user, CurrentRoleRequirement req,
        string[]? allowlist = null)
    {
        var players = new Mock<IPlayerRepository>();
        players.Setup(p => p.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(
            (allowlist ?? Array.Empty<string>()).Select((v, i) => new KeyValuePair<string, string?>($"Admin:PlayerIds:{i}", v)))
            .Build();
        var ctx = new AuthorizationHandlerContext(new[] { req }, user, null);
        await new CurrentRoleHandler(players.Object, cfg).HandleAsync(ctx);
        return ctx.HasSucceeded;
    }

    [Fact]
    public async Task RoleTakenAway_StopsWorkingAtOnce_EvenWithTheOldClaim()
    {
        var p = Player.Create("modman", "mod@rota.test", "hash");
        // Token still says Moderator; the database no longer does.
        var ok = await PassesAsync(p, SignedIn(p.Id, nameof(PlayerRoles.Moderator)),
            new CurrentRoleRequirement(false, PlayerRoles.Admin, PlayerRoles.Moderator));
        ok.Should().BeFalse();
    }

    [Fact]
    public async Task CurrentRole_Passes()
    {
        var p = Player.Create("modman", "mod@rota.test", "hash");
        p.GrantRole(PlayerRoles.Moderator);
        var ok = await PassesAsync(p, SignedIn(p.Id),
            new CurrentRoleRequirement(false, PlayerRoles.Admin, PlayerRoles.Moderator));
        ok.Should().BeTrue();
    }

    [Fact]
    public async Task Allowlist_StillOpensAdminRoutes()
    {
        var id = Guid.NewGuid();
        var ok = await PassesAsync(null, SignedIn(id), new CurrentRoleRequirement(true, PlayerRoles.Admin),
            new[] { id.ToString() });
        ok.Should().BeTrue();
    }
}
