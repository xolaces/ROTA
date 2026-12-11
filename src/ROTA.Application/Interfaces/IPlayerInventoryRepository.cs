using ROTA.Domain.Entities;

namespace ROTA.Application.Interfaces;

public interface IPlayerInventoryRepository
{
    Task<IReadOnlyList<PlayerInventoryItem>> GetAllForPlayerAsync(Guid playerId, CancellationToken ct = default);
    Task<PlayerInventoryItem?> GetAsync(Guid playerId, string itemDefinitionId, CancellationToken ct = default);
    Task CreateAsync(PlayerInventoryItem item, CancellationToken ct = default);
    Task UpdateAsync(PlayerInventoryItem item, CancellationToken ct = default);

    /// <summary>Adds to the player's stack in one statement, creating it if needed. Safe beside any
    /// other grant to the same stack, and rides the caller's transaction.</summary>
    Task AddAsync(Guid playerId, string itemDefinitionId, int quantity, CancellationToken ct = default);
}
