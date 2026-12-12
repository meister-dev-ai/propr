// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestReviewMarkEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestReviewMarkRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestReviewMarkRecord> builder)
    {
        builder.ToTable("pull_request_review_marks");
        builder.HasKey(mark => mark.Id);
        builder.Property(mark => mark.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(mark => mark.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(mark => mark.ClientId).HasColumnName("client_id").IsRequired();
        builder.Property(mark => mark.Provider).HasColumnName("provider").HasConversion<int>().IsRequired();

        // The store writes the host and the repository without case, as the copies of the PR view do.
        builder.Property(mark => mark.HostBaseUrl).HasColumnName("host_base_url").HasMaxLength(512).IsRequired();
        builder.Property(mark => mark.RepositoryId).HasColumnName("repository_id").HasMaxLength(256).IsRequired();
        builder.Property(mark => mark.Number).HasColumnName("number").IsRequired();
        builder.Property(mark => mark.FilePath).HasColumnName("file_path").HasMaxLength(PullRequestViewCopyOptions.MaxFilePathLength).IsRequired();
        builder.Property(mark => mark.HeadSha).HasColumnName("head_sha").HasMaxLength(64).IsRequired();
        builder.Property(mark => mark.DiffVersion).HasColumnName("diff_version").HasMaxLength(64);
        builder.Property(mark => mark.MarkedAt).HasColumnName("marked_at").IsRequired();

        // The marks are personal data of the user in the client, so they go with the user and with the client. A tenant
        // deletion deletes its clients and the accounts that belong to it alone.
        builder.HasOne(mark => mark.User)
            .WithMany()
            .HasForeignKey(mark => mark.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(mark => mark.Client)
            .WithMany()
            .HasForeignKey(mark => mark.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(mark => new
            {
                mark.UserId,
                mark.ClientId,
                mark.Provider,
                mark.HostBaseUrl,
                mark.RepositoryId,
                mark.Number,
                mark.FilePath,
            })
            .IsUnique()
            .HasDatabaseName("ux_pull_request_review_marks_file");
        builder.HasIndex(mark => new { mark.ClientId, mark.Provider, mark.HostBaseUrl, mark.RepositoryId, mark.Number })
            .HasDatabaseName("ix_pull_request_review_marks_pull_request");
    }
}
