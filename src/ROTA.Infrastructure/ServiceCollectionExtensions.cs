using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ROTA.Application.Configuration;
using ROTA.Application.Interfaces;
using ROTA.Application.Services;
using ROTA.Application.Validators;
using ROTA.Infrastructure.Persistence.Repositories;
using ROTA.Infrastructure.Services;

namespace ROTA.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRotaServices(
        this IServiceCollection services,
        string contentRootPath = "")
    {
        // Repositories — scoped to match DbContext lifetime
        services.AddScoped<IPlayerRepository, PlayerRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IBetaResetService, ROTA.Infrastructure.Maintenance.BetaResetService>();
        services.AddScoped<IPunishmentLogRepository, PunishmentLogRepository>();
        services.AddScoped<IPlayerResourceRepository, PlayerResourceRepository>();
        services.AddScoped<IGemTransactionRepository, GemTransactionRepository>();
        // Exploit audit 2026-06-14 (D/E/I/H) — per-player advisory lock for TOCTOU-prone mutations.
        services.AddScoped<IPlayerMutationLock, PlayerMutationLock>();
        services.AddScoped<IQuestProgressRepository, QuestProgressRepository>();
        services.AddScoped<IQuestDifficultyProgressRepository, QuestDifficultyProgressRepository>();
        services.AddScoped<ICampaignBossBattleRepository, CampaignBossBattleRepository>();
        services.AddScoped<IActiveRaidRepository, ActiveRaidRepository>();
        services.AddScoped<IRaidParticipantRepository, RaidParticipantRepository>();
        services.AddScoped<IPlayerInventoryRepository, PlayerInventoryRepository>();
        services.AddScoped<IPlayerDailyChestRepository, PlayerDailyChestRepository>();   // System 29
        services.AddScoped<IBetaKeyRepository, BetaKeyRepository>();
        services.AddScoped<IPasswordResetTokenRepository, PasswordResetTokenRepository>();
        services.AddScoped<IPlayerEquipmentRepository, PlayerEquipmentRepository>();
        services.AddScoped<IPlayerGearRepository, PlayerGearRepository>();
        // player market.
        services.AddScoped<IMarketListingRepository, MarketListingRepository>();
        services.AddScoped<IMarketTransactionRepository, MarketTransactionRepository>();
        services.AddScoped<IPlayerMagicRepository, PlayerMagicRepository>();
        services.AddScoped<IRaidMagicRepository, RaidMagicRepository>();
        services.AddScoped<IPlayerUnitRepository, PlayerUnitRepository>();
        services.AddScoped<IPlayerLegionRepository, PlayerLegionRepository>();
        services.AddScoped<IPlayerLegionSlotRepository, PlayerLegionSlotRepository>();
        services.AddScoped<IPlayerCommanderGearRepository, PlayerCommanderGearRepository>();
        services.AddScoped<ILeaderboardEntryRepository, LeaderboardEntryRepository>();
        services.AddScoped<IOutboundEmailRepository, OutboundEmailRepository>();
        services.AddScoped<IPinnacleClaimRepository, PinnacleClaimRepository>();
        services.AddScoped<IFriendshipRepository, FriendshipRepository>();
        services.AddScoped<IBlockRepository, BlockRepository>();
        services.AddScoped<IPrivateMessageRepository, PrivateMessageRepository>();
        // Guild Foundations
        services.AddScoped<IGuildRepository, GuildRepository>();
        services.AddScoped<IGuildMembershipRepository, GuildMembershipRepository>();
        services.AddScoped<IGuildJoinRequestRepository, GuildJoinRequestRepository>();
        // Guild sigil economy
        services.AddScoped<IGuildEconomyRepository, GuildEconomyRepository>();
        // Masteries Core
        services.AddScoped<IPlayerMasteryRepository, PlayerMasteryRepository>();
        services.AddScoped<IPlayerMasteryActivityRepository, PlayerMasteryActivityRepository>();
        services.AddScoped<IMasteryRespecRepository, MasteryRespecRepository>();
        services.AddScoped<IMasteryRespecCapStore, MasteryRespecCapStore>();
        // TICKET 46 — Achievement Points
        services.AddScoped<IAchievementProgressRepository, AchievementProgressRepository>();
        services.AddScoped<IAchievementAwardRepository, AchievementAwardRepository>();
        services.AddScoped<IAchievementProgressEventRepository, AchievementProgressEventRepository>();

        // Gauntlet repositories
        services.AddScoped<IGauntletEventRepository, GauntletEventRepository>();
        services.AddScoped<IGauntletEntryRepository, GauntletEntryRepository>();
        services.AddScoped<IStrikeRepository, StrikeRepository>();
        services.AddScoped<IGauntletCurrencyRepository, GauntletCurrencyRepository>();
        services.AddScoped<IPlayerGauntletTrophyRepository, PlayerGauntletTrophyRepository>();
        services.AddScoped<IGauntletBattalionRepository, GauntletBattalionRepository>();   // System 24 (D8)
        services.AddScoped<IPlayerEventMagicRepository, PlayerEventMagicRepository>();
        services.AddScoped<IPlayerMagicHonorRepository, PlayerMagicHonorRepository>();

        // Infrastructure services
        services.AddScoped<IAuthLockoutService, AuthLockoutService>();
        services.AddScoped<IRaidHitCache, RaidHitCache>();

        // Phase 2 — Ops & Social: operator email backbone
        services.AddScoped<IEmailService, SmtpEmailService>();
        services.AddSingleton<IEmailSendQueue, EmailSendQueue>();
        // Anti-spam limiter for player submissions (T37 reports, T38 bug/ticket)
        services.AddScoped<ISubmissionRateLimiter, SubmissionRateLimiter>();
        // Short-window chat throttle for SignalR sends (exploit-audit finding J). Singleton: depends
        // only on the singleton mux + IOptions<RateLimitConfig>.
        services.AddSingleton<IChatRateLimiter, ChatRateLimiter>();
        services.AddSingleton<IActionPacer, RedisActionPacer>();
        services.AddSingleton<IPlayHours, RedisPlayHours>();
        services.AddSingleton<IServiceNoticeStore, RedisServiceNoticeStore>();
        services.AddSingleton<IClientErrorStore, RedisClientErrorStore>();
        // World-chat ring buffer
        services.AddScoped<IWorldChatStore, RedisWorldChatStore>();
        // Guild-chat ring buffer (System 21 Slice 2) — per-guild keyed
        services.AddScoped<IGuildChatStore, RedisGuildChatStore>();

        // Content definition providers — singletons: JSON files read once at startup
        services.AddSingleton<IQuestDefinitionProvider>(
            _ => new QuestDefinitionProvider(contentRootPath));
        services.AddSingleton<IRaidDefinitionProvider>(sp =>                       // + the Gauntlet's generated stages
            new RaidDefinitionProvider(contentRootPath, sp.GetRequiredService<IGauntletContentProvider>()));
        services.AddSingleton<IItemDefinitionProvider>(
            _ => new ItemDefinitionProvider(contentRootPath));
        services.AddSingleton<IDailyChestPoolProvider>(sp =>                       // System 29
            new DailyChestPoolProvider(contentRootPath, sp.GetRequiredService<IItemDefinitionProvider>()));
        services.AddSingleton<ILootTableProvider>(sp =>
            new LootTableProvider(contentRootPath, sp.GetRequiredService<IRaidDefinitionProvider>()));
        services.AddSingleton<IGearDefinitionProvider>(
            _ => new GearDefinitionProvider(contentRootPath));

        // recipe content is validated against the item/unit/legion/gear providers,
        // so it must be constructed AFTER them. Eagerly constructed in Program.cs so a recipe naming a
        // nonexistent ingredient, or one that could mint value from nothing, fails the boot.
        services.AddSingleton<ICraftingRecipeProvider>(sp =>
            new CraftingRecipeProvider(
                contentRootPath,
                sp.GetRequiredService<IItemDefinitionProvider>(),
                sp.GetRequiredService<IUnitDefinitionProvider>(),
                sp.GetRequiredService<ILegionDefinitionProvider>(),
                sp.GetRequiredService<IGearDefinitionProvider>()));
        services.AddSingleton<IMagicDefinitionProvider>(
            _ => new MagicDefinitionProvider(contentRootPath));
        services.AddSingleton<IUnitDefinitionProvider>(
            _ => new UnitDefinitionProvider(contentRootPath));
        services.AddSingleton<ILegionDefinitionProvider>(
            _ => new LegionDefinitionProvider(contentRootPath));
        // the four Ancient definitions; throws at startup on bad content.
        services.AddSingleton<IMasteryDefinitionProvider>(
            _ => new MasteryDefinitionProvider(contentRootPath));
        // TICKET 46 (Achievements) — the achievement roster; throws at startup on bad content. System 25:
        // also synthesizes the per-zone rerun ladders from the quest roster + the AchievementConfig ladder.
        services.AddSingleton<IAchievementDefinitionProvider>(sp =>
            new AchievementDefinitionProvider(
                contentRootPath,
                sp.GetRequiredService<IQuestDefinitionProvider>(),
                sp.GetRequiredService<IOptions<AchievementConfig>>().Value,
                sp.GetRequiredService<IRaidDefinitionProvider>()));
        // subject catalog (bug/report subject lists + feedback category); throws at startup on bad content.
        services.AddSingleton<ISubjectCatalogProvider>(
            _ => new SubjectCatalogProvider(contentRootPath));
        // terms/privacy markdown; throws at startup on missing/blank documents.
        services.AddSingleton<ILegalTextProvider>(
            _ => new LegalTextProvider(contentRootPath));
        // depends on the magic provider (validates Gauntlet magics +
        // prize magicId refs) and IOptions<GauntletConfig> (validates league bounds).
        services.AddSingleton<IGauntletContentProvider>(sp =>
            new GauntletContentProvider(
                contentRootPath,
                sp.GetRequiredService<IMagicDefinitionProvider>(),
                sp.GetRequiredService<IOptions<GauntletConfig>>(),
                sp.GetRequiredService<IGearDefinitionProvider>()));
        // token-shop catalogue. Depends on the unit/legion/gear def providers
        // for payloadId referential validation; throws at startup on a bad catalogue.
        services.AddSingleton<IGauntletShopProvider>(sp =>
            new GauntletShopProvider(
                contentRootPath,
                sp.GetRequiredService<IUnitDefinitionProvider>(),
                sp.GetRequiredService<ILegionDefinitionProvider>(),
                sp.GetRequiredService<IGearDefinitionProvider>()));

        // Leaderboard infrastructure — singleton because PeriodKeyResolver is stateless + validates config at ctor
        services.AddSingleton<IPeriodKeyResolver, PeriodKeyResolver>();

        // Application services
        services.AddScoped<IClassService, ClassService>();
        services.AddScoped<ICheckInService, CheckInService>();   // System 29 S1 — login + refresh day tracking
        services.AddScoped<IDailyChestService, DailyChestService>();   // System 29 S2 — the daily chest
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IBetaKeyService, BetaKeyService>();
        services.AddScoped<IAdminService, AdminService>();
        services.AddScoped<IEnergyService, EnergyService>();
        services.AddScoped<IPlayerService, PlayerService>();
        services.AddScoped<IGemService, GemService>();
        services.AddScoped<IStatService, StatService>();
        services.AddScoped<IQuestService, QuestService>();
        services.AddScoped<IRaidService, RaidService>();
        services.AddScoped<ICampaignBossService, CampaignBossService>();
        services.AddScoped<IRaidCatalogueService, RaidCatalogueService>();
        services.AddScoped<IItemService, ItemService>();
        services.AddScoped<IConsumableService, ConsumableService>();   // D-008/D-013 gem instant refills
        services.AddScoped<ICraftingService, CraftingService>();       // System 26 crafting (D-018)
        services.AddScoped<IMarketService, MarketService>();            // System 27 player market
        services.AddScoped<IEquipmentService, EquipmentService>();
        services.AddScoped<IMagicService, MagicService>();
        services.AddScoped<ILegionService, LegionService>();
        services.AddScoped<ILeaderboardService, LeaderboardService>();
        services.AddScoped<IEmailNotificationService, EmailNotificationService>();
        services.AddScoped<IPinnacleService, PinnacleService>();
        services.AddScoped<ISocialService, SocialService>();
        services.AddScoped<IGuildService, GuildService>();
        services.AddScoped<IGuildEconomyService, GuildEconomyService>();
        services.AddScoped<IMasteryService, MasteryService>();
        services.AddScoped<IAchievementService, AchievementService>();
        services.AddScoped<ILegalService, LegalService>();
        services.AddScoped<IDevService, DevService>();

        // Gauntlet services
        services.AddScoped<IGauntletService, GauntletService>();
        services.AddScoped<IGauntletAdminService, GauntletAdminService>();

        // Gauntlet scoring / leaderboard read service
        services.AddScoped<IGauntletScoringService, GauntletScoringService>();

        // Gauntlet battalion read/assign + power
        services.AddScoped<IGauntletBattalionService, GauntletBattalionService>();

        // FluentValidation — scan Application assembly for all IValidator<T> implementations
        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>();

        return services;
    }
}
