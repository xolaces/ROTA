using ROTA.Shared.DTOs;

namespace ROTA.Application.Interfaces;

public interface ILegionService
{
    // ownership
    Task<IReadOnlyList<OwnedUnitResponse>>   GetOwnedUnitsAsync(Guid playerId, CancellationToken ct = default);
    Task<IReadOnlyList<OwnedLegionResponse>> GetOwnedLegionsAsync(Guid playerId, CancellationToken ct = default);
    Task<IReadOnlyList<UnitCatalogueEntry>>   GetUnitCatalogueAsync(Guid playerId, CancellationToken ct = default);
    Task<IReadOnlyList<LegionCatalogueEntry>> GetLegionCatalogueAsync(Guid playerId, CancellationToken ct = default);

    // assembly + power
    Task<SetActiveLegionResult> SetActiveLegionAsync(Guid playerId, string legionDefinitionId, CancellationToken ct = default);
    Task<AssignSlotResult>      AssignSlotAsync(Guid playerId, string legionDefinitionId, string family, int slotIndex, string unitDefinitionId, CancellationToken ct = default);
    Task<ClearSlotResult>       ClearSlotAsync(Guid playerId, string legionDefinitionId, string family, int slotIndex, CancellationToken ct = default);
    Task<LegionPowerResult>     ComputeLegionPowerAsync(Guid playerId, string legionDefinitionId, CancellationToken ct = default);
    Task<LegionDetailResponse?> GetLegionDetailAsync(Guid playerId, string legionDefinitionId, CancellationToken ct = default);

    // commander slot
    Task<CommanderEquipResult>   EquipCommanderAsync(Guid playerId, string gearDefinitionId, CancellationToken ct = default);
    Task<CommanderUnequipResult> UnequipCommanderAsync(Guid playerId, CancellationToken ct = default);
    Task<CommanderGearResponse?> GetCommanderAsync(Guid playerId, CancellationToken ct = default);

    // economy / acquisition
    Task GrantUnitAsync(Guid playerId, string unitDefinitionId, CancellationToken ct = default);
    Task GrantLegionAsync(Guid playerId, string legionDefinitionId, CancellationToken ct = default);
    Task EnsureStarterKitAsync(Guid playerId, CancellationToken ct = default);
    Task<BuyUnitResult>  BuyUnitAsync(Guid playerId, string unitDefinitionId, CancellationToken ct = default);
    Task<BuyLegionResult> BuyLegionAsync(Guid playerId, string legionDefinitionId, CancellationToken ct = default);
}
