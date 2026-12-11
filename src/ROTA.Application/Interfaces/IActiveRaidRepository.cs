using ROTA.Domain.Entities;

namespace ROTA.Application.Interfaces;

public interface IActiveRaidRepository
{
    Task<ActiveRaid?> FindByIdAsync(Guid id, CancellationToken ct = default);

    // Like FindByIdAsync but Includes the SummonedByPlayer navigation so callers can map
    // SummonedByUsername. Returns a tracked entity — safe to mutate (Share) and persist via UpdateAsync.
    Task<ActiveRaid?> FindByIdWithSummonerAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<ActiveRaid>> GetAllActiveAsync(CancellationToken ct = default);

    // defeated (Lootable) raids where this player has a participant row with UNCLAIMED deferred
    // rewards (RewardedAt == null). Surfaced in the caller's active-raid list so they can return and
    // claim. SummonedByPlayer is Included for the response mapping.
    Task<IReadOnlyList<ActiveRaid>> GetLootableUnclaimedForPlayerAsync(Guid playerId, CancellationToken ct = default);

    // BETA (System 16 Slice 7) — all of a player's Gauntlet ladder raids for one event
    // (summoned_by_player_id == playerId && gauntlet_event_id == eventId && !is_deleted), regardless
    // of defeated/expired state. The ladder service reads these to find the current target stage or
    // derive the next stage to spawn. Not Include()-hydrated (the ladder maps from the entity directly).
    Task<IReadOnlyList<ActiveRaid>> GetGauntletStagesForPlayerAsync(
        Guid playerId, Guid gauntletEventId, CancellationToken ct = default);

    // World-raid expiry settlement — timer-only raids (MaxHp == 0) whose clock has run out but which are
    // still sitting in Active, i.e. nobody has settled the damage ladder yet. Scoped to MaxHp == 0 on
    // purpose: an ordinary health-pool raid that expires un-killed FAILED, and failing pays nothing.
    // Ordered oldest-first so a backlog drains in the order it accrued, and capped so one sweep tick can
    // never pull an unbounded set into memory.
    Task<IReadOnlyList<ActiveRaid>> GetExpiredUnsettledTimerRaidsAsync(
        DateTimeOffset asOf, int limit, CancellationToken ct = default);

    // Raids with nothing left to do, oldest first, capped: legacy Looted rows; Lootable raids whose
    // claim window (ExpiresAt + the window, i.e. claimCutoff) has passed; ordinary health-pool raids
    // that ran out of time with health left (failed, and failure pays nothing); and soft-deleted rows.
    // Gauntlet stages are never spent — the ladder reads its own history.
    Task<IReadOnlyList<ActiveRaid>> GetSpentAsync(
        DateTimeOffset now, DateTimeOffset claimCutoff, int limit, CancellationToken ct = default);

    Task<ActiveRaid> CreateAsync(ActiveRaid raid, CancellationToken ct = default);
    Task UpdateAsync(ActiveRaid raid, CancellationToken ct = default);

    // Removes the raid row and everything hanging off it (participants by cascade, magics by hand —
    // raid_magics carries no FK). Returns false when the row was already gone.
    Task<bool> DeleteAsync(Guid raidId, CancellationToken ct = default);

    /// <summary>Ends every Gauntlet stage of an event that would still be open at <paramref name="at"/>.</summary>
    Task ExpireGauntletStagesAsync(Guid eventId, DateTimeOffset at, CancellationToken ct = default);

    // Removes the raid only when no participant row remains, in one statement, so two claimants
    // finishing together cannot both try to take it. Returns true for the caller that removed it.
    Task<bool> DeleteIfEmptyAsync(Guid raidId, CancellationToken ct = default);

    // Acquires a PostgreSQL FOR UPDATE row lock on the raid row, then runs the mutate
    // delegate under that lock within a single transaction.
    // Returns true and commits if mutate returns true; rolls back and returns false otherwise.
    // All repository calls inside mutate that share the same DbContext execute within
    // this transaction — rewards are therefore granted exactly once, atomically with the kill.
    Task<bool> AtomicApplyHitAsync(
        Guid raidId,
        Func<ActiveRaid, Task<bool>> mutate,
        CancellationToken ct = default);

    // AtomicApplyHitAsync for a timer-only raid (MaxHp == 0). Those hits share no health, so players do not
    // wait for each other: a hit waits only for the same player's last one, and for anything that takes the
    // whole raid (settling it, removing it, its magics), which in turn waits for every hit in flight.
    // The raid handed to mutate is a read-only copy: changes to it are NOT saved.
    Task<bool> AtomicApplyTimerHitAsync(
        Guid raidId,
        Guid playerId,
        Func<ActiveRaid, Task<bool>> mutate,
        CancellationToken ct = default);

    // Adds one to the raid's participant count in the database.
    Task AddParticipantAsync(Guid raidId, CancellationToken ct = default);

    // Acquires the same pg_advisory_xact_lock for raidId, then runs the delegate within a
    // single transaction.  Used by magic application to serialise slot count→insert.
    // Returns true and commits if action returns true; rolls back and returns false otherwise.
    Task<bool> AtomicWithAdvisoryLockAsync(
        Guid raidId,
        Func<Task<bool>> action,
        CancellationToken ct = default);
}
