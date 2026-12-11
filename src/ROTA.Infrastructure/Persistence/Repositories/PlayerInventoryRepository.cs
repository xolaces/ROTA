using Microsoft.EntityFrameworkCore;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Infrastructure.Persistence;

namespace ROTA.Infrastructure.Persistence.Repositories;

public sealed class PlayerInventoryRepository : IPlayerInventoryRepository
{
    private readonly RotaDbContext _db;

    public PlayerInventoryRepository(RotaDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<PlayerInventoryItem>> GetAllForPlayerAsync(
        Guid playerId, CancellationToken ct = default)
        => await _db.PlayerInventoryItems
            .Where(i => i.PlayerId == playerId)
            .ToListAsync(ct);

    public async Task<PlayerInventoryItem?> GetAsync(
        Guid playerId, string itemDefinitionId, CancellationToken ct = default)
        => await _db.PlayerInventoryItems
            .FirstOrDefaultAsync(i => i.PlayerId == playerId
                                   && i.ItemDefinitionId == itemDefinitionId, ct);

    public async Task CreateAsync(PlayerInventoryItem item, CancellationToken ct = default)
    {
        _db.PlayerInventoryItems.Add(item);
        await _db.SaveChangesAsync(ct);
    }

    // Writes a change of quantity as "add this much" rather than "set it to this". Callers read the
    // row, change it in memory and save it; writing the whole row then overwrote any grant or use
    // that committed in between. Loot claims take a different lock from item use, so using a stack
    // while claiming loot of the same item gave the used stack back (audit 2026-12-11, F6).
    public async Task UpdateAsync(PlayerInventoryItem item, CancellationToken ct = default)
    {
        var entry = _db.Entry(item);
        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
        {
            _db.PlayerInventoryItems.Update(item);
            await _db.SaveChangesAsync(ct);
            return;
        }

        var quantity = entry.Property(i => i.Quantity);
        int delta = item.Quantity - quantity.OriginalValue;
        if (delta != 0)
        {
            int rows = await _db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE player_inventory_items SET quantity = quantity + {delta}, updated_at = NOW()
                WHERE id = {item.Id} AND quantity + {delta} >= 0", ct);
            if (rows == 0)
                throw new InvalidOperationException(
                    $"Inventory changed underneath: {item.ItemDefinitionId} cannot change by {delta}.");
            quantity.IsModified = false;
            entry.Property(i => i.UpdatedAt).IsModified = false;
        }
        await _db.SaveChangesAsync(ct);
        if (delta != 0)
            await entry.ReloadAsync(ct);
    }

    public async Task AddAsync(Guid playerId, string itemDefinitionId, int quantity, CancellationToken ct = default)
        => await _db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO player_inventory_items (player_id, item_definition_id, quantity)
            VALUES ({playerId}, {itemDefinitionId}, {quantity})
            ON CONFLICT (player_id, item_definition_id)
            DO UPDATE SET quantity = player_inventory_items.quantity + EXCLUDED.quantity, updated_at = NOW()", ct);
}
