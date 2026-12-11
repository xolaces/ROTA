using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Validators;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

/// <summary>
/// Guild identity, membership, join flow, roles, and lifecycle (System 21 Slice 1). BETA.
/// Server-authoritative; every state change writes audit_log. Player.GuildId/GuildRank are kept in
/// sync with the GuildMembership row (the membership row is the source of truth; the Player columns
/// are denormalized mirrors for O(1) reads). No guild chat (S2) or guild raids (S3).
///
/// Permission model: ranks compare by integer value (Leader=3 &gt; Officer=2 &gt; Member=1).
/// - Kick/Promote/Demote require actor.Rank &gt; target.Rank (you can only act on someone strictly
///   below you), AND promote/demote additionally require the RESULTING rank &lt; actor.Rank. In the
///   3-tier ladder this means only the Leader changes ranks (an Officer has nothing below Member to
///   raise into Officer without it being ≥ the Officer's own rank) — so officers can't create officers.
/// - Leader-only: disband, rename/tag/description, transfer leadership.
/// - Officer+: invite, accept/reject applications, set MOTD.
/// </summary>
public sealed class GuildService : IGuildService
{
    private readonly IGuildRepository _guilds;
    private readonly IGuildMembershipRepository _memberships;
    private readonly IGuildJoinRequestRepository _requests;
    private readonly IPlayerRepository _players;
    private readonly IAuditLogRepository _audit;
    private readonly IPlayerMutationLock _mutationLock;
    private readonly GuildConfig _config;
    private readonly string _devTagNormalized;

    public GuildService(
        IGuildRepository guilds,
        IGuildMembershipRepository memberships,
        IGuildJoinRequestRepository requests,
        IPlayerRepository players,
        IAuditLogRepository audit,
        IPlayerMutationLock mutationLock,
        IOptions<GuildConfig> config)
    {
        _guilds = guilds;
        _memberships = memberships;
        _requests = requests;
        _players = players;
        _audit = audit;
        _mutationLock = mutationLock;
        _config = config.Value;
        _devTagNormalized = Guild.Normalize(_config.DevGuildTag);
    }

    /// <summary>True if the guild is the hidden Dev guild ("The Dev Coffee Shop", T43), matched by tag.</summary>
    private bool IsDevGuild(Guild g)
        => !string.IsNullOrWhiteSpace(_devTagNormalized) && g.TagNormalized == _devTagNormalized;

    // ════════════════════════════════════════════════════════════ Lifecycle

    // Runs inside the player's advisory-lock transaction so the gold charge, the guild row, the
    // membership row and the player's denormalised GuildId/GuildRank all commit together.
    //
    // They used to be THREE separate SaveChanges calls with no lock. A crash — or a
    // DbUpdateConcurrencyException from the final players write, which had no retry — left the player
    // charged, the guild created, and GuildId never set. Because the "already in a guild" gate reads
    // player.GuildId, that half-state did not even stop them creating another one.
    public Task<CreateGuildResult> CreateGuildAsync(
        Guid playerId, string name, string tag, string description, GuildJoinPolicy joinPolicy,
        CancellationToken ct = default)
        => _mutationLock.RunAsync(
            playerId, () => CreateGuildCoreAsync(playerId, name, tag, description, joinPolicy, ct), ct);

    private async Task<CreateGuildResult> CreateGuildCoreAsync(
        Guid playerId, string name, string tag, string description, GuildJoinPolicy joinPolicy,
        CancellationToken ct)
    {
        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null)
            return CreateGuildResult.Fail(GuildFailureCode.NotFound, "Player not found.");

        // developer accounts are confined to the hidden Dev guild — they can't found guilds.
        if (player.HasRole(PlayerRoles.Developer))
            return CreateGuildResult.Fail(GuildFailureCode.DevGuildRestricted,
                "Developer accounts cannot create guilds.");

        // One guild per player.
        if (player.GuildId is not null || await _memberships.FindByPlayerAsync(playerId, ct) is not null)
            return CreateGuildResult.Fail(GuildFailureCode.AlreadyInGuild, "You are already in a guild.");

        if (player.Level < _config.MinCreationLevel)
            return CreateGuildResult.Fail(GuildFailureCode.InsufficientLevel,
                $"You must be at least level {_config.MinCreationLevel} to create a guild.");

        if (player.Gold < _config.CreationGoldCost)
            return CreateGuildResult.Fail(GuildFailureCode.InsufficientGold,
                $"Creating a guild costs {_config.CreationGoldCost} gold.");

