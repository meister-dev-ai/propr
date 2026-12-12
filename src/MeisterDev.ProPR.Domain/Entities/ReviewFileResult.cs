// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     Stores the per-file outcome for a review job, including completion, failure, and exclusion state.
/// </summary>
public class ReviewFileResult
{
    private List<string> _reviewedPassKeys = [];

    private ReviewFileResult()
    {
    } // EF Core

    /// <summary>
    ///     Creates a new per-file result row for the given review job and file path.
    /// </summary>
    /// <param name="jobId">The owning review job identifier.</param>
    /// <param name="filePath">The changed file path represented by this result row.</param>
    public ReviewFileResult(Guid jobId, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be empty", nameof(filePath));
        }

        this.Id = Guid.NewGuid();
        this.JobId = jobId;
        this.FilePath = filePath;
    }

    /// <summary>The unique identifier of this file result row.</summary>
    public Guid Id { get; }

    /// <summary>The owning review job identifier.</summary>
    public Guid JobId { get; }

    /// <summary>The repository-relative file path being reviewed.</summary>
    public string FilePath { get; } = null!;

    /// <summary>True when the file review reached a terminal successful state.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>True when the file review failed and captured an error message.</summary>
    public bool IsFailed { get; private set; }

    /// <summary>
    ///     True when ProPR did not review the file, because an exclusion rule of the repository matches it or the
    ///     pull request only moves or renames it without changing its content.
    /// </summary>
    public bool IsExcluded { get; private set; }

    /// <summary>
    ///     True when this result was inherited from a prior iteration's completed job
    ///     rather than freshly computed in the current review pass.
    /// </summary>
    public bool IsCarriedForward { get; private set; }

    /// <summary>
    ///     The prior review job that supplied this file result during a same-revision retry resume, when applicable.
    /// </summary>
    public Guid? ResumedFromJobId { get; private set; }

    /// <summary>
    ///     The prior file-result row that supplied this file result during a same-revision retry resume, when applicable.
    /// </summary>
    public Guid? ResumedFromFileResultId { get; private set; }

    /// <summary>
    ///     Why the file was not reviewed, when <see cref="IsExcluded" /> is true: the exclusion rule that matched it,
    ///     or the note that the pull request only moved it.
    /// </summary>
    public string? ExclusionReason { get; private set; }

    /// <summary>The terminal error captured when <see cref="IsFailed" /> is true.</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>The per-file AI summary, when the review completed successfully.</summary>
    public string? PerFileSummary { get; private set; }

    /// <summary>The AI review comments for this file, or null until completion.</summary>
    public IReadOnlyList<ReviewComment>? Comments { get; private set; }

    /// <summary>Findings withheld from publication, retained with the checkpoint for evidence collection.</summary>
    public IReadOnlyList<WithheldReviewFinding>? WithheldFindings { get; private set; }

    /// <summary>Optional bounded generation proof, independent of review and publication success.</summary>
    public ModelReviewEvidence? ModelEvidence { get; private set; }

    /// <summary>Checkpoints generation evidence without changing the review outcome.</summary>
    public void RecordModelEvidence(ModelReviewEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        this.ModelEvidence = this.ModelEvidence is { } retained ? retained.Merge(evidence) : evidence.BoundedOrUnknown();
        if (evidence.JobId != this.JobId || evidence.FilePath != this.FilePath)
        {
            this.ModelEvidence = new() { JobId = this.JobId, FilePath = this.FilePath, UnavailableReason = "model-proof-identity-unavailable" };
        }
    }

    /// <summary>
    ///     How pre-flight context-window budgeting treated this file: reviewed normally, degraded to
    ///     diff-only, or skipped because even the minimal payload exceeded the model window.
    /// </summary>
    public ReviewContextBudgetOutcome ContextBudgetOutcome { get; private set; } = ReviewContextBudgetOutcome.Normal;

    /// <summary>
    ///     Which configured review passes produced this result. Completion on its own does not say what the
    ///     file was reviewed by, so a file finished under one pass list cannot be told apart from the same
    ///     file finished under another, and a resume would adopt work that no longer matches the
    ///     configuration. Empty on a result written before this was recorded and on a carried-forward
    ///     result, both of which are taken at face value rather than re-reviewed.
    /// </summary>
    public IReadOnlyList<string> ReviewedPassKeys
    {
        get => this._reviewedPassKeys.AsReadOnly();
        private set => this._reviewedPassKeys = [.. value];
    }

    /// <summary>
    ///     Creates a <see cref="ReviewFileResult" /> that carries forward the result from a prior
    ///     iteration without dispatching a new AI review for the file.
    /// </summary>
    /// <param name="jobId">The ID of the new review job that owns this carried-forward result.</param>
    /// <param name="prior">The completed result from the prior iteration to copy from.</param>
    public static ReviewFileResult CreateCarriedForward(Guid jobId, ReviewFileResult prior, string? currentInputFingerprint = null)
    {
        var result = new ReviewFileResult(jobId, prior.FilePath);
        result.IsComplete = true;
        result.IsCarriedForward = true;
        result.PerFileSummary = prior.PerFileSummary;
        result.Comments = prior.Comments;
        result.WithheldFindings = prior.WithheldFindings;
        result.ModelEvidence = prior.ModelEvidence is { } evidence
            ? evidence with
            {
                JobId = jobId, OriginJobId = evidence.OriginJobId ?? prior.JobId, OriginFileResultId = evidence.OriginFileResultId ?? prior.Id,
                UnchangedInputProven = !string.IsNullOrEmpty(currentInputFingerprint) && currentInputFingerprint == evidence.InputFingerprint,
            }
            : null;
        return result;
    }

    /// <summary>
    ///     Creates a completed result for a retried job from a prior terminal attempt of the same revision.
    ///     Unlike carry-forward, this remains part of the fresh review corpus so synthesis and posting can continue
    ///     from already-reviewed files.
    /// </summary>
    public static ReviewFileResult CreateResumed(Guid jobId, ReviewFileResult prior)
    {
        var result = new ReviewFileResult(jobId, prior.FilePath);
        result.IsComplete = true;
        result.PerFileSummary = prior.PerFileSummary;
        result.Comments = prior.Comments;
        result.WithheldFindings = prior.WithheldFindings;
        result.ResumedFromJobId = prior.JobId;
        result.ResumedFromFileResultId = prior.Id;
        result._reviewedPassKeys = [.. prior._reviewedPassKeys];
        result.ModelEvidence = prior.ModelEvidence is { } evidence
            ? evidence with
            {
                JobId = jobId, OriginJobId = evidence.OriginJobId ?? prior.JobId, OriginFileResultId = evidence.OriginFileResultId ?? prior.Id,
                UnchangedInputProven = true,
            }
            : null;
        return result;
    }

    /// <summary>
    ///     Marks the file result as successfully completed and stores the summary and comments.
    /// </summary>
    /// <param name="summary">The AI-generated per-file summary.</param>
    /// <param name="comments">The AI-generated review comments for the file.</param>
    /// <param name="reviewedPassKeys">
    ///     The configured passes that contributed, so a later resume can tell whether this result still
    ///     matches the client's configuration.
    /// </param>
    /// <param name="withheldFindings">Generated findings excluded from publication by verification or the final gate.</param>
    public void MarkCompleted(
        string summary,
        IReadOnlyList<ReviewComment> comments,
        IReadOnlyList<string>? reviewedPassKeys = null,
        IReadOnlyList<WithheldReviewFinding>? withheldFindings = null)
    {
        if (this.IsFailed)
        {
            throw new InvalidOperationException("Cannot complete a failed result");
        }

        if (this.IsComplete)
        {
            throw new InvalidOperationException("Cannot complete an already-complete result");
        }

        this.IsComplete = true;
        this.PerFileSummary = summary;
        this.Comments = comments;
        this.WithheldFindings = withheldFindings is null ? [] : [.. withheldFindings];
        this._reviewedPassKeys = reviewedPassKeys is null ? [] : [.. reviewedPassKeys];
    }

    /// <summary>
    ///     Marks the file result as failed and stores the terminal error message.
    /// </summary>
    /// <param name="errorMessage">The error explaining why the file review failed.</param>
    public void MarkFailed(string errorMessage)
    {
        if (this.IsComplete)
        {
            throw new InvalidOperationException("Cannot fail a completed result");
        }

        this.IsFailed = true;
        this.ErrorMessage = errorMessage;
    }

    /// <summary>
    ///     Marks this file result as excluded — no AI review was performed.
    ///     Sets <see cref="IsComplete" /> to <see langword="true" /> so the file is treated as
    ///     a terminal state and is not retried.
    /// </summary>
    /// <param name="exclusionReason">
    ///     The glob pattern that matched this file, or the note that the pull request only moved it, for display
    ///     purposes.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     Thrown when the result is already in a terminal state (<see cref="IsFailed" /> or
    ///     <see cref="IsComplete" />). Call <see cref="ResetForRetry" /> first if the row was
    ///     previously failed or completed and needs to be re-classified as excluded.
    /// </exception>
    public void MarkExcluded(string exclusionReason)
    {
        if (this.IsFailed)
        {
            throw new InvalidOperationException("Cannot exclude a failed result; call ResetForRetry() first.");
        }

        if (this.IsComplete)
        {
            throw new InvalidOperationException("Cannot exclude an already-completed result.");
        }

        this.IsExcluded = true;
        this.IsComplete = true;
        this.ExclusionReason = exclusionReason;

        // No configured pass reviewed an excluded file. A result without pass keys is taken at face value, so a
        // later attempt under another pass configuration does not select the file again.
        this._reviewedPassKeys = [];
    }

    /// <summary>
    ///     Records how pre-flight context-window budgeting treated this file's review. Degraded files still
    ///     complete with (diff-only) comments; skipped files complete without a review.
    /// </summary>
    /// <param name="outcome">The budgeting outcome to record for this file.</param>
    public void MarkContextBudgetOutcome(ReviewContextBudgetOutcome outcome)
    {
        this.ContextBudgetOutcome = outcome;
    }

    /// <summary>
    ///     Resets a file checkpoint selected for fresh work after an interruption, a failure, or a pass change.
    ///     Generation evidence from incomplete work can still be reused by its retry.
    /// </summary>
    public void ResetForRetry()
    {
        if (this.IsComplete)
        {
            this.ModelEvidence = null;
        }

        this.IsComplete = false;
        this.IsFailed = false;
        this.IsExcluded = false;
        this.IsCarriedForward = false;
        this.ResumedFromJobId = null;
        this.ResumedFromFileResultId = null;
        this.ExclusionReason = null;
        this.ErrorMessage = null;
        this.PerFileSummary = null;
        this.Comments = null;
        this.WithheldFindings = null;
        this.ContextBudgetOutcome = ReviewContextBudgetOutcome.Normal;
    }
}
