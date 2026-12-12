using Microsoft.EntityFrameworkCore;
using ROTA.Application.Interfaces;
using ROTA.Domain.Entities;
using ROTA.Domain.Enums;

namespace ROTA.Infrastructure.Persistence.Repositories;

public sealed class CampaignBossBattleRepository : ICampaignBossBattleRepository
{
    private readonly RotaDbContext _db;

    public CampaignBossBattleRepository(RotaDbContext db)
    {
        _db = db;
    }

    public async Task<CampaignBossBattle?> FindAsync(Guid id, CancellationToken ct = default)
        => await _db.CampaignBossBattles.FirstOrDefaultAsync(b => b.Id == id, ct);

    public async Task<CampaignBossBattle?> FindForBossAsync(
        Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default)
        => await _db.CampaignBossBattles
            .FirstOrDefaultAsync(b => b.PlayerId == playerId
                                   && b.QuestId == questId
                                   && b.Difficulty == difficulty, ct);

    public async Task<IReadOnlyList<CampaignBossBattle>> GetForPlayerAsync(
        Guid playerId, CancellationToken ct = default)
        => await _db.CampaignBossBattles
            .Where(b => b.PlayerId == playerId)
            .OrderBy(b => b.CreatedAt)
            .ToListAsync(ct);

    public async Task CreateAsync(CampaignBossBattle battle, CancellationToken ct = default)
    {
        _db.CampaignBossBattles.Add(battle);
        await _db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(CampaignBossBattle battle, CancellationToken ct = default)
    {
        _db.CampaignBossBattles.Update(battle);
        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(CampaignBossBattle battle, CancellationToken ct = default)
    {
        _db.CampaignBossBattles.Remove(battle);
        await _db.SaveChangesAsync(ct);
    }
}
