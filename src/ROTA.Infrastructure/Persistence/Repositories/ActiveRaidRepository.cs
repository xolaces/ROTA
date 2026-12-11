using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Infrastructure.Persistence;

namespace ROTA.Infrastructure.Persistence.Repositories;

public sealed class ActiveRaidRepository : IActiveRaidRepository
{
    private readonly RotaDbContext _db;

    // Where hits on one raid wait their turn BEFORE they open a transaction. The database lock below is what
    // makes a hit correct; this line only keeps the wait from holding a connection, so a crowded raid cannot
    // use them all up and slow the game for people who are not in it. Raids share a fixed set of lines, so
    // now and then two raids wait in the same one, which costs a little time and nothing else.
    private static readonly SemaphoreSlim[] HitLines =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public ActiveRaidRepository(RotaDbContext db)
    {
        _db = db;
    }

    public async Task<ActiveRaid?> FindByIdAsync(Guid id, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Where(r => r.Id == id && !r.IsDeleted)
            .FirstOrDefaultAsync(ct);

    public async Task<ActiveRaid?> FindByIdWithSummonerAsync(Guid id, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Include(r => r.SummonedByPlayer)
            .Where(r => r.Id == id && !r.IsDeleted)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ActiveRaid>> GetAllActiveAsync(CancellationToken ct = default)
        => await _db.ActiveRaids
            .Include(r => r.SummonedByPlayer)
            .Where(r => !r.IsDefeated && !r.IsDeleted && r.ExpiresAt > DateTimeOffset.UtcNow)
            // Deterministic order so the public list doesn't reshuffle every load (low-HP-first =
            // closest-to-death surfaces first). Client sort controls reorder client-side.
            .OrderBy(r => r.CurrentHp)
            .ToListAsync(ct);

    // Lootable raids the caller can still claim (participant row with RewardedAt == null).
    public async Task<IReadOnlyList<ActiveRaid>> GetLootableUnclaimedForPlayerAsync(
        Guid playerId, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Include(r => r.SummonedByPlayer)
            .Where(r => !r.IsDeleted
                        && r.LifecycleState == Domain.Enums.RaidLifecycleState.Lootable
                        && _db.RaidParticipants.Any(p =>
                               p.ActiveRaidId == r.Id && p.PlayerId == playerId
                               && !p.IsDeleted && p.RewardedAt == null))
            .ToListAsync(ct);

    // World-raid expiry settlement — timer-only raids past ExpiresAt still sitting in Active.
    // LifecycleState is the settlement latch, so filtering on it here is what stops an already-settled
    // raid coming back on the next tick. Not Include()-hydrated: the sweeper re-reads each raid inside
    // its own advisory lock and never maps a summoner name.
    public async Task<IReadOnlyList<ActiveRaid>> GetExpiredUnsettledTimerRaidsAsync(
        DateTimeOffset asOf, int limit, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Where(r => !r.IsDeleted
                        && r.MaxHp == 0
                        && r.ExpiresAt <= asOf
                        && r.LifecycleState == Domain.Enums.RaidLifecycleState.Active)
            .OrderBy(r => r.ExpiresAt)
            .Take(limit)
            .ToListAsync(ct);

    // every Gauntlet ladder raid this player has for the event (any state).
    // Ordered by CreatedAt so the most recent stage is last; the ladder service re-derives the stage
    // number from RaidDefinitionId ("gauntlet_stage_N") rather than trusting order.
    public async Task<IReadOnlyList<ActiveRaid>> GetGauntletStagesForPlayerAsync(
        Guid playerId, Guid gauntletEventId, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Where(r => r.SummonedByPlayerId == playerId
                        && r.GauntletEventId == gauntletEventId
                        && !r.IsDeleted)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ActiveRaid>> GetSpentAsync(
        DateTimeOffset now, DateTimeOffset claimCutoff, int limit, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Where(r => r.GauntletEventId == null
                        && (r.IsDeleted
                            || r.LifecycleState == Domain.Enums.RaidLifecycleState.Looted
                            || (r.LifecycleState == Domain.Enums.RaidLifecycleState.Lootable
                                && r.ExpiresAt <= claimCutoff)
                            || (r.LifecycleState == Domain.Enums.RaidLifecycleState.Active
                                && r.MaxHp > 0
                                && r.ExpiresAt <= now)))
            .OrderBy(r => r.ExpiresAt)
            .Take(limit)
            .ToListAsync(ct);

    public async Task<ActiveRaid> CreateAsync(ActiveRaid raid, CancellationToken ct = default)
    {
        _db.ActiveRaids.Add(raid);
        await _db.SaveChangesAsync(ct);
        return raid;
    }

    public async Task ExpireGauntletStagesAsync(Guid eventId, DateTimeOffset at, CancellationToken ct = default)
        => await _db.ActiveRaids
            .Where(r => r.GauntletEventId == eventId && r.ExpiresAt > at)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, at), ct);

    public async Task<bool> DeleteAsync(Guid raidId, CancellationToken ct = default)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM raid_magics WHERE active_raid_id = {raidId}", ct);
        var rows = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM active_raids WHERE id = {raidId}", ct);
        return rows == 1;
    }

    public async Task<bool> DeleteIfEmptyAsync(Guid raidId, CancellationToken ct = default)
    {
        var rows = await _db.Database.ExecuteSqlInterpolatedAsync($@"
            DELETE FROM active_raids
             WHERE id = {raidId}
               AND NOT EXISTS (SELECT 1 FROM raid_participants p WHERE p.active_raid_id = {raidId})", ct);
        if (rows == 1)
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM raid_magics WHERE active_raid_id = {raidId}", ct);
        return rows == 1;
    }

    public async Task UpdateAsync(ActiveRaid raid, CancellationToken ct = default)
    {
        // Mark THIS entity Modified — never DbSet.Update(raid), which cascades Modified across the
        // whole loaded graph. Raids are loaded via FindByIdWithSummonerAsync (Include SummonedByPlayer),
        // and Player carries an xmin concurrency token. During a loot claim the reward grants bump
        // that player's row inside the advisory-lock transaction, so cascading would re-issue an UPDATE
        // for the summoner using the xmin captured BEFORE those grants — 0 rows matched, and the whole
        // claim throws DbUpdateConcurrencyException after the rewards already committed.
        // Setting State directly attaches a detached entity and touches no navigation.
        _db.Entry(raid).State = EntityState.Modified;
        await _db.SaveChangesAsync(ct);
    }

    // AtomicApplyHitAsync — serialisation + reward-atomicity wrapper.
    //
    // Serialisation: pg_advisory_xact_lock acquires a PostgreSQL advisory lock on a stable
    // int64 derived from raidId.  Only one transaction per raidId executes the critical
    // section at a time; all others block until the lock holder commits or rolls back, at
    // which point they see the committed state (READ COMMITTED).  The lock is released
    // automatically when the transaction ends — no explicit release needed.
    //
    // Atomicity: the EF Core transaction wraps all repositories sharing this DbContext
    // (participants, players, resources, gems, stats, inventory), so kill rewards are committed
    // exactly once — and only after the kill is confirmed.
    //
    // Stamina spend runs INSIDE this transaction (v0.2.5): EnergyService → PlayerResourceRepository
    // .AtomicUpdateAsync detects the ambient transaction and participates in it, so a rolled-back
    // hit also rolls back the spend. No separate refund path is needed.
    public async Task<bool> AtomicApplyHitAsync(
        Guid raidId,
        Func<ActiveRaid, Task<bool>> mutate,
        CancellationToken ct = default)
    {
        var line = HitLines[(uint)raidId.GetHashCode() % HitLines.Length];
        await line.WaitAsync(ct);
        try     { return await ApplyHitInTurnAsync(raidId, mutate, ct); }
        finally { line.Release(); }
    }

    private async Task<bool> ApplyHitInTurnAsync(
        Guid raidId,
        Func<ActiveRaid, Task<bool>> mutate,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // pg_advisory_xact_lock blocks any other session that requests the same key, which
        // serialises concurrent hits on this raid without any external lock service.
        await LockAsync(tx, "pg_advisory_xact_lock", LockId(raidId), ct);

        // EF Core identity resolution would return the stale entity already in the change
        // tracker (loaded by FindByIdAsync earlier in HitRaidAsync) instead of materialising
        // a fresh row from the database.  Clearing the tracker forces EF Core to issue a
        // real query and return whatever is committed — critical after the advisory lock
        // unblocks and the winner's changes are visible.
        _db.ChangeTracker.Clear();

        var raid = await _db.ActiveRaids
            .Where(r => r.Id == raidId && !r.IsDeleted)
            .FirstOrDefaultAsync(ct);

        if (raid is null)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        if (!await mutate(raid))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        // SaveChanges here captures any entity changes not yet flushed by sub-operations
        // (e.g., the raid's UpdatedAt from TakeDamage/MarkDefeated if not saved earlier).
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> AtomicApplyTimerHitAsync(
        Guid raidId,
        Guid playerId,
        Func<ActiveRaid, Task<bool>> mutate,
        CancellationToken ct = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Shared on the raid: hits run side by side, while settlement, removal and magic slots take the same
        // key exclusively and so still see a raid with nobody mid-hit. Exclusive on this player's part of it.
        // Always in this order; nobody else takes the second key, so the two cannot deadlock.
        await LockAsync(tx, "pg_advisory_xact_lock_shared", LockId(raidId), ct);
        await LockAsync(tx, "pg_advisory_xact_lock", LockId(raidId) ^ LockId(playerId), ct);
        _db.ChangeTracker.Clear();

        // Untracked: saving it would lock the raid's row until commit and put every player back in one queue.
        var raid = await _db.ActiveRaids.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == raidId && !r.IsDeleted, ct);
        if (raid is null || !await mutate(raid))
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public Task AddParticipantAsync(Guid raidId, CancellationToken ct = default)
        => _db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE active_raids SET participant_count = participant_count + 1, updated_at = NOW() WHERE id = {raidId}", ct);

    private static long LockId(Guid id) => BitConverter.ToInt64(id.ToByteArray(), 0);

    // Issued on the DbContext's own connection and transaction, so PostgreSQL holds the lock until that
    // transaction ends. `function` is one of the constants above, never input.
    private async Task LockAsync(IDbContextTransaction tx, string function, long lockId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT {function}(@lockId)",
            (NpgsqlConnection)_db.Database.GetDbConnection(), (NpgsqlTransaction)tx.GetDbTransaction());
        command.Parameters.AddWithValue("lockId", NpgsqlDbType.Bigint, lockId);
        await command.ExecuteNonQueryAsync(ct);
    }

    // Generic advisory-lock wrapper reused by magic slot allocation (count → insert must be atomic).
    // Does NOT reload the raid entity — callers are responsible for their own queries inside action.
    public async Task<bool> AtomicWithAdvisoryLockAsync(
        Guid raidId,
        Func<Task<bool>> action,
        CancellationToken ct = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await LockAsync(tx, "pg_advisory_xact_lock", LockId(raidId), ct);

        _db.ChangeTracker.Clear();

        if (!await action())
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
