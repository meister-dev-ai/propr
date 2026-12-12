// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

// The modes and uses are stored as text, so a value stays readable in the database and a new value does not renumber
// the stored rows. A check constraint refuses a value that this build does not write.
internal sealed class ClientAiModelUseEntityTypeConfiguration : IEntityTypeConfiguration<ClientAiModelUseRecord>
{
    public void Configure(EntityTypeBuilder<ClientAiModelUseRecord> builder)
    {
        builder.ToTable(
            "client_ai_model_uses",
            table => table.HasCheckConstraint("ck_client_ai_model_uses_use", "use IN ('chat', 'fix')"));
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(row => row.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(row => row.ConnectionId).HasColumnName("connection_id").IsRequired();
        builder.Property(row => row.ConfiguredModelId).HasColumnName("configured_model_id").IsRequired();
        builder.Property(row => row.Use)
            .HasColumnName("use")
            .HasMaxLength(16)
            .HasConversion(use => use == ClientAiModelUse.Fix ? "fix" : "chat", stored => stored == "fix" ? ClientAiModelUse.Fix : ClientAiModelUse.Chat)
            .IsRequired();
        builder.Property(row => row.IsDefault).HasColumnName("is_default").IsRequired();
        // The reasoning level by the provider's name, as on the logical models.
        builder.Property(row => row.ReasoningLevel).HasColumnName("reasoning_level").HasMaxLength(32);
        builder.Property(row => row.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(row => row.UpdatedByUserId).HasColumnName("updated_by_user_id");

        // A deleted client, connection or configured model drops its rows.
        builder.HasOne(row => row.Client)
            .WithMany()
            .HasForeignKey(row => row.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(row => row.Connection)
            .WithMany()
            .HasForeignKey(row => row.ConnectionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(row => row.ConfiguredModel)
            .WithMany()
            .HasForeignKey(row => row.ConfiguredModelId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(row => new { row.ClientId, row.ConfiguredModelId, row.Use })
            .IsUnique()
            .HasDatabaseName("ux_client_ai_model_uses_model");
        builder.HasIndex(row => new { row.ClientId, row.Use })
            .IsUnique()
            .HasFilter("is_default")
            .HasDatabaseName("ux_client_ai_model_uses_default");
        builder.HasIndex(row => row.ConnectionId).HasDatabaseName("ix_client_ai_model_uses_connection_id");
        builder.HasIndex(row => row.ConfiguredModelId).HasDatabaseName("ix_client_ai_model_uses_configured_model_id");
    }
}

internal sealed class ClientChatSettingsEntityTypeConfiguration : IEntityTypeConfiguration<ClientChatSettingsRecord>
{
    public void Configure(EntityTypeBuilder<ClientChatSettingsRecord> builder)
    {
        builder.ToTable(
            "client_chat_settings",
            table =>
            {
                table.HasCheckConstraint("ck_client_chat_settings_scm_scope_mode", "scm_scope_mode IN ('all', 'selected')");
                table.HasCheckConstraint(
                    "ck_client_chat_settings_procursor_source_mode",
                    "procursor_source_mode IN ('all', 'selected', 'none')");
            });
        builder.HasKey(row => row.ClientId);
        builder.Property(row => row.ClientId).HasColumnName("client_id").ValueGeneratedNever();
        builder.Property(row => row.ScmScopeMode)
            .HasColumnName("scm_scope_mode")
            .HasMaxLength(16)
            .HasConversion(
                mode => mode == ChatScmScopeMode.Selected ? "selected" : "all",
                stored => stored == "selected" ? ChatScmScopeMode.Selected : ChatScmScopeMode.All)
            .IsRequired();
        builder.Property(row => row.ProCursorSourceMode)
            .HasColumnName("procursor_source_mode")
            .HasMaxLength(16)
            .HasConversion(mode => ToStoredSourceMode(mode), stored => FromStoredSourceMode(stored))
            .IsRequired();
        builder.Property(row => row.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(row => row.UpdatedByUserId).HasColumnName("updated_by_user_id");

        builder.HasOne(row => row.Client)
            .WithOne()
            .HasForeignKey<ClientChatSettingsRecord>(row => row.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    private static string ToStoredSourceMode(ChatProCursorSourceMode mode) => mode switch
    {
        ChatProCursorSourceMode.Selected => "selected",
        ChatProCursorSourceMode.None => "none",
        _ => "all",
    };

    private static ChatProCursorSourceMode FromStoredSourceMode(string stored) => stored switch
    {
        "selected" => ChatProCursorSourceMode.Selected,
        "none" => ChatProCursorSourceMode.None,
        _ => ChatProCursorSourceMode.All,
    };
}

internal sealed class ClientChatScopeEntryEntityTypeConfiguration : IEntityTypeConfiguration<ClientChatScopeEntryRecord>
{
    public void Configure(EntityTypeBuilder<ClientChatScopeEntryRecord> builder)
    {
        builder.ToTable(
            "client_chat_scope_entries",
            table => table.HasCheckConstraint(
                "ck_client_chat_scope_entries_kind",
                "(kind = 'scm_scope' AND scm_scope_id IS NOT NULL AND procursor_source_id IS NULL AND repository_id IS NULL)"
                + " OR (kind = 'repository' AND scm_scope_id IS NOT NULL AND procursor_source_id IS NULL"
                + " AND provider_scope_path IS NOT NULL AND provider_project_key IS NOT NULL AND repository_id IS NOT NULL"
                + " AND display_path IS NOT NULL)"
                + " OR (kind = 'procursor_source' AND procursor_source_id IS NOT NULL AND scm_scope_id IS NULL AND repository_id IS NULL)"));
        builder.HasKey(entry => entry.Id);
        builder.Property(entry => entry.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(entry => entry.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(entry => entry.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
        builder.Property(entry => entry.ScmScopeId).HasColumnName("scm_scope_id");
        builder.Property(entry => entry.ProCursorSourceId).HasColumnName("procursor_source_id");
        // The lengths are those of the pull request index sources, from which a repository entry is taken.
        builder.Property(entry => entry.ProviderScopePath).HasColumnName("provider_scope_path").HasMaxLength(512);
        builder.Property(entry => entry.ProviderProjectKey).HasColumnName("provider_project_key").HasMaxLength(512);
        builder.Property(entry => entry.RepositoryId).HasColumnName("repository_id").HasMaxLength(256);
        builder.Property(entry => entry.DisplayPath).HasColumnName("display_path").HasMaxLength(512);
        builder.Property(entry => entry.CreatedAt).HasColumnName("created_at").IsRequired();

        // A deleted client, SCM scope or ProCursor source drops its entries.
        builder.HasOne(entry => entry.Client)
            .WithMany()
            .HasForeignKey(entry => entry.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(entry => entry.ScmScope)
            .WithMany()
            .HasForeignKey(entry => entry.ScmScopeId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<ProCursorKnowledgeSource>(entry => entry.ProCursorSource)
            .WithMany()
            .HasForeignKey(entry => entry.ProCursorSourceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entry => new { entry.ClientId, entry.ScmScopeId })
            .IsUnique()
            .HasFilter("kind = 'scm_scope'")
            .HasDatabaseName("ux_client_chat_scope_entries_scm_scope");
        builder.HasIndex(entry => new { entry.ClientId, entry.ScmScopeId, entry.ProviderScopePath, entry.ProviderProjectKey, entry.RepositoryId })
            .IsUnique()
            .HasFilter("kind = 'repository'")
            .HasDatabaseName("ux_client_chat_scope_entries_repository");
        builder.HasIndex(entry => new { entry.ClientId, entry.ProCursorSourceId })
            .IsUnique()
            .HasFilter("kind = 'procursor_source'")
            .HasDatabaseName("ux_client_chat_scope_entries_procursor_source");
        builder.HasIndex(entry => entry.ScmScopeId).HasDatabaseName("ix_client_chat_scope_entries_scm_scope_id");
        builder.HasIndex(entry => entry.ProCursorSourceId).HasDatabaseName("ix_client_chat_scope_entries_procursor_source_id");
    }
}
