using Microsoft.AspNetCore.Authorization;
using ROTA.Application.Interfaces;
using ROTA.Domain.Enums;

namespace ROTA.Api.Authorization;

/// <summary>
/// Passes when the signed-in player holds any of <see cref="Roles"/> right now, read from the database,
/// or is on the configured break-glass allowlist. The token's role claims last until it expires, up to
/// 15 minutes, so a role taken away used to keep working until then (audit 2026-12-11, O2).
/// </summary>
public sealed class CurrentRoleRequirement(bool allowlistCounts, params PlayerRoles[] roles) : IAuthorizationRequirement
{
    public PlayerRoles[] Roles { get; } = roles;
    public bool AllowlistCounts { get; } = allowlistCounts;
}

public sealed class CurrentRoleHandler(IPlayerRepository players, IConfiguration config)
    : AuthorizationHandler<CurrentRoleRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, CurrentRoleRequirement requirement)
    {
        var sub = context.User.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(sub) || !Guid.TryParse(sub, out var playerId))
            return;

        if (requirement.AllowlistCounts)
        {
            var allowlist = config.GetSection("Admin:PlayerIds").Get<string[]>() ?? Array.Empty<string>();
            if (allowlist.Contains(sub, StringComparer.OrdinalIgnoreCase))
            {
                context.Succeed(requirement);
                return;
            }
        }

        var player = await players.FindByIdAsync(playerId);
        if (player is null || player.IsDeleted || player.IsBanned)
            return;
        if (requirement.Roles.Any(player.HasRole))
            context.Succeed(requirement);
    }
}
