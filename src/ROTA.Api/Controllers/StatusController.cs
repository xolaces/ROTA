using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;

namespace ROTA.Api.Controllers;

/// <summary>
/// What the owner is telling players right now. Anonymous and open during maintenance: the client
/// reads it for the message of the day, and polls it while closed to know when to come back.
/// <para><c>MinClientVersion</c> (config <c>Client:MinimumVersion</c>, e.g. env
/// <c>Client__MinimumVersion=0.5.1.0</c>): a cached client older than this asks the player to reload
/// and cannot be waved away. Unset, no client is turned back.</para>
/// </summary>
[ApiController]
[Route("api/status")]
[AllowAnonymous]
public sealed class StatusController : ControllerBase
{
    private readonly IServiceNoticeStore _notices;
    private readonly IConfiguration _config;

    public StatusController(IServiceNoticeStore notices, IConfiguration config)
    {
        _notices = notices;
        _config = config;
    }

    [HttpGet]
    [ProducesResponseType(typeof(ServiceStatusResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var n = await _notices.GetAsync(ct);
        var min = _config["Client:MinimumVersion"];
        return Ok(new ServiceStatusResponse(n.Maintenance, n.MaintenanceMessage, n.Motd,
            string.IsNullOrWhiteSpace(min) ? null : min.Trim()));
    }
}

public sealed record ServiceStatusResponse(bool Maintenance, string? Message, string? Motd, string? MinClientVersion = null);
