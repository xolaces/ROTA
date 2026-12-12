using ROTA.Application.Models;
using ROTA.Domain.Enums;
using ROTA.Shared.DTOs;

namespace ROTA.Application.Interfaces;

// Campaign boss battles (0.5.7.0): the fight that stands between a zone boss clear and its sigil.
public interface ICampaignBossService
{
    // The player's waiting battles, oldest first.
    Task<IReadOnlyList<CampaignBossBattleDto>> GetWaitingAsync(Guid playerId, CancellationToken ct = default);

    // Whether a battle already waits for this boss at this difficulty. The quest attempt refuses the
    // boss node while one does, so two can never wait for the same boss.
    Task<bool> HasWaitingAsync(Guid playerId, string questId, QuestDifficulty difficulty, CancellationToken ct = default);

    // Starts the battle for a sigil the clear would have dropped. Returns the waiting one if it already
    // exists, and null when the sigil summons no raid (the caller then grants the sigil as before).
    // Runs inside the quest attempt's transaction.
    Task<CampaignBossBattleDto?> StartAsync(
        Guid playerId, QuestDefinition quest, QuestDifficulty difficulty, string sigilItemId,
        CancellationToken ct = default);

    // One hit, x1 or x5: Stamina and Health as an ordinary raid hit, raid damage, XP and gold per
    // Stamina. The hit that beats the boss puts the sigil in the bag and ends the battle.
    Task<CampaignBossHitResponse> HitAsync(Guid playerId, Guid battleId, int hitSize, CancellationToken ct = default);
}
