using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Services;

// BETA (System 16 Slice 2 + 5) — admin lifecycle for Gauntlet events. Enforces ≤1 Active on open;
// guards illegal state transitions; every action is audited. The actor check is done at the
// controller (DB re-verify) / CLI bypass layer, matching AdminService's convention.
//
// BETA (System 16 Slice 5) — SettleEventAsync now distributes the rank-band prizes. Idempotency is
// the whole point (the magic/gem money-bug class): every grant is keyed by a unique referenceId
// (the currency ledger's unique partial index + a ReferenceExistsAsync pre-check) or a unique
// ownership index (trophy upsert, honor grant), and the event is only marked Settled after all
// grants commit — so a re-triggered/retried/re-run settle NEVER double-pays tokens, pitchfork, or
// trophies. An already-Settled event short-circuits to a zero-count no-op.
public sealed class GauntletAdminService : IGauntletAdminService
{
    private readonly IGauntletEventRepository _events;
    private readonly IGauntletScoringService _scoring;
    private readonly IGauntletEntryRepository _entries;
    private readonly IGauntletContentProvider _content;
    private readonly IGauntletCurrencyRepository _currency;
    private readonly IPlayerGauntletTrophyRepository _trophies;
    private readonly IPlayerEventMagicRepository _eventMagics;
    private readonly IPlayerMagicHonorRepository _magicHonors;
    private readonly IAuditLogRepository _auditLog;
    private readonly IMasteryService _mastery;
    private readonly IEquipmentService _equipment;
    private readonly GauntletConfig _config;
    private readonly IActiveRaidRepository? _raids;

    public GauntletAdminService(
        IGauntletEventRepository events,
        IGauntletScoringService scoring,
        IGauntletEntryRepository entries,
        IGauntletContentProvider content,
        IGauntletCurrencyRepository currency,
        IPlayerGauntletTrophyRepository trophies,
        IPlayerEventMagicRepository eventMagics,
        IPlayerMagicHonorRepository magicHonors,
        IAuditLogRepository auditLog,
        IMasteryService mastery,
        IOptions<GauntletConfig> config,
        IEquipmentService equipment,
        IActiveRaidRepository? raids = null)
    {
        _raids       = raids;
        _events      = events;
        _scoring     = scoring;
        _entries     = entries;
        _content     = content;
        _currency    = currency;
        _trophies    = trophies;
        _eventMagics = eventMagics;
        _magicHonors = magicHonors;
        _auditLog    = auditLog;
        _mastery     = mastery;
        _equipment   = equipment;
        _config      = config.Value;
    }

    public async Task<GauntletEventActionResult> OpenEventAsync(
        string name, DateTimeOffset startsAt, DateTimeOffset endsAt,
        GauntletEventKind kind = GauntletEventKind.Neck,
        string? loreBlurb = null, string? bannerKey = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return GauntletEventActionResult.Fail("Event name is required.");
        if (endsAt <= startsAt)
            return GauntletEventActionResult.Fail("endsAt must be after startsAt.");

        // ≤1 Active guard (service-level; the repo read is the source of truth).
        var active = await _events.GetActiveAsync(ct);
        if (active is not null)
            return GauntletEventActionResult.Fail(
                $"An active Gauntlet event already exists ({active.Id}). Close it before opening another.");

        // RunNumber counts runs of the SAME kind ("the 3rd Neck Gauntlet").
        var runNumber = await _events.CountByKindAsync(kind, ct) + 1;

        var ev = GauntletEvent.Create(name, startsAt, endsAt, kind, runNumber, loreBlurb, bannerKey);
        ev.Activate();
        await _events.CreateAsync(ev, ct);

        // cross-event rank-magic consumable hand-off (the deferred "spec step 2e").
        // It belongs HERE (at open), not at settle: per-event consumables are scoped to the NEXT event,
        // but auto-settle-on-close runs BEFORE the next event exists. Now that the new event (ev) is
        // created, grant the most-recently-settled event's rank winners their consumable for ev — so a
        // prior rank-1 holder is a CURRENT Wrath owner (×1.25) and ranks 2–10 are CURRENT Blessing
        // owners (×1.10/×1.25 honor logic in Slice 4 combat reads PlayerEventMagic for the active event).
        // rank magics are a NECK-family crown: only a Neck open hands them off, and only from
        // the prior NECK run (a Ring Gauntlet neither receives nor disturbs them).
        int handedOff = kind == GauntletEventKind.Neck
            ? await HandOffRankMagicsAsync(ev.Id, ct)
            : 0;

        await _auditLog.AppendAsync(AuditLog.Create(
            null, "GauntletEventOpen", null,
            $"Opened {kind} event {ev.Id} '{ev.Name}' (run #{runNumber}) [{ev.StartsAt:O}..{ev.EndsAt:O}]. " +
            $"Rank-magic consumables handed off to {handedOff} prior winner(s).", null), ct);

        return GauntletEventActionResult.Ok(GauntletService.MapEvent(ev));
    }

