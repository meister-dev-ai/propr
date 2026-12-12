// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class AiDefinitionEntityTypeConfiguration : IEntityTypeConfiguration<AiDefinitionRecord>
{
    public void Configure(EntityTypeBuilder<AiDefinitionRecord> builder)
    {
        builder.ToTable(
            "ai_definitions",
            table => table.HasCheckConstraint("ck_ai_definitions_kind", "kind IN ('instruction', 'skill', 'agent')"));
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(row => row.TenantId).HasColumnName("tenant_id").IsRequired();
        builder.Property(row => row.ClientId).HasColumnName("client_id");
        builder.Property(row => row.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        builder.Property(row => row.Name).HasColumnName("name").HasMaxLength(AiDefinitionRules.MaxNameLength).IsRequired();
        builder.Property(row => row.NormalizedName).HasColumnName("normalized_name").HasMaxLength(AiDefinitionRules.MaxNameLength).IsRequired();
        builder.Property(row => row.Enabled).HasColumnName("enabled").IsRequired();
        builder.Property(row => row.SortOrder).HasColumnName("sort_order").IsRequired();
        builder.Property(row => row.CurrentVersion).HasColumnName("current_version").IsRequired();
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(row => row.CreatedByUserId).HasColumnName("created_by_user_id");
        builder.Property(row => row.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(row => row.UpdatedByUserId).HasColumnName("updated_by_user_id");

        // A deleted tenant or client drops its definitions.
        builder.HasOne(row => row.Tenant)
            .WithMany()
            .HasForeignKey(row => row.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(row => row.Client)
            .WithMany()
            .HasForeignKey(row => row.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(row => new { row.TenantId, row.Kind, row.NormalizedName })
            .IsUnique()
            .HasFilter("client_id IS NULL")
            .HasDatabaseName("ux_ai_definitions_tenant_name");
        builder.HasIndex(row => new { row.ClientId, row.Kind, row.NormalizedName })
            .IsUnique()
            .HasFilter("client_id IS NOT NULL")
            .HasDatabaseName("ux_ai_definitions_client_name");
    }
}

internal sealed class AiDefinitionVersionEntityTypeConfiguration : IEntityTypeConfiguration<AiDefinitionVersionRecord>
{
    public void Configure(EntityTypeBuilder<AiDefinitionVersionRecord> builder)
    {
        builder.ToTable("ai_definition_versions");
        builder.HasKey(row => new { row.DefinitionId, row.Version });
        builder.Property(row => row.DefinitionId).HasColumnName("definition_id");
        builder.Property(row => row.Version).HasColumnName("version").ValueGeneratedNever();
        builder.Property(row => row.Name).HasColumnName("name").HasMaxLength(AiDefinitionRules.MaxNameLength).IsRequired();
        builder.Property(row => row.Description).HasColumnName("description").HasMaxLength(AiDefinitionRules.MaxDescriptionLength).IsRequired();
        builder.Property(row => row.Text).HasColumnName("text").IsRequired();
        builder.Property(row => row.SettingsJson).HasColumnName("settings_json").HasColumnType("jsonb").IsRequired();
        builder.Property(row => row.EstimatedTokens).HasColumnName("estimated_tokens").IsRequired();
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(row => row.CreatedByUserId).HasColumnName("created_by_user_id");

        builder.HasOne(row => row.Definition)
            .WithMany()
            .HasForeignKey(row => row.DefinitionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(row => row.Files)
            .WithOne()
            .HasForeignKey(file => new { file.DefinitionId, file.Version })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AiDefinitionFileEntityTypeConfiguration : IEntityTypeConfiguration<AiDefinitionFileRecord>
{
    public void Configure(EntityTypeBuilder<AiDefinitionFileRecord> builder)
    {
        builder.ToTable("ai_definition_files");
        builder.HasKey(row => new { row.DefinitionId, row.Version, row.Path });
        builder.Property(row => row.DefinitionId).HasColumnName("definition_id");
        builder.Property(row => row.Version).HasColumnName("version");
        builder.Property(row => row.Path).HasColumnName("path").HasMaxLength(AiDefinitionRules.MaxFilePathLength);
        builder.Property(row => row.Text).HasColumnName("text").IsRequired();
    }
}

internal sealed class ClientAiDefinitionExclusionEntityTypeConfiguration : IEntityTypeConfiguration<ClientAiDefinitionExclusionRecord>
{
    public void Configure(EntityTypeBuilder<ClientAiDefinitionExclusionRecord> builder)
    {
        builder.ToTable("client_ai_definition_exclusions");
        builder.HasKey(row => new { row.ClientId, row.DefinitionId });
        builder.Property(row => row.ClientId).HasColumnName("client_id");
        builder.Property(row => row.DefinitionId).HasColumnName("definition_id");
        builder.Property(row => row.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(row => row.CreatedByUserId).HasColumnName("created_by_user_id");

        builder.HasOne(row => row.Client)
            .WithMany()
            .HasForeignKey(row => row.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        // A client administrator can also switch off a built-in skill, which has no row in ai_definitions. The column has no
        // foreign key for that reason, and the store deletes the exclusions together with the definition.
        builder.HasIndex(row => row.DefinitionId).HasDatabaseName("ix_client_ai_definition_exclusions_definition_id");
    }
}
