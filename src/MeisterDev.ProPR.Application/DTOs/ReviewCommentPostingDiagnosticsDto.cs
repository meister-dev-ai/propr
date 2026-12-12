// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.ObjectModel;

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>
///     Aggregate diagnostics captured while evaluating review findings for final PR comment posting.
/// </summary>
public sealed record ReviewCommentPostingDiagnosticsDto
{
    private static readonly IReadOnlyDictionary<string, int> EmptyReasonCounts =
        new ReadOnlyDictionary<string, int>(new Dictionary<string, int>());

    /// <summary>Total candidate findings evaluated for posting.</summary>
    public int CandidateCount { get; init; }

    /// <summary>Candidate findings that remained postable after duplicate suppression.</summary>
    public int PostedCount { get; init; }

    /// <summary>Candidate findings suppressed as duplicates or carried-forward artifacts.</summary>
    public int SuppressedCount { get; init; }

    /// <summary>
    ///     Number of comment threads whose creation was rejected by the provider during this posting pass.
    ///     A non-zero value alongside a non-empty <see cref="PostedComments" /> means the review published partially.
    /// </summary>
    public int FailedCount { get; init; }

    /// <summary>Per-thread creation failures captured during this posting pass, each carrying the provider error.</summary>
    public IReadOnlyList<ReviewCommentPostingFailure> PostingFailures { get; init; } = [];

    /// <summary>
    ///     Findings this pass withheld from the pull request, one entry each. A suppressed finding is still a
    ///     finding the review produced, so it is recorded rather than dropped, and the entry carries what it
    ///     matched and how closely so a suppression can be judged after the fact.
    /// </summary>
    public IReadOnlyList<ReviewCommentSuppressionRecord> SuppressedFindings { get; init; } = [];

    /// <summary>
    ///     The closest already-posted finding each candidate came to without being withheld, highest first and
    ///     capped. This is the evidence that a similarity threshold set too high leaves behind: the
    ///     suppressions alone can only ever show the line is too low.
    /// </summary>
    public IReadOnlyList<ReviewCommentSuppressionRecord> PostedFindingNearMisses { get; init; } = [];

    /// <summary>
    ///     Published findings with a file and a line that the provider could not attach to the diff as an inline
    ///     comment, and that the review summary lists in full.
    /// </summary>
    public int PlacedInSummaryCount { get; init; }

    /// <summary>Count of candidates skipped because they originated from carried-forward file results.</summary>
    public int CarriedForwardCandidatesSkipped { get; init; }

    /// <summary>Canonical suppression-reason counts keyed by reason code.</summary>
    public IReadOnlyDictionary<string, int> SuppressionReasons { get; init; } = EmptyReasonCounts;

    /// <summary>Whether active/open bot-authored threads were part of the duplicate-check corpus.</summary>
    public bool ConsideredOpenThreads { get; init; }

    /// <summary>Whether resolved bot-authored threads were part of the duplicate-check corpus.</summary>
    public bool ConsideredResolvedThreads { get; init; }

    /// <summary>Fallback duplicate checks that were used because full historical protection was unavailable.</summary>
    public IReadOnlyList<string> FallbackChecks { get; init; } = [];

    /// <summary>Named duplicate-protection components that were unavailable during evaluation.</summary>
    public IReadOnlyList<string> DegradedComponents { get; init; } = [];

    /// <summary>Human-readable cause describing why duplicate protection ran in degraded mode.</summary>
    public string? DegradedCause { get; init; }

    /// <summary>Number of candidates evaluated while degraded duplicate protection was active.</summary>
    public int AffectedCandidateCount { get; init; }

    /// <summary>
    ///     Provider-native comments created by this posting pass, in posting order. Empty when nothing was
    ///     posted, or when the publishing adapter does not yet surface the created provider comment ids.
    /// </summary>
    public IReadOnlyList<PostedReviewCommentRef> PostedComments { get; init; } = [];

    /// <summary>True when any reduced duplicate checks were used during the posting pass.</summary>
    public bool UsedFallbackChecks => this.FallbackChecks.Count > 0;

    /// <summary>True when any duplicate-protection component was unavailable during the posting pass.</summary>
    public bool IsDegraded => this.DegradedComponents.Count > 0;

    /// <summary>Returns an empty diagnostics object for callers that do not need duplicate-suppression metadata.</summary>
    public static ReviewCommentPostingDiagnosticsDto Empty(
        int candidateCount = 0,
        int carriedForwardCandidatesSkipped = 0)
    {
        return new ReviewCommentPostingDiagnosticsDto
        {
            CandidateCount = candidateCount,
            PostedCount = candidateCount - carriedForwardCandidatesSkipped,
            SuppressedCount = carriedForwardCandidatesSkipped,
            CarriedForwardCandidatesSkipped = carriedForwardCandidatesSkipped,
            SuppressionReasons = carriedForwardCandidatesSkipped > 0
                ? new ReadOnlyDictionary<string, int>(
                    new Dictionary<string, int>
                    {
                        ["carried_forward_source"] = carriedForwardCandidatesSkipped,
                    })
                : EmptyReasonCounts,
        };
    }
}

