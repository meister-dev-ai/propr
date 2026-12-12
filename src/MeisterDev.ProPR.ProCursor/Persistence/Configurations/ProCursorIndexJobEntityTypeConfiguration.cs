// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.ProCursor.Persistence.Configurations;

internal sealed class ProCursorIndexJobEntityTypeConfiguration : IEntityTypeConfiguration<ProCursorIndexJob>
{
    public void Configure(EntityTypeBuilder<ProCursorIndexJob> builder)
    {
        builder.ToTable("procursor_index_jobs");

        builder.HasKey(job => job.Id);
        builder.Property(job => job.Id).HasColumnName("id").ValueGeneratedNever();

        builder.Property(job => job.KnowledgeSourceId)
            .HasColumnName("knowledge_source_id")
            .IsRequired();

        builder.Property(job => job.TrackedBranchId)
            .HasColumnName("tracked_branch_id")
            .IsRequired();

        builder.Property(job => job.RequestedCommitSha)
            .HasColumnName("requested_commit_sha")
            .HasMaxLength(64)
            .IsRequired(false);

        builder.Property(job => job.JobKind)
            .HasColumnName("job_kind")
            .HasMaxLength(64)
            .IsRequired();

        // The status and the attempt count identify one claim of the job. As concurrency tokens they make every
        // update of a tracked job conditional on that claim, so a service cannot claim a job that another service
        // claimed after it was read, and cannot record the end of a job that was cancelled or recovered meanwhile.
        builder.Property(job => job.Status)
            .HasColumnName("status")
            .HasConversion<short>()
            .IsConcurrencyToken()
            .IsRequired();

        builder.Property(job => job.DedupKey)
            .HasColumnName("dedup_key")
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(job => job.AttemptCount)
            .HasColumnName("attempt_count")
            .HasDefaultValue(0)
            .IsConcurrencyToken()
            .IsRequired();

        builder.Property(job => job.QueuedAt)
            .HasColumnName("queued_at")
            .IsRequired();

        builder.Property(job => job.StartedAt)
            .HasColumnName("started_at")
            .IsRequired(false);

        builder.Property(job => job.CompletedAt)
            .HasColumnName("completed_at")
            .IsRequired(false);

        builder.Property(job => job.FailureReason)
            .HasColumnName("failure_reason")
            .HasColumnType("text")
            .IsRequired(false);

        builder.Property(job => job.LeaseExpiresAt)
            .HasColumnName("lease_expires_at")
            .IsRequired(false);

        builder.HasIndex(job => new { job.TrackedBranchId, job.DedupKey })
            .HasDatabaseName("ix_procursor_index_jobs_branch_dedup");

        builder.HasIndex(job => new { job.Status, job.QueuedAt })
            .HasDatabaseName("ix_procursor_index_jobs_status_queued_at");
    }
}