        // Name/tag validation (length + reserved + uniqueness). Validator covers length/charset/reserved
        // at the edge; re-check uniqueness + reserved here as the authoritative server gate.
        var nameCheck = ValidateName(name);
        if (nameCheck is not null) return CreateGuildResult.Fail(nameCheck.Value.code, nameCheck.Value.reason);
        var tagCheck = ValidateTag(tag);
        if (tagCheck is not null) return CreateGuildResult.Fail(tagCheck.Value.code, tagCheck.Value.reason);

        if (await _guilds.NameExistsAsync(name, null, ct))
            return CreateGuildResult.Fail(GuildFailureCode.NameTaken, "That guild name is already taken.");
        if (await _guilds.TagExistsAsync(tag, null, ct))
            return CreateGuildResult.Fail(GuildFailureCode.TagTaken, "That guild tag is already taken.");

        // TrySpendGoldAsync, not an entity write. IPlayerRepository is explicit that this is for every
        // gold SPEND: it is a single conditional statement (gold >= @amount) so a concurrent reward
        // cannot drive the balance negative, and it avoids writing the players row — which carries an
        // xmin token that a concurrent reward grant would otherwise collide with, throwing after the
        // guild already existed.
        // Guarded on > 0: creation can be configured free, and TrySpendGoldAsync rejects a
        // non-positive amount rather than silently no-opping.
        if (_config.CreationGoldCost > 0
            && await _players.TrySpendGoldAsync(playerId, _config.CreationGoldCost, ct) is null)
        {
            return CreateGuildResult.Fail(GuildFailureCode.InsufficientGold,
                $"Creating a guild costs {_config.CreationGoldCost} gold.");
        }

        var guild = Guild.Create(playerId, name.Trim(), tag.Trim(), TextHygiene.StripInvisible(description), joinPolicy, _config.MemberCap);
        await _guilds.CreateAsync(guild, ct);

        await _memberships.CreateAsync(GuildMembership.Create(guild.Id, playerId, GuildRank.Leader), ct);

        player.JoinGuild(guild.Id, GuildRank.Leader);
        await _players.UpdateAsync(player, ct);

        await Audit(playerId, "GuildCreated",
            $"guild={guild.Id} name={guild.Name} tag={guild.Tag} cost={_config.CreationGoldCost}", ct);

