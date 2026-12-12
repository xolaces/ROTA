using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ROTA.Application.Interfaces;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Api.Controllers;

[ApiController]
[Route("api/raids")]
[Authorize]
public sealed class RaidController : ControllerBase
{
    private readonly IRaidService _raids;
    private readonly IRaidCatalogueService _catalogue;

    public RaidController(IRaidService raids, IRaidCatalogueService catalogue)
    {
        _raids = raids;
        _catalogue = catalogue;
    }

    // ── Catalogue: raid CONTENT for the summon screen ────────────────────────
    // Deliberately under /catalogue rather than hanging off {raidDefinitionId} directly. This
    // controller already has POST {activeRaidId}/loot, which takes a GUID and claims rewards; a
    // sibling GET {raidDefinitionId}/loot that takes a content id and only reads would be the same
    // URL shape meaning two unrelated things, separated by nothing but the verb.

    /// <summary>Every raid definition, as the summon list needs it. Content only — no player state.</summary>
    [HttpGet("catalogue")]
    [ProducesResponseType(typeof(IReadOnlyList<RaidPreviewResponse>), StatusCodes.Status200OK)]
    public IActionResult GetCatalogue() => Ok(_catalogue.GetCatalogue());

    /// <summary>One raid's headline numbers: health, timer, and which difficulties exist.</summary>
    [HttpGet("catalogue/{raidDefinitionId}")]
    [ProducesResponseType(typeof(RaidPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetPreview([FromRoute] string raidDefinitionId)
    {
        var preview = _catalogue.GetPreview(raidDefinitionId);
        if (preview is null) return NotFound(new { message = $"Raid '{raidDefinitionId}' not found." });
        return Ok(preview);
    }

    /// <summary>
    /// What one difficulty pays out, by contribution bracket. Fetched when a row expands rather than
    /// with the catalogue, because it is the expensive half and only ever wanted for one row.
    /// </summary>
    [HttpGet("catalogue/{raidDefinitionId}/loot")]
    [ProducesResponseType(typeof(RaidLootPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetLootPreview(
        [FromRoute] string raidDefinitionId, [FromQuery] string difficulty = "Normal")
    {
        var loot = _catalogue.GetLootPreview(raidDefinitionId, difficulty);
        // 404 covers both an unknown raid and a difficulty its table does not define. "No Nightmare
        // tier" and "drops nothing" are different answers, and an empty 200 would conflate them.
        if (loot is null)
            return NotFound(new { message = $"No loot for '{raidDefinitionId}' at '{difficulty}'." });
        return Ok(loot);
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ActiveRaidResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetActive()
    {
        var result = await _raids.GetActiveRaidsAsync(GetPlayerId());
        return Ok(result);
    }

    [HttpGet("{activeRaidId}/participants")]
    [ProducesResponseType(typeof(IReadOnlyList<RaidParticipantRankDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetParticipants(
        [FromRoute] Guid activeRaidId,
        [FromQuery] int top = 25)
    {
        var result = await _raids.GetParticipantsAsync(activeRaidId, top);
        return Ok(result);
    }

    // Join-by-UID: open a raid from a pasted id. The GUID is the invite token, so any visibility
    // resolves — except others' Personal raids (404 to avoid leaking their existence).
    [HttpGet("{activeRaidId}")]
    [ProducesResponseType(typeof(ActiveRaidResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById([FromRoute] Guid activeRaidId)
    {
        var result = await _raids.GetRaidByIdAsync(activeRaidId, GetPlayerId());
        return result is null ? NotFound() : Ok(result);
    }

    // Summoner-only: publish this raid to a visibility tier (Ticket 50). The body is OPTIONAL — omitting
    // it (or sending no body) defaults to "Public" so the currently-shipped client (no-body share) keeps
    // working. Valid Visibility values: Public | GuildOnly | FriendsOnly.
    [HttpPost("{activeRaidId}/share")]
    [ProducesResponseType(typeof(ActiveRaidResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Share(
        [FromRoute] Guid activeRaidId,
        [FromBody] ShareRaidRequest? request = null)
    {
        var visStr = request?.Visibility ?? "Public";
        if (!Enum.TryParse<RaidVisibility>(visStr, ignoreCase: true, out var visibility))
            return BadRequest(new { message = $"Invalid visibility '{visStr}'. Valid values: Public, GuildOnly, FriendsOnly." });

        var result = await _raids.ShareRaidAsync(GetPlayerId(), activeRaidId, visibility);

        if (result.Success)
            return Ok(result.Raid);

        return result.FailureCode switch
        {
            ShareRaidFailureCode.NotFound            => NotFound(new { message = result.FailureReason }),
            ShareRaidFailureCode.NotSummoner         => StatusCode(StatusCodes.Status403Forbidden, new { message = result.FailureReason }),
            ShareRaidFailureCode.CannotSharePersonal => Conflict(new { code = result.FailureCode.ToString(), message = result.FailureReason }),
            ShareRaidFailureCode.NotInGuild          => Conflict(new { code = result.FailureCode.ToString(), message = result.FailureReason }),
            _                                        => UnprocessableEntity(new { message = result.FailureReason }),
        };
    }

    // per-participant loot CLAIM of a defeated raid. Grants this player's deferred rewards
    // (gems/stat-points/items; gold and XP landed on the hit) and returns them. The claim removes the
    // participation, so a re-press is a 404 — the raid is gone from this player's view.
    // Returns the full LootRaidResult (Raid + Rewards). 404 not-found / not-a-participant, 409 not-yet-defeated.
    [HttpPost("{activeRaidId}/loot")]
    [ProducesResponseType(typeof(LootRaidResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Loot([FromRoute] Guid activeRaidId)
    {
        var result = await _raids.LootRaidAsync(GetPlayerId(), activeRaidId);

        if (result.Success)
            return Ok(result);

        return result.FailureCode switch
        {
            LootRaidFailureCode.NotFound    => NotFound(new { message = result.FailureReason }),
            LootRaidFailureCode.NotSummoner => StatusCode(StatusCodes.Status403Forbidden, new { message = result.FailureReason }),
            LootRaidFailureCode.NotLootable => Conflict(new { message = result.FailureReason }),
            _                               => UnprocessableEntity(new { message = result.FailureReason }),
        };
    }

    // Direct summon is an admin/dev tool — players summon only via sigils (POST /api/items/{id}/use).
    // Config key: Admin:PlayerIds (see Program.cs and appsettings notes).
    [HttpPost("{raidDefinitionId}/summon")]
    [Authorize(Policy = "AdminOnly")]
    [ProducesResponseType(typeof(SummonRaidResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Summon(
        [FromRoute] string raidDefinitionId,
        [FromBody] SummonRaidRequest? request = null)
    {
        var diffStr = request?.Difficulty ?? "Normal";
        if (!Enum.TryParse<RaidDifficulty>(diffStr, ignoreCase: true, out var difficulty))
            return BadRequest(new { message = $"Invalid difficulty '{diffStr}'. Valid values: Normal, Hard, Legendary, Nightmare." });

        // Admin direct-summon always creates a Large (world) raid.  Players summon Personal raids via sigils.
        var result = await _raids.SummonRaidAsync(GetPlayerId(), raidDefinitionId, difficulty, RaidSize.Large);

        if (result.Success)
            return StatusCode(StatusCodes.Status201Created, result.Response);

        return result.FailureCode switch
        {
            SummonRaidFailureCode.DefinitionNotFound => NotFound(new { message = result.FailureReason }),
            SummonRaidFailureCode.PlayerNotFound     => NotFound(new { message = result.FailureReason }),
            SummonRaidFailureCode.DeveloperOnly      => StatusCode(StatusCodes.Status403Forbidden, new { message = result.FailureReason }),
            _                                        => UnprocessableEntity(new { message = result.FailureReason }),
        };
    }

    [HttpPost("{activeRaidId}/hit")]
    [ProducesResponseType(typeof(RaidHitResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Hit([FromRoute] Guid activeRaidId, [FromBody] RaidHitRequest request)
    {
        ResourceType? resource = null;
        if (!string.IsNullOrWhiteSpace(request.Resource))
        {
            if (!Enum.TryParse<ResourceType>(request.Resource, ignoreCase: true, out var parsed)
                || parsed is not (ResourceType.Stamina or ResourceType.Energy or ResourceType.GuildStamina))
                return BadRequest(new { message = "Resource must be Stamina, Energy or GuildStamina." });
            resource = parsed;
        }

        var result = await _raids.HitRaidAsync(GetPlayerId(), activeRaidId, request.HitSize, request.IdempotencyKey, resource);

        if (result.Success)
            return Ok(result.Response);

        if (result.FailureCode == RaidHitFailureCode.TooFast)
        {
            Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(result.RetryAfterMs / 1000.0)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = result.FailureReason, retryAfterMs = result.RetryAfterMs });
        }

        return result.FailureCode switch
        {
            RaidHitFailureCode.RaidNotFound        => NotFound(new { message = result.FailureReason }),
            RaidHitFailureCode.RaidExpired         => StatusCode(StatusCodes.Status410Gone, new { message = result.FailureReason }),
            RaidHitFailureCode.RaidAlreadyDefeated => Conflict(new { message = result.FailureReason }),
            RaidHitFailureCode.RaidFull            => Conflict(new { message = result.FailureReason }),
            RaidHitFailureCode.InProgress          => Conflict(new { message = result.FailureReason }),
            RaidHitFailureCode.InvalidHitSize      => BadRequest(new { message = result.FailureReason }),
            RaidHitFailureCode.InvalidResource     => BadRequest(new { message = result.FailureReason }),
            RaidHitFailureCode.AccessDenied        => StatusCode(StatusCodes.Status403Forbidden, new { message = result.FailureReason }),
            // InsufficientStamina + InsufficientStrikes (System 16 Slice 4) both map to 422.
            RaidHitFailureCode.InsufficientStrikes => UnprocessableEntity(new { message = result.FailureReason }),
            _                                      => UnprocessableEntity(new { message = result.FailureReason }),
        };
    }

    // SECURITY: PlayerId always from verified JWT sub claim — never from route or body.
    private Guid GetPlayerId()
        => Guid.Parse(User.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);
}
