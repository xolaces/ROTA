using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Api.Controllers;

[ApiController]
[Route("api/quests")]
[Authorize]
public sealed class QuestController : ControllerBase
{
    private readonly IQuestService _quests;

    public QuestController(IQuestService quests)
    {
        _quests = quests;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<QuestAvailabilityResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAvailable([FromQuery] string? difficulty = null)
    {
        // Per-difficulty depletion track (triage node-depletion-per-difficulty): the client may request
        // the view for a specific tier. No param → Normal (back-compat with the shipped client).
        var diff = QuestDifficulty.Normal;
        if (!string.IsNullOrWhiteSpace(difficulty)
            && (!Enum.TryParse(difficulty, ignoreCase: true, out diff) || !Enum.IsDefined(diff)))
            return BadRequest(new { message = $"Invalid difficulty '{difficulty}'. Valid values: Normal, Hard, Legendary, Nightmare." });

        var result = await _quests.GetAvailableQuestsAsync(GetPlayerId(), diff);
        return Ok(result);
    }

    [HttpPost("{questId}/attempt")]
    [ProducesResponseType(typeof(QuestResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(QuestResultResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(QuestResultResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Attempt(
        [FromRoute] string questId,
        [FromBody] QuestAttemptRequest? request = null)
    {
        var difficultyStr = request?.Difficulty ?? "Normal";

        // SECURITY (exploit audit 2026-06-14, finding L): Enum.TryParse accepts numeric strings ("99")
        // as undefined enum values; the !Enum.IsDefined guard turns that into a clean 400 instead of a
        // KeyNotFoundException 500 in QuestService.DifficultyGates[difficulty] (mirrors GauntletController).
        if (!Enum.TryParse<QuestDifficulty>(difficultyStr, ignoreCase: true, out var difficulty)
            || !Enum.IsDefined(difficulty))
            return BadRequest(new { message = $"Invalid difficulty '{difficultyStr}'. Valid values: Normal, Hard, Legendary, Nightmare." });

        var result = await _quests.AttemptQuestAsync(GetPlayerId(), questId, difficulty);

        if (result.Success) return Ok(result);

        if (result.FailureCode == QuestFailureCode.TooFast)
        {
            Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(result.RetryAfterMs / 1000.0)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, result);
        }

        return result.FailureCode switch
        {
            QuestFailureCode.QuestNotFound      => NotFound(new { message = result.FailureReason }),
            QuestFailureCode.PlayerNotFound     => NotFound(new { message = result.FailureReason }),
            QuestFailureCode.DifficultyLocked   => StatusCode(StatusCodes.Status403Forbidden, result),
            QuestFailureCode.NodeCleared        => Conflict(result),
            QuestFailureCode.ZoneBossLocked     => Conflict(result),
            QuestFailureCode.BossBattleWaiting  => Conflict(result),
            _                                   => UnprocessableEntity(result),
        };
    }

    // SECURITY: PlayerId always from verified JWT sub claim — never from route or body.
    private Guid GetPlayerId()
        => Guid.Parse(User.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);
}
