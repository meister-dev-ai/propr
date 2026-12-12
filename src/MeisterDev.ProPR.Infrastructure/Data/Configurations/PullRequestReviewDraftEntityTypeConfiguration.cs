// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestReviewDraftEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestReviewDraftRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestReviewDraftRecord> builder)
    {
        builder.ToTable("pull_request_review_drafts");
        builder.HasKey(draft => draft.Id);
        builder.Property(draft => draft.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(draft => draft.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(draft => draft.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(draft => draft.Provider).HasColumnName("provider").HasConversion<int>().IsRequired();

        // The store writes the host and the repository without case, as the reviewed marks do.
        builder.Property(draft => draft.HostBaseUrl).HasColumnName("host_base_url").HasMaxLength(512).IsRequired();
        builder.Property(draft => draft.RepositoryId).HasColumnName("repository_id").HasMaxLength(256).IsRequired();
        builder.Property(draft => draft.Number).HasColumnName("number").IsRequired();
        builder.Property(draft => draft.State).HasColumnName("state").HasConversion<int>().IsRequired();
        builder.Property(draft => draft.ContentProtected).HasColumnName("content_protected").IsRequired();
        builder.Property(draft => draft.ClaimId).HasColumnName("claim_id");
        builder.Property(draft => draft.ClaimedAt).HasColumnName("claimed_at");
        builder.Property(draft => draft.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(draft => draft.UpdatedAt).HasColumnName("updated_at").IsRequired();

        // The drafts are personal data of the user in the client, so they go with the user and with the client.
        builder.HasOne(draft => draft.User)
            .WithMany()
            .HasForeignKey(draft => draft.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(draft => draft.Client)
            .WithMany()
            .HasForeignKey(draft => draft.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(draft => new
            {
                draft.UserId,
                draft.ClientId,
                draft.Provider,
                draft.HostBaseUrl,
                draft.RepositoryId,
                draft.Number,
                draft.CreatedAt,
            })
            .HasDatabaseName("ix_pull_request_review_drafts_review");
        builder.HasIndex(draft => new { draft.ClientId, draft.Provider, draft.HostBaseUrl, draft.RepositoryId, draft.Number })
            .HasDatabaseName("ix_pull_request_review_drafts_pull_request");
    }
}
