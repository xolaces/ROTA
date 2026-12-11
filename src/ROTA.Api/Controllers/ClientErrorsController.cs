using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;
using ROTA.Application.Models;
using ROTA.Domain.Enums;

namespace ROTA.Api.Controllers;

/// <summary>
/// Errors from players' browsers (web/error-report.js in the client repo). Anonymous on purpose: the
/// page reports a game that has crashed, or never loaded, when there is nobody signed in to ask.
/// Reports are cleaned, grouped and capped; a fault not seen before lands in the ops dashboard as a
/// bug report.
/// </summary>
[ApiController]
public sealed class ClientErrorsController : ControllerBase
{
    private const int EveryonePerHour = 600;
    private const int PerIpPerHour = 20;

    private readonly IClientErrorStore _store;
    private readonly ISubmissionRateLimiter _limiter;
    private readonly IEmailNotificationService _notify;

    public ClientErrorsController(IClientErrorStore store, ISubmissionRateLimiter limiter, IEmailNotificationService notify)
    {
        _store = store;
        _limiter = limiter;
        _notify = notify;
    }

    [HttpPost("api/client-errors")]
    [AllowAnonymous]
    [RequestSizeLimit(16 * 1024)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Report([FromBody] ClientErrorRequest req, CancellationToken ct)
    {
        var report = ClientErrorReport.Create(req.Kind, req.Message, req.Stack, req.Version,
            Request.Headers.UserAgent.ToString());
        if (report is null) return BadRequest(new { message = "Nothing to report." });

        // One shared hourly allowance (the empty id) on top of the per-address one.
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (!await _limiter.TryConsumeAsync("clienterror", Guid.Empty, ip, EveryonePerHour, PerIpPerHour, ct))
            return StatusCode(StatusCodes.Status429TooManyRequests);

        if (await _store.RecordAsync(report, ct))
        {
            var line = report.Message.Split('\n')[0];
            if (line.Length > 100) line = line[..100];
            await _notify.QueueAsync(new EmailPayload
            {
                Type = EmailType.BugReport,
                Subject = "New game error: " + line,
                Summary = $"First seen in {report.Version}: {line}",
                TriggeringSystem = "ClientErrors",
                Detail = new Dictionary<string, object?>
                {
                    ["fingerprint"] = report.Fingerprint,
                    ["kind"] = report.Kind,
                    ["message"] = report.Message,
                    ["stack"] = report.Stack,
                    ["version"] = report.Version,
                    ["browser"] = report.Browser,
                },
            }, ct: ct);
        }
        return Accepted();
    }

    [HttpGet("api/admin/client-errors")]
    [Authorize(Policy = "AdminOnly")]
    [ProducesResponseType(typeof(IReadOnlyList<ClientErrorEntry>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] int take = 50, CancellationToken ct = default)
        => Ok(await _store.ListAsync(take, ct));
}

public sealed record ClientErrorRequest(string? Kind, string? Message, string? Stack, string? Version);
