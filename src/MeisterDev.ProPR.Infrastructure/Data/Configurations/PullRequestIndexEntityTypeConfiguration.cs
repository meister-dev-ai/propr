// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestIndexClientEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestIndexClientRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestIndexClientRecord> builder)
    {
        builder.ToTable("pull_request_index_clients");
        builder.HasKey(client => client.ClientId);
        builder.Property(client => client.ClientId).HasColumnName("client_id").ValueGeneratedNever();
        builder.Property(client => client.SourcesRefreshedAt).HasColumnName("sources_refreshed_at");
        builder.Property(client => client.NextSourcesRefreshAt).HasColumnName("next_sources_refresh_at").IsRequired();
        builder.Property(client => client.ForcedAt).HasColumnName("forced_at");
        builder.Property(client => client.LeaseOwner).HasColumnName("lease_owner");
        builder.Property(client => client.LeaseUntil).HasColumnName("lease_until");
        builder.Property(client => client.LastFailure).HasColumnName("last_failure").HasMaxLength(1024);

        builder.HasOne(client => client.Client)
            .WithMany()
            .HasForeignKey(client => client.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PullRequestIndexSourceEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestIndexSourceRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestIndexSourceRecord> builder)
    {
        builder.ToTable("pull_request_index_sources");
        builder.HasKey(source => source.Id);
        builder.Property(source => source.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(source => source.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(source => source.ConnectionId).HasColumnName("connection_id").IsRequired();
        builder.Property(source => source.Provider).HasColumnName("provider").HasConversion<int>().IsRequired();
        builder.Property(source => source.HostBaseUrl).HasColumnName("host_base_url").HasMaxLength(512).IsRequired();
        builder.Property(source => source.ProviderScopePath).HasColumnName("provider_scope_path").HasMaxLength(512).IsRequired();
        builder.Property(source => source.ProviderProjectKey).HasColumnName("provider_project_key").HasMaxLength(512).IsRequired();
        builder.Property(source => source.RepositoryId).HasColumnName("repository_id").HasMaxLength(256).IsRequired();
        // A repository scope names its owner with every path segment before the repository, so the owner takes the
        // length of a scope path.
        builder.Property(source => source.RepositoryOwner).HasColumnName("repository_owner").HasMaxLength(512).IsRequired();
        builder.Property(source => source.RepositoryPath).HasColumnName("repository_path").HasMaxLength(512).IsRequired();
        builder.Property(source => source.RepositoryName).HasColumnName("repository_name").HasMaxLength(256).IsRequired();
        builder.Property(source => source.OwnerDisplayName).HasColumnName("owner_display_name").HasMaxLength(512).IsRequired();
        builder.Property(source => source.DisplayPath).HasColumnName("display_path").HasMaxLength(512).IsRequired();
        builder.Property(source => source.Watermark).HasColumnName("watermark");
        builder.Property(source => source.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(source => source.RefreshedAt).HasColumnName("refreshed_at");
        builder.Property(source => source.NextRefreshAt).HasColumnName("next_refresh_at").IsRequired();
        builder.Property(source => source.LeaseOwner).HasColumnName("lease_owner");
        builder.Property(source => source.LeaseUntil).HasColumnName("lease_until");
        builder.Property(source => source.LastFailure).HasColumnName("last_failure").HasMaxLength(1024);
        builder.Property(source => source.DetailsFailure).HasColumnName("details_failure").HasMaxLength(1024);
        builder.Property(source => source.ThrottledUntil).HasColumnName("throttled_until");
        // A source stored before the scopes were recorded has none and covers no review until the next enumeration
        // finds its repository.
        builder.Property(source => source.ScopeIds)
            .HasColumnName("scope_ids")
            .HasColumnType("uuid[]")
            .HasDefaultValueSql("'{}'::uuid[]")
            .IsRequired();

        builder.HasOne(source => source.Client)
            .WithMany()
            .HasForeignKey(source => source.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(source => source.Connection)
            .WithMany()
            .HasForeignKey(source => source.ConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(source => new
            {
                source.ClientId,
                source.Provider,
                source.HostBaseUrl,
                source.ProviderScopePath,
                source.ProviderProjectKey,
                source.RepositoryId,
            })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_index_sources_repository");
        builder.HasIndex(source => source.ConnectionId).HasDatabaseName("ix_pull_request_index_sources_connection_id");
    }
}

internal sealed class PullRequestIndexEntryEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestIndexEntryRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestIndexEntryRecord> builder)
    {
        builder.ToTable("pull_request_index_entries");
        builder.HasKey(entry => new { entry.SourceId, entry.Number });
        builder.Property(entry => entry.SourceId).HasColumnName("source_id").IsRequired();
        builder.Property(entry => entry.Number).HasColumnName("number").IsRequired();
        builder.Property(entry => entry.ExternalId).HasColumnName("external_id").HasMaxLength(256).IsRequired();
        builder.Property(entry => entry.Title).HasColumnName("title").HasMaxLength(1024).IsRequired();
        builder.Property(entry => entry.State).HasColumnName("state").HasConversion<int>().IsRequired();
        builder.Property(entry => entry.AuthorLogin).HasColumnName("author_login").HasMaxLength(256);
        builder.Property(entry => entry.AuthorName).HasColumnName("author_name").HasMaxLength(256);
        builder.Property(entry => entry.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(entry => entry.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(entry => entry.ClosedAt).HasColumnName("closed_at");
        builder.Property(entry => entry.SourceBranch).HasColumnName("source_branch").HasMaxLength(512);
        builder.Property(entry => entry.TargetBranch).HasColumnName("target_branch").HasMaxLength(512);
        builder.Property(entry => entry.HeadSha).HasColumnName("head_sha").HasMaxLength(128);
        builder.Property(entry => entry.ProviderRevisionId).HasColumnName("provider_revision_id").HasMaxLength(128);
        builder.Property(entry => entry.WebUrl).HasColumnName("web_url").HasMaxLength(1024);
        builder.Property(entry => entry.BuildStatus).HasColumnName("build_status").HasConversion<int>().IsRequired();
        builder.Property(entry => entry.ReviewersFromList).HasColumnName("reviewers_from_list").IsRequired();
        builder.Property(entry => entry.Reviewers).HasColumnName("reviewers").HasColumnType("jsonb").IsRequired();
        builder.Property(entry => entry.VoteSummary).HasColumnName("vote_summary").HasConversion<int>().IsRequired();
        builder.Property(entry => entry.DetailsAt).HasColumnName("details_at");
        builder.Property(entry => entry.DetailsHeadSha).HasColumnName("details_head_sha").HasMaxLength(128);
        builder.Property(entry => entry.DetailsUpdatedAt).HasColumnName("details_updated_at");
        builder.Property(entry => entry.DetailsAttemptedAt).HasColumnName("details_attempted_at");
        builder.Property(entry => entry.HeadSeenAt).HasColumnName("head_seen_at");

        // Only Azure DevOps pull requests have area paths and teams; the columns stay null for the other providers and
        // until the first read of the linked work items.
        builder.Property(entry => entry.AreaPaths).HasColumnName("area_paths").HasColumnType("text[]");
        builder.Property(entry => entry.Teams).HasColumnName("teams").HasColumnType("jsonb");
        builder.Property(entry => entry.ClassifiedAt).HasColumnName("classified_at");
        builder.Property(entry => entry.ClassifiedHeadSha).HasColumnName("classified_head_sha").HasMaxLength(128);
        builder.Property(entry => entry.ClassifiedUpdatedAt).HasColumnName("classified_updated_at");
        builder.Property(entry => entry.ClassificationAttemptedAt).HasColumnName("classification_attempted_at");

        builder.HasOne(entry => entry.Source)
            .WithMany(source => source.Entries)
            .HasForeignKey(entry => entry.SourceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entry => new { entry.SourceId, entry.State }).HasDatabaseName("ix_pull_request_index_entries_source_state");
        builder.HasIndex(entry => entry.UpdatedAt).HasDatabaseName("ix_pull_request_index_entries_updated_at");
    }
}

internal sealed class PullRequestListRepositoryEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestListRepositoryRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestListRepositoryRecord> builder)
    {
        builder.ToTable("pull_request_list_repositories");
        builder.HasKey(repository => repository.Id);
        builder.Property(repository => repository.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(repository => repository.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(repository => repository.ScopeId).HasColumnName("scope_id").IsRequired();

        // The lengths are those of the pull request index sources, which take these values.
        builder.Property(repository => repository.ProviderScopePath).HasColumnName("provider_scope_path").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.ProviderProjectKey).HasColumnName("provider_project_key").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.RepositoryId).HasColumnName("repository_id").HasMaxLength(256).IsRequired();
        builder.Property(repository => repository.RepositoryOwner).HasColumnName("repository_owner").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.RepositoryPath).HasColumnName("repository_path").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.RepositoryName).HasColumnName("repository_name").HasMaxLength(256).IsRequired();
        builder.Property(repository => repository.OwnerDisplayName).HasColumnName("owner_display_name").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.DisplayPath).HasColumnName("display_path").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.CreatedAt).HasColumnName("created_at").IsRequired();

        // A deleted client or scope drops its selection.
        builder.HasOne(repository => repository.Client)
            .WithMany()
            .HasForeignKey(repository => repository.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(repository => repository.Scope)
            .WithMany()
            .HasForeignKey(repository => repository.ScopeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(repository => new { repository.ScopeId, repository.ProviderProjectKey, repository.RepositoryId })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_list_repositories_scope_repository");
        builder.HasIndex(repository => repository.ClientId).HasDatabaseName("ix_pull_request_list_repositories_client_id");
    }
}