    // Grants the most-recently-settled event's rank winners their per-event consumable, scoped to the
    // NEW event (newEventId). For each settled-event entry with a snapshot rank (LastRank) whose prize
    // band carries a MagicId, grant PlayerEventMagic(player, newEventId, magicId). Idempotent: a
    // FindAsync pre-check skips an existing active grant, and PlayerEventMagicRepository.GrantAsync is
    // itself idempotent (insert-if-absent / restore-if-soft-deleted / no-op-if-active), so a re-opened
    // (or retried) open never double-grants. Returns the number of grants written this call.
    private async Task<int> HandOffRankMagicsAsync(Guid newEventId, CancellationToken ct)
    {
        // kind-scoped: the magic crown passes Neck-run → Neck-run only.
        var prior = await _events.GetMostRecentSettledAsync(GauntletEventKind.Neck, ct);
        if (prior is null)
            return 0;   // first-ever event → nobody to hand off to

        var entries = await _entries.GetForEventAsync(prior.Id, ct);
        int granted = 0;

        foreach (var entry in entries)
        {
            if (entry.LastRank is null)
                continue;   // unranked prior entries earned no rank magic

            var band = _content.GetBandForRank(entry.LastRank.Value);
            if (band?.MagicId is null)
                continue;   // band carries no rank magic (only ranks 1 and 2–10 do)

            // Skip if the player already holds this consumable for the new event (idempotent recovery).
            if (await _eventMagics.FindAsync(entry.PlayerId, newEventId, band.MagicId, ct) is not null)
                continue;

            await _eventMagics.GrantAsync(entry.PlayerId, newEventId, band.MagicId, ct);
            granted++;
        }

        return granted;
    }

    // ── Automatic settlement at EndsAt ────────────────────────────────────────────────────────────
    //
    // A Gauntlet event opens on its own — StartsAt is gated live at GauntletService.cs:84 and :135 —
    // but nothing ever closed it. EndsAt was read only for display and to stamp each ladder stage's
    // expiry; it was never compared against now for a state transition. So the window opened
    // automatically and never shut.
    //
    // Two things were stranded. Every prize-ranked player's tokens, pitchfork, trophy and mastery credit
    // sat unpaid until an admin remembered to press Close and then Settle. And because OpenEventAsync
    // refuses to open while an Active event exists, the stuck event blocked every future Gauntlet run —
    // the whole system halted, not just one payout.
    //
    // This adds only the TRIGGER. The payout logic is untouched: it calls the same CloseEventAsync and
    // SettleEventAsync an admin calls, so there is no second implementation of the prize rules to drift.
    public async Task<int> CloseAndSettleDueEventsAsync(CancellationToken ct = default)
    {
        var due = await _events.GetAwaitingSettlementAsync(DateTimeOffset.UtcNow, ct);

        int settled = 0;
        foreach (var ev in due)
        {
            if (ct.IsCancellationRequested) break;

            // Active → Closed. The state guard inside CloseEventAsync is the latch: a second sweep, or a
            // second app instance, finds Closed and falls through to settlement instead of re-closing.
            if (ev.State == GauntletEventState.Active)
            {
                var closed = await CloseEventAsync(ev.Id, ct);
                if (!closed.Success) continue;   // another sweep won the race, or the row moved on
            }

            // Closed → Settled. Every grant inside is idempotent on a per-(event, player) referenceId
            // with a unique index as the hard backstop, and an already-Settled event takes the zero-count
            // fast path — so a double-fire cannot double-pay.
            var result = await SettleEventAsync(ev.Id, ct);
            if (result.Success) settled++;
        }

        return settled;
    }