        return CreateGuildResult.Ok(guild.Id);
    }

    public async Task<GuildActionResult> DisbandGuildAsync(Guid playerId, Guid guildId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");
        if (guild.LeaderId != playerId)
            return Denied("Only the guild leader can disband the guild.");

        // Release every member, then soft-delete the guild.
        var members = await _memberships.GetForGuildAsync(guildId, ct);
        foreach (var m in members)
        {
            m.SoftDelete();
            await _memberships.UpdateAsync(m, ct);

            var p = await _players.FindByIdAsync(m.PlayerId, ct);
            if (p is not null)
            {
                p.LeaveGuild();
                await _players.UpdateAsync(p, ct);
            }
        }

        guild.Disband();
        await _guilds.UpdateAsync(guild, ct);

        await Audit(playerId, "GuildDisbanded", $"guild={guildId} releasedMembers={members.Count}", ct);
        return GuildActionResult.Ok();
    }

    public async Task<GuildActionResult> UpdateGuildAsync(
        Guid actorId, Guid guildId, string? name, string? tag, string? description, string? motd,
        GuildJoinPolicy? joinPolicy, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var actor = await _memberships.FindByGuildAndPlayerAsync(guildId, actorId, ct);
        if (actor is null) return Conflict(GuildFailureCode.NotInGuild, "You are not a member of this guild.");

        bool changingLeaderFields = name is not null || tag is not null || description is not null || joinPolicy is not null;
        bool isLeader = actor.Rank == GuildRank.Leader;
        bool isOfficerPlus = actor.Rank >= GuildRank.Officer;

        // Leader-only: name / tag / description / join policy. Officer+: MOTD.
        if (changingLeaderFields && !isLeader)
            return Denied("Only the guild leader can change the name, tag, description, or join policy.");
        if (motd is not null && !isOfficerPlus)
            return Denied("Only officers and the leader can set the MOTD.");

        if (name is not null)
        {
            var check = ValidateName(name);
            if (check is not null) return GuildActionResult.Fail(check.Value.code, check.Value.reason);
            if (await _guilds.NameExistsAsync(name, guildId, ct))
                return Conflict(GuildFailureCode.NameTaken, "That guild name is already taken.");
            guild.Rename(name.Trim());
        }

        if (tag is not null)
        {
            var check = ValidateTag(tag);
            if (check is not null) return GuildActionResult.Fail(check.Value.code, check.Value.reason);
            if (await _guilds.TagExistsAsync(tag, guildId, ct))
                return Conflict(GuildFailureCode.TagTaken, "That guild tag is already taken.");
            guild.SetTag(tag.Trim());
        }

        if (description is not null) guild.SetDescription(TextHygiene.StripInvisible(description));
        if (motd is not null) guild.SetMotd(TextHygiene.StripInvisible(motd));
        if (joinPolicy is not null) guild.SetJoinPolicy(joinPolicy.Value);

        await _guilds.UpdateAsync(guild, ct);
        await Audit(actorId, "GuildUpdated",
            $"guild={guildId} name={(name is not null)} tag={(tag is not null)} desc={(description is not null)} motd={(motd is not null)} policy={(joinPolicy?.ToString() ?? "-")}", ct);
        return GuildActionResult.Ok();
    }

    // ════════════════════════════════════════════════════════════ Join flow

    public async Task<ApplyGuildResult> ApplyAsync(Guid playerId, Guid guildId, CancellationToken ct = default)
    {
        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null) return ApplyGuildResult.Fail(GuildFailureCode.NotFound, "Player not found.");
        if (player.GuildId is not null || await _memberships.FindByPlayerAsync(playerId, ct) is not null)
            return ApplyGuildResult.Fail(GuildFailureCode.AlreadyInGuild, "You are already in a guild.");

        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return ApplyGuildResult.Fail(GuildFailureCode.NotFound, "Guild not found.");

        // keep devs and non-devs on the right side of the Dev guild boundary.
        bool isDev = player.HasRole(PlayerRoles.Developer);
        bool targetIsDevGuild = IsDevGuild(guild);
        if (isDev && !targetIsDevGuild)
            return ApplyGuildResult.Fail(GuildFailureCode.DevGuildRestricted,
                "Developer accounts can only belong to the developer guild.");
        if (targetIsDevGuild && !isDev)
            return ApplyGuildResult.Fail(GuildFailureCode.DevGuildRestricted,
                "That guild is for developers only.");

        switch (guild.JoinPolicy)
        {
            case GuildJoinPolicy.Open:
            {
                if (await _memberships.CountActiveAsync(guildId, ct) >= guild.MemberCap)
                    return ApplyGuildResult.Fail(GuildFailureCode.MemberCapReached, "That guild is full.");
                await JoinAsMemberAsync(guild, player, ct);
                await Audit(playerId, "GuildJoined", $"guild={guildId} policy=Open", ct);
                return ApplyGuildResult.JoinedNow();
            }

            case GuildJoinPolicy.Application:
            {
                // Idempotent: a duplicate pending application returns the existing one.
                var existing = await _requests.FindPendingAsync(guildId, playerId, GuildJoinRequestKind.Application, ct);
                if (existing is not null) return ApplyGuildResult.Pending(existing.Id);

                var req = await _requests.CreateAsync(
                    GuildJoinRequest.Create(guildId, playerId, GuildJoinRequestKind.Application), ct);
                await Audit(playerId, "GuildApplicationCreated", $"guild={guildId} request={req.Id}", ct);
                return ApplyGuildResult.Pending(req.Id);
            }

            case GuildJoinPolicy.InviteOnly:
            default:
                return ApplyGuildResult.Fail(GuildFailureCode.PolicyForbidsApply,
                    "This guild is invite-only; you cannot apply.");
        }
    }

    public async Task<GuildActionResult> AcceptApplicationAsync(Guid actorId, Guid guildId, Guid requestId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var perm = await RequireOfficerPlusAsync(actorId, guildId, ct);
        if (perm is not null) return perm;

        var req = await _requests.FindByIdAsync(requestId, ct);
        if (req is null || req.GuildId != guildId || req.Kind != GuildJoinRequestKind.Application)
            return NotFound("Application not found.");
        if (req.Status != GuildJoinRequestStatus.Pending)
            return Conflict(GuildFailureCode.Conflict, "That application is no longer pending.");

        var target = await _players.FindByIdAsync(req.PlayerId, ct);
        if (target is null) return NotFound("Applicant not found.");

        // never let a non-dev join the Dev guild (nor a dev join a normal one) via accepted application.
        bool targetIsDev = target.HasRole(PlayerRoles.Developer);
        bool guildIsDev = IsDevGuild(guild);
        if (guildIsDev && !targetIsDev)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "Only developers can join the developer guild.");
        if (!guildIsDev && targetIsDev)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "Developer accounts can only belong to the developer guild.");

        if (target.GuildId is not null || await _memberships.FindByPlayerAsync(req.PlayerId, ct) is not null)
        {
            // Applicant joined elsewhere in the meantime — mark the stale request rejected.
            await _requests.TryMoveAsync(req.Id, GuildJoinRequestStatus.Pending, GuildJoinRequestStatus.Rejected, ct);
            return Conflict(GuildFailureCode.AlreadyInGuild, "The applicant has already joined a guild.");
        }
        if (await _memberships.CountActiveAsync(guildId, ct) >= guild.MemberCap)
            return Conflict(GuildFailureCode.MemberCapReached, "The guild is full.");

        var joined = await ResolveAndJoinAsync(req, guild, target, ct);
        if (joined is not null) return joined;

        await Audit(actorId, "GuildApplicationAccepted", $"guild={guildId} request={requestId} player={target.Id}", ct);
        return GuildActionResult.Ok();
    }

    // Claim the request, then join. The status check earlier in each accept path reads "Pending"
    // for every caller that arrives at the same moment; this conditional move lets exactly one of
    // them through, so two officers accepting together can no longer both run the join. If the join
    // itself throws, the request goes back to Pending so it can be tried again.
    // Returns null on success, or the refusal to hand back.
    private async Task<GuildActionResult?> ResolveAndJoinAsync(
        GuildJoinRequest req, Guild guild, Player player, CancellationToken ct)
    {
        if (!await _requests.TryMoveAsync(req.Id, GuildJoinRequestStatus.Pending, GuildJoinRequestStatus.Accepted, ct))
            return Conflict(GuildFailureCode.Conflict, "That request is no longer pending.");
        try
        {
            await JoinAsMemberAsync(guild, player, ct);
            return null;
        }
        catch
        {
            await _requests.TryMoveAsync(req.Id, GuildJoinRequestStatus.Accepted, GuildJoinRequestStatus.Pending, CancellationToken.None);
            throw;
        }
    }

    public async Task<GuildActionResult> RejectApplicationAsync(Guid actorId, Guid guildId, Guid requestId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var perm = await RequireOfficerPlusAsync(actorId, guildId, ct);
        if (perm is not null) return perm;

        var req = await _requests.FindByIdAsync(requestId, ct);
        if (req is null || req.GuildId != guildId || req.Kind != GuildJoinRequestKind.Application)
            return NotFound("Application not found.");
        if (req.Status != GuildJoinRequestStatus.Pending)
            return Conflict(GuildFailureCode.Conflict, "That application is no longer pending.");

        if (!await _requests.TryMoveAsync(req.Id, GuildJoinRequestStatus.Pending, GuildJoinRequestStatus.Rejected, ct))
            return Conflict(GuildFailureCode.Conflict, "That application is no longer pending.");
        await Audit(actorId, "GuildApplicationRejected", $"guild={guildId} request={requestId} player={req.PlayerId}", ct);
        return GuildActionResult.Ok();
    }

    public async Task<GuildActionResult> InviteAsync(Guid actorId, Guid guildId, string targetUsernameOrId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var perm = await RequireOfficerPlusAsync(actorId, guildId, ct);
        if (perm is not null) return perm;

        var target = await ResolveAsync(targetUsernameOrId, ct);
        if (target is null) return NotFound($"Player '{targetUsernameOrId}' not found.");

        // only developers may be pulled into the Dev guild; devs may not be pulled elsewhere.
        bool targetIsDev = target.HasRole(PlayerRoles.Developer);
        bool guildIsDev = IsDevGuild(guild);
        if (guildIsDev && !targetIsDev)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "Only developers can be invited to the developer guild.");
        if (!guildIsDev && targetIsDev)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "Developer accounts can only belong to the developer guild.");

        if (target.GuildId is not null || await _memberships.FindByPlayerAsync(target.Id, ct) is not null)
            return Conflict(GuildFailureCode.AlreadyInGuild, "That player is already in a guild.");

        // Idempotent: a duplicate pending invite returns OK without a second row.
        var existing = await _requests.FindPendingAsync(guildId, target.Id, GuildJoinRequestKind.Invite, ct);
        if (existing is not null) return GuildActionResult.Ok();

        await _requests.CreateAsync(GuildJoinRequest.Create(guildId, target.Id, GuildJoinRequestKind.Invite), ct);
        await Audit(actorId, "GuildInviteSent", $"guild={guildId} target={target.Id}", ct);
        return GuildActionResult.Ok();
    }

    public async Task<GuildActionResult> AcceptInviteAsync(Guid playerId, Guid requestId, CancellationToken ct = default)
    {
        var req = await _requests.FindByIdAsync(requestId, ct);
        if (req is null || req.Kind != GuildJoinRequestKind.Invite)
            return NotFound("Invite not found.");
        if (req.PlayerId != playerId)
            return Denied("This invite is addressed to another player.");
        if (req.Status != GuildJoinRequestStatus.Pending)
            return Conflict(GuildFailureCode.Conflict, "That invite is no longer pending.");

        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null) return NotFound("Player not found.");
        if (player.GuildId is not null || await _memberships.FindByPlayerAsync(playerId, ct) is not null)
            return Conflict(GuildFailureCode.AlreadyInGuild, "You are already in a guild.");

        var guild = await _guilds.FindByIdAsync(req.GuildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        // enforce the Dev guild boundary on the invite's target guild too.
        bool isDev = player.HasRole(PlayerRoles.Developer);
        bool targetIsDevGuild = IsDevGuild(guild);
        if (isDev && !targetIsDevGuild)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "Developer accounts can only belong to the developer guild.");
        if (targetIsDevGuild && !isDev)
            return Conflict(GuildFailureCode.DevGuildRestricted,
                "That guild is for developers only.");

        if (await _memberships.CountActiveAsync(guild.Id, ct) >= guild.MemberCap)
            return Conflict(GuildFailureCode.MemberCapReached, "The guild is full.");

        var joined = await ResolveAndJoinAsync(req, guild, player, ct);
        if (joined is not null) return joined;

        await Audit(playerId, "GuildInviteAccepted", $"guild={guild.Id} request={requestId}", ct);
        return GuildActionResult.Ok();
    }

    // ════════════════════════════════════════════════════════════ Membership

    public Task<GuildActionResult> LeaveAsync(Guid playerId, Guid guildId, CancellationToken ct = default)
        => _mutationLock.RunAsync(playerId, () => LeaveCoreAsync(playerId, guildId, ct), ct);

    private async Task<GuildActionResult> LeaveCoreAsync(Guid playerId, Guid guildId, CancellationToken ct)
    {
        var membership = await _memberships.FindByGuildAndPlayerAsync(guildId, playerId, ct);
        if (membership is null) return Conflict(GuildFailureCode.NotInGuild, "You are not a member of this guild.");
        if (membership.Rank == GuildRank.Leader)
            return Conflict(GuildFailureCode.LeaderCannotLeave,
                "The leader cannot leave — transfer leadership or disband the guild first.");

        await RemoveMemberAsync(guildId, playerId, membership, ct);
        await Audit(playerId, "GuildLeft", $"guild={guildId}", ct);
        return GuildActionResult.Ok();
    }

    public Task<GuildActionResult> KickAsync(Guid actorId, Guid guildId, Guid targetPlayerId, CancellationToken ct = default)
        => _mutationLock.RunAsync(targetPlayerId, () => KickCoreAsync(actorId, guildId, targetPlayerId, ct), ct);

    private async Task<GuildActionResult> KickCoreAsync(Guid actorId, Guid guildId, Guid targetPlayerId, CancellationToken ct)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var actor = await _memberships.FindByGuildAndPlayerAsync(guildId, actorId, ct);
        if (actor is null) return Conflict(GuildFailureCode.NotInGuild, "You are not a member of this guild.");

        var target = await _memberships.FindByGuildAndPlayerAsync(guildId, targetPlayerId, ct);
        if (target is null) return NotFound("That player is not a member of this guild.");

        if (actorId == targetPlayerId)
            return Denied("Use leave, not kick, to remove yourself.");
        // actor.Rank must be strictly greater than target.Rank (officer kicks members; leader kicks
        // officers + members; nobody kicks an equal/higher rank; the leader can't be kicked).
        if ((int)actor.Rank <= (int)target.Rank)
            return Denied("You can only kick members ranked below you.");

        await RemoveMemberAsync(guildId, targetPlayerId, target, ct);
        await Audit(actorId, "GuildMemberKicked", $"guild={guildId} target={targetPlayerId} targetRank={target.Rank}", ct);
        return GuildActionResult.Ok();
    }

    public Task<GuildActionResult> PromoteAsync(Guid actorId, Guid guildId, Guid targetPlayerId, CancellationToken ct = default)
        => ChangeRankAsync(actorId, guildId, targetPlayerId, promote: true, ct);

    public Task<GuildActionResult> DemoteAsync(Guid actorId, Guid guildId, Guid targetPlayerId, CancellationToken ct = default)
        => ChangeRankAsync(actorId, guildId, targetPlayerId, promote: false, ct);

    private async Task<GuildActionResult> ChangeRankAsync(
        Guid actorId, Guid guildId, Guid targetPlayerId, bool promote, CancellationToken ct)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var actor = await _memberships.FindByGuildAndPlayerAsync(guildId, actorId, ct);
        if (actor is null) return Conflict(GuildFailureCode.NotInGuild, "You are not a member of this guild.");

        var target = await _memberships.FindByGuildAndPlayerAsync(guildId, targetPlayerId, ct);
        if (target is null) return NotFound("That player is not a member of this guild.");

        if (actorId == targetPlayerId)
            return Denied("You cannot change your own rank.");

        // Compute the resulting rank (clamped to the Member..Officer band — Leader is only via transfer).
        var newRank = promote
            ? (GuildRank)Math.Min((int)target.Rank + 1, (int)GuildRank.Officer)
            : (GuildRank)Math.Max((int)target.Rank - 1, (int)GuildRank.Member);

        if (newRank == target.Rank)
            return Conflict(GuildFailureCode.Conflict, promote
                ? "That member is already at the highest rank you can promote to."
                : "That member is already at the lowest rank.");

        // Permission: actor must outrank the target AND outrank the RESULTING rank. In 3-tier this
        // means only the Leader can promote Member→Officer / demote Officer→Member; an Officer fails
        // the resulting-rank check (Officer is not < Officer), so officers can't create officers.
        if ((int)actor.Rank <= (int)target.Rank || (int)newRank >= (int)actor.Rank)
            return Denied("You do not have permission to change this member's rank.");

        target.SetRank(newRank);
        await _memberships.UpdateAsync(target, ct);

        var targetPlayer = await _players.FindByIdAsync(targetPlayerId, ct);
        if (targetPlayer is not null)
        {
            targetPlayer.SetGuildRank(newRank);
            await _players.UpdateAsync(targetPlayer, ct);
        }

        await Audit(actorId, promote ? "GuildMemberPromoted" : "GuildMemberDemoted",
            $"guild={guildId} target={targetPlayerId} newRank={newRank}", ct);
        return GuildActionResult.Ok();
    }

    public async Task<GuildActionResult> TransferLeadershipAsync(Guid leaderId, Guid guildId, Guid targetPlayerId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");
        if (guild.LeaderId != leaderId)
            return Denied("Only the guild leader can transfer leadership.");
        if (leaderId == targetPlayerId)
            return Conflict(GuildFailureCode.Conflict, "You are already the leader.");

        var leaderMembership = await _memberships.FindByGuildAndPlayerAsync(guildId, leaderId, ct);
        var targetMembership = await _memberships.FindByGuildAndPlayerAsync(guildId, targetPlayerId, ct);
        if (targetMembership is null) return NotFound("That player is not a member of this guild.");
        if (leaderMembership is null) return Conflict(GuildFailureCode.NotInGuild, "Leader membership missing.");

        // Target → Leader, old leader → Officer.
        targetMembership.SetRank(GuildRank.Leader);
        await _memberships.UpdateAsync(targetMembership, ct);
        leaderMembership.SetRank(GuildRank.Officer);
        await _memberships.UpdateAsync(leaderMembership, ct);

        guild.SetLeader(targetPlayerId);
        await _guilds.UpdateAsync(guild, ct);

        await SyncRankAsync(targetPlayerId, GuildRank.Leader, ct);
        await SyncRankAsync(leaderId, GuildRank.Officer, ct);

        await Audit(leaderId, "GuildLeadershipTransferred", $"guild={guildId} from={leaderId} to={targetPlayerId}", ct);
        return GuildActionResult.Ok();
    }

    // ════════════════════════════════════════════════════════════ Succession

    public async Task<GuildActionResult> RunInactivitySuccessionAsync(Guid guildId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return NotFound("Guild not found.");

        var members = await _memberships.GetForGuildAsync(guildId, ct);
        var leader = members.FirstOrDefault(m => m.Rank == GuildRank.Leader);
        if (leader is null)
            return Conflict(GuildFailureCode.NotInGuild, "Guild has no active leader membership.");

        var cutoff = DateTimeOffset.UtcNow.AddDays(-_config.LeaderInactivityDays);
        if (leader.LastActiveAt > cutoff)
            return Conflict(GuildFailureCode.Conflict, "The leader is not inactive.");

        // Most-active officer: highest LastActiveAt, tiebreak highest ContributionTotal.
        var successor = members
            .Where(m => m.Rank == GuildRank.Officer)
            .OrderByDescending(m => m.LastActiveAt)
            .ThenByDescending(m => m.ContributionTotal)
            .FirstOrDefault();

        if (successor is null)
            return Conflict(GuildFailureCode.NotInGuild, "No officer is available to succeed the leader.");

        // Re-fetch as tracked entities to mutate (GetForGuildAsync returns AsNoTracking copies).
        var leaderTracked = await _memberships.FindByGuildAndPlayerAsync(guildId, leader.PlayerId, ct);
        var successorTracked = await _memberships.FindByGuildAndPlayerAsync(guildId, successor.PlayerId, ct);
        if (leaderTracked is null || successorTracked is null)
            return Conflict(GuildFailureCode.Conflict, "Membership state changed during succession.");

        successorTracked.SetRank(GuildRank.Leader);
        await _memberships.UpdateAsync(successorTracked, ct);
        leaderTracked.SetRank(GuildRank.Officer);
        await _memberships.UpdateAsync(leaderTracked, ct);

        guild.SetLeader(successor.PlayerId);
        await _guilds.UpdateAsync(guild, ct);

        await SyncRankAsync(successor.PlayerId, GuildRank.Leader, ct);
        await SyncRankAsync(leader.PlayerId, GuildRank.Officer, ct);

        await Audit(null, "GuildInactivitySuccession",
            $"guild={guildId} oldLeader={leader.PlayerId} newLeader={successor.PlayerId} inactiveSince={leader.LastActiveAt:O}", ct);
        return GuildActionResult.Ok();
    }

    // ════════════════════════════════════════════════════════════ Reads

    public async Task<GuildDetailResponse?> GetGuildAsync(Guid guildId, Guid callerId, CancellationToken ct = default)
    {
        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is null) return null;

        // the Dev guild is invisible to non-devs — return null so the controller 404s (hide existence).
        if (IsDevGuild(guild))
        {
            var caller = await _players.FindByIdAsync(callerId, ct);
            if (caller is null || !caller.HasRole(PlayerRoles.Developer)) return null;
        }

        var roster = await _guilds.GetRosterAsync(guildId, ct);
        var callerMembership = await _memberships.FindByGuildAndPlayerAsync(guildId, callerId, ct);
        var callerRank = callerMembership?.Rank;
        // Only members see when someone was last on; anyone else sees a coarse presence.
        bool callerIsMember = callerMembership is not null;
        var now = DateTimeOffset.UtcNow;

        // Officer+ sees the pending application/invite queue.
        IReadOnlyList<GuildJoinRequestDto> pending = Array.Empty<GuildJoinRequestDto>();
        if (callerRank is not null && callerRank.Value >= GuildRank.Officer)
        {
            // Joined to the applicant so officers see a NAME — the entity-only read carried just a
            // PlayerId and the clients rendered the raw GUID in the applicant list (beta bug).
            var reqs = await _requests.GetPendingForGuildWithPlayersAsync(guildId, ct);
            pending = reqs.Select(r => new GuildJoinRequestDto
            {
                Id = r.Id,
                GuildId = r.GuildId,
                PlayerId = r.PlayerId,
                Username = r.Username,
                DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Username : r.DisplayName,
                Level = r.Level,
                Kind = r.Kind.ToString(),
                Status = r.Status.ToString(),
                CreatedAt = r.CreatedAt,
            }).ToList();
        }

        return new GuildDetailResponse
        {
            Id = guild.Id,
            Name = guild.Name,
            Tag = guild.Tag,
            Description = guild.Description,
            Motd = guild.Motd,
            CrestId = guild.CrestId,
            JoinPolicy = guild.JoinPolicy.ToString(),
            Level = guild.Level,
            Xp = guild.Xp,
            MemberCount = guild.MemberCount,
            MemberCap = guild.MemberCap,
            LeaderId = guild.LeaderId,
            CallerRank = callerRank?.ToString(),
            Members = roster.Select(r => new GuildMemberDto
            {
                PlayerId = r.PlayerId,
                Username = r.Username,
                DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? r.Username : r.DisplayName,
                Level = r.Level,
                Rank = r.Rank.ToString(),
                ContributionTotal = r.ContributionTotal,
                JoinedAt = r.JoinedAt,
                LastActiveAt = callerIsMember ? r.LastActiveAt : DateTimeOffset.MinValue,
                Presence = Presence(r.LastActiveAt, now),
            }).ToList(),
            PendingRequests = pending,
        };
    }

    public static string Presence(DateTimeOffset lastActive, DateTimeOffset now)
    {
        var since = now - lastActive;
        if (since <= TimeSpan.FromDays(1)) return "today";
        if (since <= TimeSpan.FromDays(7)) return "week";
        return "earlier";
    }

    public async Task<IReadOnlyList<GuildSummaryDto>> BrowseGuildsAsync(string? query, int page, CancellationToken ct = default)
    {
        const int pageSize = 25;
        if (page < 1) page = 1;
        var rows = await _guilds.BrowseAsync(query, page, pageSize, ct);
        return rows.Select(e => new GuildSummaryDto
        {
            Id = e.Guild.Id,
            Name = e.Guild.Name,
            Tag = e.Guild.Tag,
            Description = e.Guild.Description,
            JoinPolicy = e.Guild.JoinPolicy.ToString(),
            Level = e.Guild.Level,
            MemberCount = e.Guild.MemberCount,
            MemberCap = e.Guild.MemberCap,
            LeaderDisplayName = e.LeaderDisplayName,
        }).ToList();
    }

    // ════════════════════════════════════════════════════════════ Helpers

    /// <summary>Adds a player as a Member: membership row + Player sync + guild count increment.</summary>
    private async Task JoinAsMemberAsync(Guild guild, Player player, CancellationToken ct)
    {
        await _memberships.CreateAsync(GuildMembership.Create(guild.Id, player.Id, GuildRank.Member), ct);
        player.JoinGuild(guild.Id, GuildRank.Member);
        await _players.UpdateAsync(player, ct);
        guild.IncrementMemberCount();
        await _guilds.UpdateAsync(guild, ct);
    }

    /// <summary>Soft-deletes a membership, clears the Player's guild fields, decrements the count.</summary>
    private async Task RemoveMemberAsync(Guid guildId, Guid playerId, GuildMembership membership, CancellationToken ct)
    {
        membership.SoftDelete();
        await _memberships.UpdateAsync(membership, ct);

        // Through the retrying write: a hit that changed the player row since it was read made this
        // save fail after the membership was already gone, so the player row still named the guild
        // and the account could join no other (audit 2026-12-11, F12).
        if (await _players.FindByIdAsync(playerId, ct) is not null)
            await _players.MutateWithRetryAsync(playerId, p => { p.LeaveGuild(); return true; }, ct);

        var guild = await _guilds.FindByIdAsync(guildId, ct);
        if (guild is not null)
        {
            guild.DecrementMemberCount();
            await _guilds.UpdateAsync(guild, ct);
        }
    }

    private async Task SyncRankAsync(Guid playerId, GuildRank rank, CancellationToken ct)
    {
        var player = await _players.FindByIdAsync(playerId, ct);
        if (player is null) return;
        player.SetGuildRank(rank);
        await _players.UpdateAsync(player, ct);
    }

    /// <summary>Returns a permission failure if the actor is not at least an Officer in the guild; else null.</summary>
    private async Task<GuildActionResult?> RequireOfficerPlusAsync(Guid actorId, Guid guildId, CancellationToken ct)
    {
        var actor = await _memberships.FindByGuildAndPlayerAsync(guildId, actorId, ct);
        if (actor is null) return Conflict(GuildFailureCode.NotInGuild, "You are not a member of this guild.");
        if (actor.Rank < GuildRank.Officer) return Denied("This action requires officer rank or higher.");
        return null;
    }

    private async Task<Player?> ResolveAsync(string usernameOrId, CancellationToken ct)
        => Guid.TryParse(usernameOrId, out var id)
            ? await _players.FindByIdAsync(id, ct)
            : await _players.FindByUsernameAsync(usernameOrId, ct);

    private Task Audit(Guid? actorId, string action, string summary, CancellationToken ct)
        => _audit.AppendAsync(AuditLog.Create(actorId, action, null, summary, null), ct);

    // ── Validation (length + reserved). Uniqueness is checked against the repo separately. ──

    private static readonly System.Text.RegularExpressions.Regex NameChars =
        new(@"^[A-Za-z0-9 '\-]+$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TagChars =
        new(@"^[A-Za-z0-9]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private (GuildFailureCode code, string reason)? ValidateName(string name)
    {
        var n = (name ?? string.Empty).Trim();
        if (n.Length == 0) return (GuildFailureCode.Validation, "Guild name is required.");
        if (n.Length > _config.NameMaxLength)
            return (GuildFailureCode.Validation, $"Guild name must be at most {_config.NameMaxLength} characters.");
        if (ReservedUsernames.IsReserved(n)) return (GuildFailureCode.Validation, "That guild name is reserved.");
        // Letters, digits, spaces, ' and - only. Any character used to let a guild pass as another guild
        // or as staff with lookalike or invisible letters (audit 2026-12-11, O5).
        if (!NameChars.IsMatch(n))
            return (GuildFailureCode.Validation, "Guild names use letters, numbers, spaces, ' and - only.");
        return null;
    }

    private (GuildFailureCode code, string reason)? ValidateTag(string tag)
    {
        var t = (tag ?? string.Empty).Trim();
        if (t.Length < _config.TagMinLength || t.Length > _config.TagMaxLength)
            return (GuildFailureCode.Validation,
                $"Guild tag must be {_config.TagMinLength}–{_config.TagMaxLength} characters.");
        if (ReservedUsernames.IsReserved(t)) return (GuildFailureCode.Validation, "That guild tag is reserved.");
        if (!TagChars.IsMatch(t))
            return (GuildFailureCode.Validation, "Guild tags use letters and numbers only.");
        return null;
    }

    // Result sugar.
    private static GuildActionResult NotFound(string reason) => GuildActionResult.Fail(GuildFailureCode.NotFound, reason);
    private static GuildActionResult Denied(string reason) => GuildActionResult.Fail(GuildFailureCode.PermissionDenied, reason);
    private static GuildActionResult Conflict(GuildFailureCode code, string reason) => GuildActionResult.Fail(code, reason);
}
