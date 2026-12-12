// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     Carries the full execution trace for one pass of one unit of work: an attempt of a
///     <see cref="ReviewJob" />, one thread a <see cref="ThreadPassJob" /> evaluated, or one question a
///     <see cref="MentionReplyJob" /> answered.
/// </summary>
/// <remarks>
///     <para>
///         Exactly one owner is set. One record shape for every kind of job means one place that moves tokens
///         onto the owning row, and one place a reader has to be added rather than a second table, a second
///         search index and a second viewer. Closing a record is what moves its tokens, so a unit of work
///         without one spends unmetered.
///     </para>
///     <para>
///         Being stored is not the same as being visible. Review-owned and thread-pass-owned records have read
///         paths; mention-owned records are written and propagate their spend, but no reader selects on
///         <see cref="MentionReplyJobId" /> yet, so they do not appear in the trace viewer.
///     </para>
/// </remarks>
public sealed class ReviewJobProtocol
{
    /// <summary>Unique identifier for this protocol record.</summary>
    public Guid Id { get; init; }

    /// <summary>The review job this protocol belongs to, or <see langword="null" /> when another unit of work owns it.</summary>
    public Guid? JobId { get; init; }

    /// <summary>The thread pass this protocol belongs to, or <see langword="null" /> when another unit of work owns it.</summary>
    public Guid? ThreadPassJobId { get; init; }

    /// <summary>The mention answer this protocol belongs to, or <see langword="null" /> when another unit of work owns it.</summary>
    public Guid? MentionReplyJobId { get; init; }

    /// <summary>Attempt ordinal (1-based). Always 1 for the initial attempt.</summary>
    public int AttemptNumber { get; init; }

    /// <summary>
    ///     Human-readable label for this protocol pass (e.g. file path or "synthesis").
    ///     <see langword="null" /> for legacy records.
    /// </summary>
    public string? Label { get; set; }

    /// <summary>
    ///     The file result this protocol pass belongs to.
    ///     <see langword="null" /> for legacy protocols or synthesis-only passes.
    /// </summary>
    public Guid? FileResultId { get; set; }

    /// <summary>When the protocol was opened (just before the AI review started).</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>When the protocol was closed. <see langword="null" /> while the job is still running.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary><c>"completed"</c>, <c>"failed"</c>, or <c>"cancelled"</c>. <see langword="null" /> while running.</summary>
    public string? Outcome { get; set; }

    /// <summary>
    ///     Sum of input tokens across all <see cref="ProtocolEventKind.AiCall" /> events. <see langword="null" /> when
    ///     unavailable.
    /// </summary>
    public long? TotalInputTokens { get; set; }

    /// <summary>
    ///     Sum of output tokens across all <see cref="ProtocolEventKind.AiCall" /> events. <see langword="null" /> when
    ///     unavailable.
    /// </summary>
    public long? TotalOutputTokens { get; set; }

    /// <summary>
    ///     Sum of cached input tokens across AI calls where the provider exposed cache usage.
    ///     <see langword="null" /> when cache usage was never observable for this protocol pass.
    /// </summary>
    public long? TotalCachedInputTokens { get; set; }

    /// <summary>Sum of cache-write tokens across AI calls in this protocol pass. <see langword="null" /> when never observed.</summary>
    public long? TotalCacheWriteTokens { get; set; }

    /// <summary>Sum of reasoning tokens across AI calls in this protocol pass. <see langword="null" /> when never observed.</summary>
    public long? TotalReasoningTokens { get; set; }

    /// <summary>Cache observability roll-up for this protocol pass.</summary>
    public CacheObservabilityStatus CacheObservability { get; set; } = CacheObservabilityStatus.Unknown;

    /// <summary>Number of agentic loop iterations completed.</summary>
    public int? IterationCount { get; set; }

    /// <summary>Total number of tool invocations made during the loop.</summary>
    public int? ToolCallCount { get; set; }

    /// <summary>Final aggregated confidence score (0–100). <see langword="null" /> when not evaluated.</summary>
    public int? FinalConfidence { get; set; }

    /// <summary>
    ///     The AI connection category (effort tier) used for this protocol pass.
    ///     <see langword="null" /> for legacy records created before per-tier tracking was introduced.
    /// </summary>
    public AiConnectionModelCategory? AiConnectionCategory { get; set; }

    /// <summary>
    ///     The effective AI model deployment name used for this protocol pass (e.g. "gpt-4o").
    ///     <see langword="null" /> for legacy records.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    ///     The name of the logical model that resolved this pass's runtime, captured at the time of the call.
    ///     <see langword="null" /> when the pass ran on a raw connection+model or the call is not logical-model backed
    ///     (e.g. posting, or legacy records). Denormalized on purpose: a logical model can later be renamed or
    ///     re-pointed, and historical usage statistics must reflect the role as it was when the tokens were spent.
    /// </summary>
    public string? LogicalModelName { get; set; }

    /// <summary>
    ///     The kind of review pass this protocol represents — the <c>ReviewPassKind</c> name
    ///     (e.g. <c>"Baseline"</c>, <c>"MultiPassUnion"</c>). <see langword="null" /> for legacy
    ///     records and passes with no meaningful kind (e.g. synthesis, which the UI derives from <see cref="Label" />).
    /// </summary>
    public string? PassKind { get; set; }

    /// <summary>
    ///     Human-readable reason this pass ran (e.g. "high-risk file — re-reviewed in depth").
    ///     <see langword="null" /> for the baseline pass and legacy records.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>Chronological list of individual steps recorded during the review loop.</summary>
    public ICollection<ProtocolEvent> Events { get; } = [];
}
