using Microsoft.EntityFrameworkCore;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Infrastructure.Persistence;

namespace ROTA.Infrastructure.Persistence.Repositories;

public sealed class PlayerGearRepository : IPlayerGearRepository
{
    private readonly RotaDbContext _db;

    public PlayerGearRepository(RotaDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<PlayerGear>> GetOwnedAsync(
        Guid playerId, CancellationToken ct = default)
        => await _db.PlayerGear
            .Where(g => g.PlayerId == playerId && !g.IsDeleted && g.Quantity > 0)
            .ToListAsync(ct);

    public async Task<PlayerGear?> GetAsync(
        Guid playerId, string gearDefinitionId, CancellationToken ct = default)
        => await _db.PlayerGear
            .FirstOrDefaultAsync(g => g.PlayerId == playerId
                                   && g.GearDefinitionId == gearDefinitionId, ct);

    public async Task CreateAsync(PlayerGear gear, CancellationToken ct = default)
    {
        _db.PlayerGear.Add(gear);
        await _db.SaveChangesAsync(ct);
    }

    // Writes a change of quantity as "add this much" rather than "set it to this", so a grant and a
    // use of the same gear that commit side by side both count. Writing the whole row overwrote
    // the other one (audit 2026-12-11, F6: reforge while looting).
    public async Task UpdateAsync(PlayerGear gear, CancellationToken ct = default)
    {
        var entry = _db.Entry(gear);
        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
        {
            _db.PlayerGear.Update(gear);
            await _db.SaveChangesAsync(ct);
            return;
        }

        var quantity = entry.Property(g => g.Quantity);
        int delta = gear.Quantity - quantity.OriginalValue;
        if (delta != 0)
        {
            int rows = await _db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE player_gear
                SET quantity = quantity + {delta}, is_deleted = (quantity + {delta} = 0), updated_at = NOW()
                WHERE id = {gear.Id} AND quantity + {delta} >= 0", ct);
            if (rows == 0)
                throw new InvalidOperationException(
                    $"Gear changed underneath: {gear.GearDefinitionId} cannot change by {delta}.");
            quantity.IsModified = false;
            entry.Property(g => g.IsDeleted).IsModified = false;
            entry.Property(g => g.UpdatedAt).IsModified = false;
        }
        await _db.SaveChangesAsync(ct);
        if (delta != 0)
            await entry.ReloadAsync(ct);
    }
}
