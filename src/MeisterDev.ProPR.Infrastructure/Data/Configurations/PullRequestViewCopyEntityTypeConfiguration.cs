// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestViewCopyEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestViewCopyRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestViewCopyRecord> builder)
    {
        builder.ToTable("pull_request_view_copies");
        builder.HasKey(copy => copy.Id);
        builder.Property(copy => copy.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(copy => copy.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(copy => copy.ConnectionId).HasColumnName("connection_id").IsRequired();
        builder.Property(copy => copy.Provider).HasColumnName("provider").HasConversion<int>().IsRequired();

        // The store writes the host and the repository without case, so the unique index compares them without case.
        builder.Property(copy => copy.HostBaseUrl).HasColumnName("host_base_url").HasMaxLength(512).IsRequired();
        builder.Property(copy => copy.RepositoryId).HasColumnName("repository_id").HasMaxLength(256).IsRequired();
        builder.Property(copy => copy.Number).HasColumnName("number").IsRequired();
        builder.Property(copy => copy.HeadSha).HasColumnName("head_sha").HasMaxLength(128);
        builder.Property(copy => copy.BaseSha).HasColumnName("base_sha").HasMaxLength(128);
        builder.Property(copy => copy.Iteration).HasColumnName("iteration");
        builder.Property(copy => copy.OverviewReadAt).HasColumnName("overview_read_at");
        builder.Property(copy => copy.ThreadsReadAt).HasColumnName("threads_read_at");
        builder.Property(copy => copy.ThreadCount).HasColumnName("thread_count");
        builder.Property(copy => copy.CommentCount).HasColumnName("comment_count");
        builder.Property(copy => copy.NewestActivityAt).HasColumnName("newest_activity_at");
        builder.Property(copy => copy.ThreadStamp).HasColumnName("thread_stamp").HasMaxLength(64);
        builder.Property(copy => copy.OverviewStamp).HasColumnName("overview_stamp").HasMaxLength(64);
        builder.Property(copy => copy.LastViewedAt).HasColumnName("last_viewed_at").IsRequired();
        builder.Property(copy => copy.ForcedAt).HasColumnName("forced_at");
        builder.Property(copy => copy.LeaseOwner).HasColumnName("lease_owner");
        builder.Property(copy => copy.LeaseUntil).HasColumnName("lease_until");
        builder.Property(copy => copy.CreatedAt).HasColumnName("created_at").IsRequired();

        builder.HasOne(copy => copy.Client)
            .WithMany()
            .HasForeignKey(copy => copy.ClientId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(copy => copy.Connection)
            .WithMany()
            .HasForeignKey(copy => copy.ConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(copy => new
            {
                copy.ClientId,
                copy.ConnectionId,
                copy.Provider,
                copy.HostBaseUrl,
                copy.RepositoryId,
                copy.Number,
            })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_view_copies_pull_request");
        builder.HasIndex(copy => copy.LastViewedAt).HasDatabaseName("ix_pull_request_view_copies_last_viewed_at");
        builder.HasIndex(copy => copy.ConnectionId).HasDatabaseName("ix_pull_request_view_copies_connection_id");
    }
}

internal sealed class PullRequestViewCopyPartEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestViewCopyPartRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestViewCopyPartRecord> builder)
    {
        builder.ToTable(
            "pull_request_view_copy_parts",
            table => table.HasCheckConstraint(
                "ck_pull_request_view_copy_parts_kind",
                "kind IN ('overview', 'threads', 'files', 'diff', 'revisions', 'readiness', 'commits', 'commit-files', 'commit-diff')"));
        builder.HasKey(part => part.Id);
        builder.Property(part => part.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(part => part.CopyId).HasColumnName("copy_id").IsRequired();
        builder.Property(part => part.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        builder.Property(part => part.RevisionKey).HasColumnName("revision_key").HasMaxLength(160).IsRequired();
        builder.Property(part => part.CompareTo).HasColumnName("compare_to").HasMaxLength(64).IsRequired();
        builder.Property(part => part.FilePath).HasColumnName("file_path").HasMaxLength(PullRequestViewCopyOptions.MaxFilePathLength).IsRequired();
        builder.Property(part => part.Content).HasColumnName("content");
        builder.Property(part => part.SizeBytes).HasColumnName("size_bytes").IsRequired();
        builder.Property(part => part.ReadAt).HasColumnName("read_at").IsRequired();

        builder.HasOne(part => part.Copy)
            .WithMany(copy => copy.Parts)
            .HasForeignKey(part => part.CopyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(part => new { part.CopyId, part.Kind, part.RevisionKey, part.CompareTo, part.FilePath })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_view_copy_parts_part");
    }
}