/// <summary>
///     A single provider-native comment created by a posting pass, used to record posted-comment
///     provenance. The provider comment id is the natural lookup key; the optional thread id, file path,
///     and line are carried for context where the provider exposes them.
/// </summary>
/// <param name="ProviderCommentId">Provider-native comment identifier.</param>
/// <param name="ProviderThreadId">Provider thread identifier, when the provider exposes one.</param>
/// <param name="FilePath">File the comment was anchored to, when applicable.</param>
/// <param name="Line">Line the comment was anchored to, when applicable.</param>
/// <param name="ThreadKind">
///     Whether this is the pull-request-level review summary or a finding. The summary shares the absent
///     anchor of a pull-request-level finding, so anything pairing findings to the comments they became has to
///     tell them apart by something other than the anchor.
/// </param>
public sealed record PostedReviewCommentRef(
    string ProviderCommentId,
    string? ProviderThreadId,
    string? FilePath,
    int? Line,
    PostedReviewCommentKind ThreadKind = PostedReviewCommentKind.Inline,
    int? FindingOrdinal = null);

/// <summary>What a created provider comment represents.</summary>
public enum PostedReviewCommentKind
{
    /// <summary>A review finding.</summary>
    Inline = 0,

    /// <summary>The pull-request-level review summary, which is not a finding.</summary>
    Summary = 1,
}

/// <summary>
///     One finding a posting pass withheld from the pull request, and why.
/// </summary>
/// <param name="Ordinal">
///     Position of the finding in the review's own comment list. The stable handle that ties this record back to
///     the persisted finding, which no anchor can do because two findings can share an anchor.
/// </param>
/// <param name="FilePath">File the withheld finding was anchored to, when applicable.</param>
/// <param name="LineNumber">Line the withheld finding was anchored to, when applicable.</param>
/// <param name="ReasonCode">Canonical reason code for the suppression.</param>
/// <param name="MatchedProviderThreadId">
///     Provider thread the finding was judged to repeat, when the reason identifies one.
/// </param>
/// <param name="MatchScore">
///     How close the match was, when the check produced a score. Kept because a suppression threshold cannot be
///     judged from the decisions alone.
/// </param>
public sealed record ReviewCommentSuppressionRecord(
    int Ordinal,
    string? FilePath,
    int? LineNumber,
    string ReasonCode,
    string? MatchedProviderThreadId = null,
    float? MatchScore = null);

/// <summary>
///     A single comment-thread creation that the SCM provider rejected during a posting pass. Captured so the
///     remaining threads can still be posted and the failure surfaced instead of aborting the whole pass.
/// </summary>
/// <param name="ThreadKind">Which thread failed — <c>"summary"</c> for the PR-level summary or <c>"inline"</c> for a finding.</param>
/// <param name="FilePath">File the failed thread was anchored to, when applicable.</param>
/// <param name="Line">Line the failed thread was anchored to, when applicable.</param>
/// <param name="Error">Provider error message reported for the rejected creation.</param>
/// <param name="FindingOrdinal">Original finding position when the provider adapter retains it.</param>
public sealed record ReviewCommentPostingFailure(
    string ThreadKind,
    string? FilePath,
    int? Line,
    string Error,
    int? FindingOrdinal = null);

/// <summary>
///     Result returned by the historical thread-memory duplicate-suppression lookup.
/// </summary>
public sealed record HistoricalDuplicateSuppressionMatchDto
{
    /// <summary>True when the current finding matched a historical duplicate candidate.</summary>
    public bool IsDuplicate { get; init; }

    /// <summary>Canonical reason code describing why the finding was suppressed.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>Historical thread identifier that triggered the match, when available.</summary>
    public string? ThreadId { get; init; }

    /// <summary>Historical memory-record identifier that triggered the match, when available.</summary>
    public Guid? MemoryRecordId { get; init; }

    /// <summary>Similarity score associated with the historical match, when available.</summary>
    public float? SimilarityScore { get; init; }

    /// <summary>Named duplicate-protection components that were unavailable during the lookup.</summary>
    public IReadOnlyList<string> DegradedComponents { get; init; } = [];

    /// <summary>Fallback checks that were used because the preferred historical lookup path was unavailable.</summary>
    public IReadOnlyList<string> FallbackChecks { get; init; } = [];

    /// <summary>Human-readable cause describing why historical matching was degraded.</summary>
    public string? DegradedCause { get; init; }

    /// <summary>True when any historical duplicate-protection component was unavailable.</summary>
    public bool IsDegraded => this.DegradedComponents.Count > 0;

    /// <summary>True when the lookup relied on reduced duplicate-protection checks.</summary>
    public bool UsedFallbackChecks => this.FallbackChecks.Count > 0;

    /// <summary>Returns a non-matching result while preserving degraded-mode metadata.</summary>
    public static HistoricalDuplicateSuppressionMatchDto NoMatch(
        IReadOnlyList<string>? degradedComponents = null,
        string? degradedCause = null,
        IReadOnlyList<string>? fallbackChecks = null)
    {
        return new HistoricalDuplicateSuppressionMatchDto
        {
            DegradedComponents = degradedComponents ?? [],
            DegradedCause = degradedCause,
            FallbackChecks = fallbackChecks ?? [],
        };
    }

    /// <summary>Returns a duplicate match for the current candidate finding.</summary>
    public static HistoricalDuplicateSuppressionMatchDto Match(
        string reasonCode,
        string? threadId = null,
        Guid? memoryRecordId = null,
        float? similarityScore = null,
        IReadOnlyList<string>? degradedComponents = null,
        string? degradedCause = null,
        IReadOnlyList<string>? fallbackChecks = null)
    {
        return new HistoricalDuplicateSuppressionMatchDto
        {
            IsDuplicate = true,
            ReasonCode = reasonCode,
            ThreadId = threadId,
            MemoryRecordId = memoryRecordId,
            SimilarityScore = similarityScore,
            DegradedComponents = degradedComponents ?? [],
            DegradedCause = degradedCause,
            FallbackChecks = fallbackChecks ?? [],
        };
    }
}
