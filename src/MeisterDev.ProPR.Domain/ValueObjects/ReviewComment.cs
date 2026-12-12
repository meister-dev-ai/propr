// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>
///     Deterministic classification of where a review comment's anchor line falls relative to the
///     pull request's changed-line ranges for its file. Provenance metadata only — it does not
///     participate in deduplication and is <see langword="null" /> when the comment could not be
///     classified (unknown line or a file with no resolvable changed ranges).
/// </summary>
public enum ReviewCommentScopeRelation
{
    // Persisted by ordinal in the review-result jsonb column — keep these values explicit and do NOT
    // reorder or renumber, or historical comment rows would silently remap to a different relation.

    /// <summary>The comment's line falls inside one of the file's changed ranges.</summary>
    OnChangedLine = 0,

    /// <summary>The comment's line is within a few lines of a changed range and treated as in-scope.</summary>
    AdjacentToChange = 1,

    /// <summary>The comment's line lies in pre-existing code far from every changed range.</summary>
    OutsideChange = 2,
}

/// <summary>
///     Represents a single review comment produced by the review engine.
/// </summary>
public sealed record ReviewComment
{
    /// <summary>
    ///     Creates a new <see cref="ReviewComment" />.
    /// </summary>
    public ReviewComment(string? filePath, int? lineNumber, CommentSeverity severity, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            throw new ArgumentException("Message required.", nameof(message));
        }

