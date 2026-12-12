using ROTA.Domain.Entities;
using ROTA.Domain.Enums;

namespace ROTA.Application.Interfaces;

public interface ICampaignBossBattleRepository
{
    Task<CampaignBossBattle?> FindAsync(Guid id, CancellationToken ct = default);

    Task<CampaignBossBattle?> FindForBossAsync(
        Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default);

    Task<IReadOnlyList<CampaignBossBattle>> GetForPlayerAsync(Guid playerId, CancellationToken ct = default);

    Task CreateAsync(CampaignBossBattle battle, CancellationToken ct = default);
    Task UpdateAsync(CampaignBossBattle battle, CancellationToken ct = default);
    Task DeleteAsync(CampaignBossBattle battle, CancellationToken ct = default);
}
