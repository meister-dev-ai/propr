// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class ReviewJobProtocolConfiguration : IEntityTypeConfiguration<ReviewJobProtocol>
{
    public void Configure(EntityTypeBuilder<ReviewJobProtocol> builder)
    {
        builder.ToTable("review_job_protocols");

        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();

        builder.Property(p => p.JobId).HasColumnName("job_id").IsRequired(false);
        builder.Property(p => p.ThreadPassJobId).HasColumnName("thread_pass_job_id").IsRequired(false);
        builder.Property(p => p.MentionReplyJobId).HasColumnName("mention_reply_job_id").IsRequired(false);
        builder.Property(p => p.AttemptNumber).HasColumnName("attempt_number").IsRequired();
        builder.Property(p => p.Label).HasColumnName("label").HasMaxLength(2048).IsRequired(false);
        builder.Property(p => p.FileResultId).HasColumnName("file_result_id").IsRequired(false);
        builder.Property(p => p.StartedAt).HasColumnName("started_at").IsRequired();
        builder.Property(p => p.CompletedAt).HasColumnName("completed_at").IsRequired(false);
        builder.Property(p => p.Outcome).HasColumnName("outcome").HasMaxLength(32).IsRequired(false);
        builder.Property(p => p.TotalInputTokens).HasColumnName("total_input_tokens").IsRequired(false);
        builder.Property(p => p.TotalOutputTokens).HasColumnName("total_output_tokens").IsRequired(false);
        builder.Property(p => p.TotalCachedInputTokens).HasColumnName("total_cached_input_tokens").IsRequired(false);
        builder.Property(p => p.TotalCacheWriteTokens).HasColumnName("total_cache_write_tokens").IsRequired(false);
        builder.Property(p => p.TotalReasoningTokens).HasColumnName("total_reasoning_tokens").IsRequired(false);
        builder.Property(p => p.CacheObservability)
            .HasColumnName("cache_observability")
            .HasConversion<short>()
            .IsRequired();
        builder.Property(p => p.IterationCount).HasColumnName("iteration_count").IsRequired(false);
        builder.Property(p => p.ToolCallCount).HasColumnName("tool_call_count").IsRequired(false);
        builder.Property(p => p.FinalConfidence).HasColumnName("final_confidence").IsRequired(false);

        builder.Property(p => p.AiConnectionCategory)
            .HasColumnName("ai_connection_category")
            .HasConversion<short?>()
            .IsRequired(false);

        builder.Property(p => p.ModelId)
            .HasColumnName("model_id")
            .HasMaxLength(256)
            .IsRequired(false);

        builder.Property(p => p.LogicalModelName)
            .HasColumnName("logical_model_name")
            .HasMaxLength(256)
            .IsRequired(false);

        builder.Property(p => p.PassKind)
            .HasColumnName("pass_kind")
            .HasMaxLength(64)
            .IsRequired(false);

        builder.Property(p => p.Reason)
            .HasColumnName("reason")
            .HasMaxLength(512)
            .IsRequired(false);

        builder.HasMany(p => p.Events)
            .WithOne()
            .HasForeignKey(e => e.ProtocolId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<ReviewFileResult>()
            .WithMany()
            .HasForeignKey(p => p.FileResultId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne<ThreadPassJob>()
            .WithMany()
            .HasForeignKey(p => p.ThreadPassJobId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<MentionReplyJob>()
            .WithMany()
            .HasForeignKey(p => p.MentionReplyJobId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(p => p.JobId).HasDatabaseName("ix_review_job_protocols_job_id");
        builder.HasIndex(p => p.ThreadPassJobId).HasDatabaseName("ix_review_job_protocols_thread_pass_job_id");
        builder.HasIndex(p => p.MentionReplyJobId).HasDatabaseName("ix_review_job_protocols_mention_reply_job_id");
        builder.HasIndex(p => p.FileResultId).HasDatabaseName("ix_review_job_protocols_file_result_id");

        // Exactly one owner, enforced where it cannot be worked around: a trace row with no owner is
        // unreachable from any read path, and one with two would be counted against two units of work.
        // Counting the non-null owners is what lets a third kind of job join without the rule being
        // rewritten as a widening chain of pairwise exclusions.
        builder.ToTable(table => table.HasCheckConstraint(
            "ck_review_job_protocols_single_owner",
            "(job_id IS NOT NULL)::int + (thread_pass_job_id IS NOT NULL)::int + (mention_reply_job_id IS NOT NULL)::int = 1"));
    }
}
