using Learnexia.Modules.Ai.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Learnexia.Modules.Ai.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF configuration for <see cref="AiBatchJobItem"/> (ai.AiBatchJobItems).
/// Partial UNIQUE (IdempotencyKey) WHERE Status = 0 guarantees one in-flight item per key across runs.
/// </summary>
public class AiBatchJobItemConfig : IEntityTypeConfiguration<AiBatchJobItem>
{
    public void Configure(EntityTypeBuilder<AiBatchJobItem> builder)
    {
        builder.ToTable("AiBatchJobItems", "ai");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedOnAdd();

        builder.HasOne(x => x.Job)
            .WithMany(j => j.Items)
            .HasForeignKey(x => x.JobId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(x => x.CustomId).IsRequired().HasMaxLength(64);
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(128);
        builder.Property(x => x.ItemKind).HasConversion<short>().IsRequired();
        builder.Property(x => x.PayloadJson).IsRequired().HasColumnType("jsonb");
        builder.Property(x => x.Status).HasConversion<short>().IsRequired();
        builder.Property(x => x.ResultRef).HasMaxLength(64);
        builder.Property(x => x.ErrorCode).HasMaxLength(64);
        builder.Property(x => x.ProcessedAtUtc).HasColumnType("timestamptz");

        builder.HasIndex(x => new { x.JobId, x.CustomId })
            .IsUnique()
            .HasDatabaseName("UX_AiBatchJobItems_JobId_CustomId");

        builder.HasIndex(x => x.IdempotencyKey, "UX_AiBatchJobItems_IdempotencyKey_InFlight")
            .IsUnique()
            .HasFilter("\"Status\" = 0")
            .HasDatabaseName("UX_AiBatchJobItems_IdempotencyKey_InFlight");

        builder.HasIndex(x => x.IdempotencyKey, "IX_AiBatchJobItems_IdempotencyKey")
            .HasDatabaseName("IX_AiBatchJobItems_IdempotencyKey");
    }
}
