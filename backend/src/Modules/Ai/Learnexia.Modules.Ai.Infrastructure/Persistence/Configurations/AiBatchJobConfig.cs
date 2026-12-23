using Learnexia.Modules.Ai.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Learnexia.Modules.Ai.Infrastructure.Persistence.Configurations;

/// <summary>EF configuration for <see cref="AiBatchJob"/> (ai.AiBatchJobs). xmin is the concurrency token.</summary>
public class AiBatchJobConfig : IEntityTypeConfiguration<AiBatchJob>
{
    public void Configure(EntityTypeBuilder<AiBatchJob> builder)
    {
        builder.ToTable("AiBatchJobs", "ai");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedOnAdd();

        builder.Property(x => x.JobKind).HasConversion<short>().IsRequired();
        builder.Property(x => x.Status).HasConversion<short>().IsRequired();
        builder.Property(x => x.Provider).IsRequired().HasMaxLength(32);
        builder.Property(x => x.ProviderBatchId).HasMaxLength(128);
        builder.Property(x => x.ModelId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.EstimatedCostUsd).HasColumnType("numeric(12,6)");
        builder.Property(x => x.ActualCostUsd).HasColumnType("numeric(12,6)");
        builder.Property(x => x.TriggerSource).IsRequired().HasMaxLength(16);
        builder.Property(x => x.ScopeJson).IsRequired().HasColumnType("jsonb");
        builder.Property(x => x.SubmittedAtUtc).HasColumnType("timestamptz");
        builder.Property(x => x.LastPolledAtUtc).HasColumnType("timestamptz");
        builder.Property(x => x.EndedAtUtc).HasColumnType("timestamptz");
        builder.Property(x => x.CompletedAtUtc).HasColumnType("timestamptz");
        builder.Property(x => x.LastErrorCode).HasMaxLength(64);
        builder.Property(x => x.CreatedAt).HasColumnType("timestamptz").IsRequired();

        // xmin concurrency token (same mapping as Billing FamilyEnergyAccount).
        builder.Property(x => x.Version)
            .IsRowVersion()
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate();

        builder.HasIndex(x => new { x.Status, x.LastPolledAtUtc })
            .HasDatabaseName("IX_AiBatchJobs_Status_LastPolledAtUtc");

        builder.HasIndex(x => x.ProviderBatchId)
            .IsUnique()
            .HasFilter("\"ProviderBatchId\" IS NOT NULL")
            .HasDatabaseName("UX_AiBatchJobs_ProviderBatchId");
    }
}