        this.FilePath = filePath;
        this.LineNumber = lineNumber;
        this.Severity = severity;
        this.Message = message;
    }

    /// <summary>
    ///     Returns a copy of this comment addressed at the pull request rather than at a file and line,
    ///     carrying <paramref name="message" /> and every piece of provenance this comment holds.
    /// </summary>
    /// <param name="message">The message the pull-request-level comment carries.</param>
    /// <remarks>
    ///     Publication rewrites a comment into this shape in more than one place: a provider that only accepts
    ///     an inline anchor on an inserted diff line, and the consolidation of one concern found across several
    ///     files. Both once rebuilt the comment from four values, which silently dropped the rest, and
    ///     provenance a later step needs was gone by the time it looked. Notably the scope classification: a
    ///     finding in pre-existing code is never anchored to an inserted line, so on those providers every such
    ///     finding lost the very label the publication policy decides on. Copying here rather than at each call
    ///     site is what keeps a newly added property from being forgotten by the next one.
    /// </remarks>
    public ReviewComment AsPullRequestLevel(string message)
    {
        return new ReviewComment(null, null, this.Severity, message)
        {
            OriginPassKind = this.OriginPassKind,
            OriginPassIndex = this.OriginPassIndex,
            OriginPassLens = this.OriginPassLens,
            OriginPassShadow = this.OriginPassShadow,
            ScopeRelation = this.ScopeRelation,
            SourceReadGrounding = this.SourceReadGrounding,
            OriginModelId = this.OriginModelId,
            OriginLogicalModelName = this.OriginLogicalModelName,
            OriginSymbolName = this.OriginSymbolName,
            OriginSymbolKind = this.OriginSymbolKind,
            RiskAssessment = this.RiskAssessment, FindingClassification = this.FindingClassification,
            ProducedWithRepositoryTools = this.ProducedWithRepositoryTools,
            SuggestedFix = this.SuggestedFix,
            RelatedLocations = this.RelatedLocations,
            RootCauseGroupSize = this.RootCauseGroupSize,
            FindingId = this.FindingId,
            SupportingFindingIds = this.SupportingFindingIds,
        };
    }

    /// <summary>Optional file path the comment refers to.</summary>
    public string? FilePath { get; private init; }

    /// <summary>Optional line number within the file.</summary>
    public int? LineNumber { get; private init; }

    /// <summary>Severity of the comment.</summary>
    public CommentSeverity Severity { get; private init; }

    /// <summary>Comment message text.</summary>
    public string Message { get; private init; }

    /// <summary>Rephrases a retained finding while preserving its classification and provenance.</summary>
    public ReviewComment WithMessage(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        return this with { Message = message };
    }

    /// <summary>Optional assessed impact and likelihood. Null for unassessed and historical findings.</summary>
    public FindingRiskAssessment? RiskAssessment { get; init; }

    /// <summary>Whether the original producing pass could read repository code through tools, when recorded.</summary>
    public bool? ProducedWithRepositoryTools { get; init; }

    /// <summary>Types and analytics axes assigned while producing this finding.</summary>
    public FindingTypeClassification? FindingClassification { get; init; }

    /// <summary>Optional exact replacement. An unbound fix is displayed as ordinary code.</summary>
    public ReviewSuggestedFix? SuggestedFix { get; init; }

    /// <summary>Copies the comment while preserving metadata when a processing step changes classification or anchor.</summary>
    public ReviewComment WithAnchorAndSeverity(string? filePath, int? lineNumber, CommentSeverity severity) =>
        this with
        {
            FilePath = filePath,
            LineNumber = lineNumber,
            Severity = severity,
            SuggestedFix = this.SuggestedFix is { } fix && (this.FilePath != filePath || this.LineNumber != lineNumber)
                ? fix with { IsSourceValidated = false, IsAnchorRemapped = true }
                : this.SuggestedFix,
        };

    /// <summary>
    ///     The <c>ReviewPassKind</c> name of the review pass that produced this finding (e.g.
    ///     <c>"Baseline"</c>, <c>"MultiPassUnion"</c>), when known. Provenance metadata only:
    ///     it does not participate in deduplication (which keys on message text) and is
    ///     <see langword="null" /> for legacy comments and comments with no recorded origin.
    /// </summary>
    public string? OriginPassKind { get; init; }

    /// <summary>
    ///     The 1-based index of the review pass that produced this finding, when it came from a numbered
    ///     multi-pass union pass. The tier baseline is pass 1, so the first additional pass is 2. Provenance
    ///     metadata only: it does not participate in deduplication and is <see langword="null" /> for the
    ///     baseline pass, legacy comments, and comments with no recorded numbered origin.
    /// </summary>
    public int? OriginPassIndex { get; init; }

    /// <summary>
    ///     The specialist lens of the multi-pass union pass that produced this finding (e.g. <c>"security"</c>),
    ///     when the pass ran under a lens. Provenance metadata only: it does not participate in deduplication and is
    ///     <see langword="null" /> for the baseline pass, ordinary resample passes, and legacy comments.
    /// </summary>
    public string? OriginPassLens { get; init; }

    /// <summary>
    ///     Whether this finding came from a shadow review pass — a pass that runs and is recorded for diagnostics
    ///     but whose findings are never published. Provenance metadata only: it does not participate in
    ///     deduplication. Shadow comments are filtered out of the publishable synthesis input while remaining in the
    ///     persisted per-file result for the trace. <see langword="false" /> for ordinary comments.
    /// </summary>
    public bool OriginPassShadow { get; init; }

    /// <summary>
    ///     Deterministic classification of this comment's anchor line relative to the pull request's
    ///     changed-line ranges. Provenance metadata only: it does not participate in deduplication
    ///     (which keys on message text) and is <see langword="null" /> for legacy comments and comments
    ///     that could not be classified (unknown line or a file with no resolvable changed ranges).
    /// </summary>
    public ReviewCommentScopeRelation? ScopeRelation { get; init; }

    /// <summary>
    ///     Whether the reviewer read the actual source at this comment's cited line while producing it,
    ///     derived from the review pass's recorded file-read tool calls. Provenance metadata only: it does
    ///     not participate in deduplication and is <see langword="null" /> when grounding is not applicable
    ///     (unknown line, or a comment produced outside the file-by-file read loop).
    /// </summary>
    public ReviewCommentReadGrounding? SourceReadGrounding { get; init; }

    /// <summary>
    ///     The remote model that produced this finding, when a single pass owns it. Provenance metadata only: it
    ///     does not participate in deduplication and is <see langword="null" /> for legacy comments and for
    ///     comments no single pass produced (a synthesized cross-cutting concern is drawn from many).
    /// </summary>
    public string? OriginModelId { get; init; }

    /// <summary>
    ///     The client's logical model name for the producing pass, when the pass ran through a named logical model
    ///     rather than a bare connection binding. Kept alongside <see cref="OriginModelId" /> rather than instead of
    ///     it, because a logical name can be repointed at a different remote model: attributing findings to the name
    ///     alone would silently merge two models' results, and to the remote id alone would lose the name the
    ///     operator actually configures.
    /// </summary>
    public string? OriginLogicalModelName { get; init; }

    /// <summary>
    ///     Name of the definition this comment's line falls inside (the method, class, or function the finding is
    ///     about) resolved structurally from the file's own syntax. Provenance metadata only: it does not
    ///     participate in deduplication and is <see langword="null" /> for pull-request-level comments, unparsable
    ///     or unsupported languages, and lines that fall outside every definition.
    /// </summary>
    /// <remarks>
    ///     Name-based, like the analyzer's own floor: two overloads share a name, and the name says nothing about
    ///     the namespace. It is enough to ask which parts of a codebase keep producing findings, and it is what the
    ///     reference lookup already keys on.
    /// </remarks>
    public string? OriginSymbolName { get; init; }

    /// <summary>
    ///     What kind of definition <see cref="OriginSymbolName" /> is (method, class, function, …), as the
    ///     structural analyzer classified it. <see langword="null" /> whenever the name is.
    /// </summary>
    public string? OriginSymbolKind { get; init; }

    /// <summary>
    ///     The other places where the review reported the same root cause, when this comment stands for a group of
    ///     findings. The message lists the same places, so a reader of the pull request sees them as well.
    ///     <see langword="null" /> for a comment that stands for one finding.
    /// </summary>
    public IReadOnlyList<ReviewCommentLocation>? RelatedLocations { get; init; }

    /// <summary>
    ///     The number of findings of the root-cause group this comment stands for, including the finding at its own
    ///     location. <see langword="null" /> for a comment that stands for one finding.
    /// </summary>
    public int? RootCauseGroupSize { get; init; }

    /// <summary>
    ///     The identifier the review gave the finding that this comment publishes, when a synthesized cross-cutting
    ///     concern of the same review rests on that finding. The publication policy compares it with
    ///     <see cref="SupportingFindingIds" />. <see langword="null" /> for every other comment.
    /// </summary>
    public string? FindingId { get; init; }

    /// <summary>
    ///     The identifiers of the findings that a synthesized cross-cutting concern rests on. The publication policy
    ///     does not post the concern when every one of these findings is posted as a comment or listed in the summary,
    ///     because those comments already state the concern. <see langword="null" /> for every other comment.
    /// </summary>
    public IReadOnlyList<string>? SupportingFindingIds { get; init; }
}
