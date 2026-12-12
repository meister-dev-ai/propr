// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestReviewSuppressionConfiguration : IEntityTypeConfiguration<PullRequestReviewSuppressionRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestReviewSuppressionRecord> builder)
    {
        builder.ToTable("pull_request_review_suppressions");
        builder.HasKey(suppression => suppression.Id);
        builder.Property(suppression => suppression.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(suppression => suppression.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(suppression => suppression.ProviderScopePath).HasColumnName("provider_scope_path")
            .HasMaxLength(PullRequestReviewSuppressionKey.MaxProviderScopePathLength).IsRequired();
        builder.Property(suppression => suppression.ProviderProjectKey).HasColumnName("provider_project_key")
            .HasMaxLength(PullRequestReviewSuppressionKey.MaxProviderProjectKeyLength).IsRequired();
        builder.Property(suppression => suppression.RepositoryId).HasColumnName("repository_id")
            .HasMaxLength(PullRequestReviewSuppressionKey.MaxRepositoryIdLength).IsRequired();
        builder.Property(suppression => suppression.PullRequestId).HasColumnName("pull_request_id").IsRequired();
        builder.Property(suppression => suppression.HeadSha).HasColumnName("head_sha").HasMaxLength(128);
        builder.Property(suppression => suppression.SuppressedByUserId).HasColumnName("suppressed_by_user_id");
        builder.Property(suppression => suppression.SuppressedAt).HasColumnName("suppressed_at").IsRequired();

        builder.HasOne(suppression => suppression.Client)
            .WithMany()
            .HasForeignKey(suppression => suppression.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(suppression => new
            {
                suppression.ClientId,
                suppression.ProviderScopePath,
                suppression.ProviderProjectKey,
                suppression.RepositoryId,
                suppression.PullRequestId,
            })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_review_suppressions_pull_request");
    }
}