    public async Task<GauntletEventActionResult> CloseEventAsync(
        Guid eventId, CancellationToken ct = default)
    {
        var ev = await _events.FindByIdAsync(eventId, ct);
        if (ev is null)
            return GauntletEventActionResult.Fail("Gauntlet event not found.");

        if (ev.State != GauntletEventState.Active)
            return GauntletEventActionResult.Fail(
                $"Cannot close an event in state {ev.State}; must be Active.");

        ev.Close();
        await _events.UpdateAsync(ev, ct);

        // Hits only look at a stage's own end time, which is the event's planned end. Closing early
        // must end the stages too, or they could still be hit for score and rewards (audit
        // 2026-12-11, F5).
        if (_raids is not null)
            await _raids.ExpireGauntletStagesAsync(ev.Id, DateTimeOffset.UtcNow, ct);

        await _auditLog.AppendAsync(AuditLog.Create(
            null, "GauntletEventClose", null,
            $"Closed event {ev.Id} '{ev.Name}'.", null), ct);

        return GauntletEventActionResult.Ok(GauntletService.MapEvent(ev));
    }

    // Settlement runs in one transaction under a lock on the event. It used to pay each player as it
    // went and mark the event Settled at the end, so a run that stopped half way, or an admin settling
    // while the background sweep settled, paid the rank gear again (audit 2026-12-11, F4). Inside the
    // lock the event is read again, so a second run sees Settled and pays nothing.
    public async Task<GauntletEventActionResult> SettleEventAsync(
        Guid eventId, CancellationToken ct = default)
    {
        if (_raids is null)
            return await SettleEventCoreAsync(eventId, ct);

        GauntletEventActionResult? result = null;
        await _raids.AtomicWithAdvisoryLockAsync(eventId, async () =>
        {
            result = await SettleEventCoreAsync(eventId, ct);
            return result.Success;
        }, ct);
        return result!;
    }

