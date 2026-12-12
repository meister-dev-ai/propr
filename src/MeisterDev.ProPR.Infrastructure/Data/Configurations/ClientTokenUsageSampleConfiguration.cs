// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class ClientTokenUsageSampleConfiguration : IEntityTypeConfiguration<ClientTokenUsageSample>
{
    public void Configure(EntityTypeBuilder<ClientTokenUsageSample> builder)
    {
        builder.ToTable("client_token_usage_samples");

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).HasColumnName("id").ValueGeneratedNever();

        builder.Property(s => s.ClientId)
            .HasColumnName("client_id")
            .IsRequired();

        builder.Property(s => s.ModelId)
            .HasColumnName("model_id")
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(s => s.LogicalModelName)
            .HasColumnName("logical_model_name")
            .HasMaxLength(256)
            .IsRequired()
            .HasDefaultValue(string.Empty);

        builder.Property(s => s.ProviderKind)
            .HasColumnName("provider_kind")
            .HasMaxLength(64)
            .IsRequired()
            .HasDefaultValue(string.Empty);

        builder.Property(s => s.Date)
            .HasColumnName("date")
            .IsRequired();

        builder.Property(s => s.InputTokens)
            .HasColumnName("input_tokens")
            .IsRequired();

        builder.Property(s => s.OutputTokens)
            .HasColumnName("output_tokens")
            .IsRequired();

        builder.Property(s => s.CachedInputTokens)
            .HasColumnName("cached_input_tokens")
            .IsRequired()
            .HasDefaultValue(0L);

        builder.Property(s => s.CacheWriteTokens)
            .HasColumnName("cache_write_tokens")
            .IsRequired()
            .HasDefaultValue(0L);

        builder.Property(s => s.ReasoningTokens)
            .HasColumnName("reasoning_tokens")
            .IsRequired()
            .HasDefaultValue(0L);

        builder.Property(s => s.EstimatedCostUsd)
            .HasColumnName("estimated_cost_usd")
            .HasPrecision(18, 6);

        builder.Property(s => s.CostIsApproximate)
            .HasColumnName("cost_is_approximate")
            .IsRequired()
            .HasDefaultValue(false);

        // Unique index on (client_id, model_id, logical_model_name, provider_kind, date) — enables the PostgreSQL
        // upsert via ON CONFLICT. logical_model_name and provider_kind are non-null (empty when unattributed) so
        // the conflict target matches every row.
        builder.HasIndex(s => new { s.ClientId, s.ModelId, s.LogicalModelName, s.ProviderKind, s.Date })
            .IsUnique()
            .HasDatabaseName("ix_client_token_usage_samples_unique");

        builder.HasOne<ClientRecord>()
            .WithMany()
            .HasForeignKey(s => s.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
