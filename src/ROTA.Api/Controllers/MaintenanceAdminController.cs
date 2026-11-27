using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;

namespace ROTA.Api.Controllers;

/// <summary>
/// The maintenance switch from inside the game, for dev and admin accounts only (owner, 2026-11-26).
/// The admin CLI on the server does the same; this one needs no SSH. Admin and Developer tokens pass
/// the maintenance gate, so the switch stays reachable while the game is closed. Every change is
/// audited by <c>AuditLogMiddleware</c> (POST) and logged with the acting account's id.
/// </summary>
[ApiController]
[Route("api/maintenance")]
[Authorize(Policy = "DevOrAdmin")]
public sealed class MaintenanceAdminController : ControllerBase
{
    private readonly IServiceNoticeStore _notices;
    private readonly ILogger<MaintenanceAdminController> _log;

    public MaintenanceAdminController(IServiceNoticeStore notices, ILogger<MaintenanceAdminController> log)
    {
        _notices = notices;
        _log = log;
    }

    [HttpGet]
    [ProducesResponseType(typeof(MaintenanceStateResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var n = await _notices.GetAsync(ct);
        return Ok(new MaintenanceStateResponse(n.Maintenance, n.MaintenanceMessage));
    }

    [HttpPost]
    [ProducesResponseType(typeof(MaintenanceStateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Set([FromBody] SetMaintenanceRequest? request, CancellationToken ct)
    {
        if (request is null) return BadRequest(new { error = "Body required." });

        await _notices.SetMaintenanceAsync(request.On, request.On ? request.Message : null, ct);
        var n = await _notices.GetAsync(ct);

        _log.LogWarning("Maintenance switched {State} by {PlayerId}",
            n.Maintenance ? "ON" : "off", User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value);
        return Ok(new MaintenanceStateResponse(n.Maintenance, n.MaintenanceMessage));
    }
}

public sealed record SetMaintenanceRequest(bool On, string? Message);
public sealed record MaintenanceStateResponse(bool Maintenance, string? Message);