    private async Task<GauntletEventActionResult> SettleEventCoreAsync(
        Guid eventId, CancellationToken ct)
    {
        var ev = await _events.FindByIdAsync(eventId, ct);
        if (ev is null)
            return GauntletEventActionResult.Fail("Gauntlet event not found.");

        // Idempotent fast-path: already Settled → no-op, return the summary with ZERO counts (nothing
        // new is paid). A re-settle must never throw or double-pay (the money-bug guard).
        if (ev.State == GauntletEventState.Settled)
            return GauntletEventActionResult.Ok(
                GauntletService.MapEvent(ev), new GauntletSettlementSummaryResponse());

        if (ev.State != GauntletEventState.Closed)
            return GauntletEventActionResult.Fail(
                $"Cannot settle an event in state {ev.State}; must be Closed.");

        // Snapshot ranks (idempotent — re-running over an unchanged board yields identical ranks).
        await _scoring.RecomputeRanksAsync(eventId, ct);

        // Distribute the per-rank-band prizes. Ranks are per-league (Slice 3's ROW_NUMBER
        //    PARTITION BY league), so iterating ALL entries naturally pays every league's rank-1..N
        //    its own band — the per-entry LastRank → band mapping handles league separation.
        var entries = await _entries.GetForEventAsync(eventId, ct);

        int  ranksSettled     = 0;
        long tokensGranted    = 0;
        long pitchforkGranted = 0;
        int  trophiesGranted  = 0;
        int  gearGranted      = 0;

        foreach (var entry in entries)
        {
            // Only ranked entries inside the prize ceiling are paid. Unranked (LastRank == null) or
            // beyond PrizeRankCount → no prize.
            if (entry.LastRank is null || entry.LastRank.Value > _config.PrizeRankCount)
                continue;

            // kind-aware: Ring events use the ring prize set (or magic-stripped Neck bands
            // until the ring set is authored by the content wave).
            var band = _content.GetBandForRank(entry.LastRank.Value, ev.Kind);
            if (band is null)
                continue;   // rank not covered by any band → nothing to grant

            ranksSettled++;

            // GauntletRankEarned mastery counter (a prize-ranked placement).
            // Best-effort + idempotent (per-(event,player) referenceId), so a re-settle never
            // double-counts and a counter failure never blocks the payout. No ambient tx here.
            try
            {
                await _mastery.RecordActivityAsync(
                    entry.PlayerId, MasteryActivityType.GauntletRankEarned, 1,
                    $"mastery:rank:{eventId}:{entry.PlayerId}", ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* best-effort */ }

            // (a) Tokens — idempotent via referenceId + the currency ledger's unique partial index.
            //     ReferenceExistsAsync is the pre-check; the unique index is the hard backstop.
            if (band.Tokens > 0)
            {
                var tokenRef = $"gauntletsettle:{eventId}:{entry.PlayerId}:tokens";
                if (!await _currency.ReferenceExistsAsync(
                        entry.PlayerId, GauntletCurrency.Token,
                        GauntletCurrencyTransactionType.RankReward, tokenRef, ct))
                {
                    await _currency.CreateAsync(GauntletCurrencyTransaction.Create(
                        entry.PlayerId, GauntletCurrency.Token, band.Tokens,
                        GauntletCurrencyTransactionType.RankReward, tokenRef), ct);
                    tokensGranted += band.Tokens;
                }
            }

            // (b) Pitchfork — same idempotency discipline; the index folds currency in, so the
            //     pitchfork referenceId never collides with the token one even with the same type.
            if (band.Pitchfork > 0)
            {
                var pitchforkRef = $"gauntletsettle:{eventId}:{entry.PlayerId}:pitchfork";
                if (!await _currency.ReferenceExistsAsync(
                        entry.PlayerId, GauntletCurrency.Pitchfork,
                        GauntletCurrencyTransactionType.RankReward, pitchforkRef, ct))
                {
                    await _currency.CreateAsync(GauntletCurrencyTransaction.Create(
                        entry.PlayerId, GauntletCurrency.Pitchfork, band.Pitchfork,
                        GauntletCurrencyTransactionType.RankReward, pitchforkRef), ct);
                    pitchforkGranted += band.Pitchfork;
                }
            }

            // (c) Trophy — UpsertAsync is idempotent (one row per (player, trophy); restores a
            //     soft-deleted row; no-op if already owned). Count it as a grant action regardless;
            //     a re-settle hits the already-Settled fast-path above and never reaches here.
            if (band.TrophyId is not null)
            {
                await _trophies.UpsertAsync(entry.PlayerId, band.TrophyId, ct);
                trophiesGranted++;
            }

            // (e) Prize gear — the Tithe-Mark for rank 1. GrantGearAsync stacks, and a re-settle
            //     never reaches here (the already-Settled fast-path above), so one copy per event.
            if (band.GearId is not null)
            {
                await _equipment.GrantGearAsync(entry.PlayerId, band.GearId, 1, ct);
                gearGranted++;
            }

            // (d) Rank magic (Wrath/Blessing) — DEFERRED. The per-event consumable PlayerEventMagic
            // is scoped to the NEXT event, which does not exist yet under auto-settle-on-close. The
            // cross-event consumable hand-off (spec step 2e) is a deliberate FOLLOW-UP — settle writes
            // only the permanent honor (on revoke, step 3) + tokens + pitchfork + trophies.
            // PHASE-2 / FOLLOW-UP: grant band.MagicId as a PlayerEventMagic on the next active event.
        }

        // Honor-echo write-back. RevokeAllForEventAsync soft-deletes every active PlayerEventMagic
        //    for the closing event and RETURNS the revoked rows, giving us the (playerId, magicId)
        //    pairs directly — no separate query. For each revoked holder, write the permanent
        //    PlayerMagicHonor if absent (HasHonorAsync pre-check; GrantAsync is itself idempotent).
        //    Until the cross-event consumable hand-off (the FOLLOW-UP above) is wired, there are
        //    usually no rows to revoke — this mechanism is correct and inert until consumables exist.
        var revoked = await _eventMagics.RevokeAllForEventAsync(eventId, ct);
        int honorsWritten = 0;
        foreach (var grant in revoked)
        {
            if (!await _magicHonors.HasHonorAsync(grant.PlayerId, grant.MagicDefinitionId, ct))
            {
                await _magicHonors.GrantAsync(grant.PlayerId, grant.MagicDefinitionId, ct);
                honorsWritten++;
            }
        }

        // Mark Settled ONLY after all grants commit.
        ev.MarkSettled();
        await _events.UpdateAsync(ev, ct);

        var summary = new GauntletSettlementSummaryResponse
        {
            RanksSettled     = ranksSettled,
            TokensGranted    = tokensGranted,
            PitchforkGranted = pitchforkGranted,
            TrophiesGranted  = trophiesGranted,
            GearGranted      = gearGranted,
            HonorsWritten    = honorsWritten,
        };

        await _auditLog.AppendAsync(AuditLog.Create(
            null, "GauntletEventSettle", null,
            $"Settled event {ev.Id} '{ev.Name}': ranks={ranksSettled}, tokens={tokensGranted}, " +
            $"pitchfork={pitchforkGranted}, trophies={trophiesGranted}, honors={honorsWritten}.", null), ct);

        return GauntletEventActionResult.Ok(GauntletService.MapEvent(ev), summary);
    }
}
