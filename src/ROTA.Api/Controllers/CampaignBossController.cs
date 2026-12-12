using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;
using ROTA.Shared.DTOs;

namespace ROTA.Api.Controllers;

// Campaign boss battles (0.5.7.0): the fight a zone boss clear starts when its sigil would drop.
[ApiController]
[Route("api/campaign/boss-battles")]
[Authorize]
public sealed class CampaignBossController : ControllerBase
{
    private readonly ICampaignBossService _battles;

    public CampaignBossController(ICampaignBossService battles)
    {
        _battles = battles;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<CampaignBossBattleDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWaiting()
        => Ok(await _battles.GetWaitingAsync(GetPlayerId()));

    [HttpPost("{battleId:guid}/hit")]
    [ProducesResponseType(typeof(CampaignBossHitResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Hit([FromRoute] Guid battleId, [FromBody] CampaignBossHitRequest? request = null)
    {
        var result = await _battles.HitAsync(GetPlayerId(), battleId, request?.HitSize ?? 1);

        if (result.Success)
            return Ok(result);

        if (result.FailureCode == CampaignBossHitFailureCode.TooFast)
        {
            Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(result.RetryAfterMs / 1000.0)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = result.FailureReason, retryAfterMs = result.RetryAfterMs });
        }

        return result.FailureCode switch
        {
            CampaignBossHitFailureCode.NotFound       => NotFound(new { message = result.FailureReason }),
            CampaignBossHitFailureCode.InvalidHitSize => BadRequest(new { message = result.FailureReason }),
            _                                         => UnprocessableEntity(new { message = result.FailureReason }),
        };
    }

    // SECURITY: PlayerId always from verified JWT sub claim — never from route or body.
    private Guid GetPlayerId()
        => Guid.Parse(User.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);
}
