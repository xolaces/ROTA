using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ROTA.Domain.Entities;

namespace ROTA.Infrastructure.Persistence.Configurations;

public class CampaignBossBattleConfiguration : IEntityTypeConfiguration<CampaignBossBattle>
{
    public void Configure(EntityTypeBuilder<CampaignBossBattle> builder)
    {
        builder.ToTable("campaign_boss_battles");

        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id)
            .HasColumnName("id")
            .HasDefaultValueSql("gen_random_uuid()");

        builder.Property(b => b.PlayerId)
            .HasColumnName("player_id")
            .IsRequired();

        builder.Property(b => b.QuestId)
            .HasColumnName("quest_id")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(b => b.Difficulty)
            .HasColumnName("difficulty")
            .IsRequired();

        builder.Property(b => b.SigilItemId)
            .HasColumnName("sigil_item_id")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(b => b.RaidDefinitionId)
            .HasColumnName("raid_definition_id")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(b => b.MaxHp)
            .HasColumnName("max_hp");

        builder.Property(b => b.CurrentHp)
            .HasColumnName("current_hp");

        builder.Property(b => b.HitCount)
            .HasColumnName("hit_count")
            .HasDefaultValue(0);

        builder.Property(b => b.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()");

        builder.Property(b => b.UpdatedAt)
            .HasColumnName("updated_at")
            .HasDefaultValueSql("NOW()");

        builder.Ignore(b => b.IsDefeated);

        // One waiting fight per player, boss and difficulty. Rows are deleted when the boss falls.
        builder.HasIndex(b => new { b.PlayerId, b.QuestId, b.Difficulty })
            .IsUnique()
            .HasDatabaseName("ix_campaign_boss_battles_unique");

        builder.HasOne<Player>()
            .WithMany()
            .HasForeignKey(b => b.PlayerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
