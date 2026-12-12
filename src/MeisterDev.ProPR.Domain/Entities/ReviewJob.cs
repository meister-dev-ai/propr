// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     Represents a request to run a review job for a pull request.
/// </summary>
public sealed class ReviewJob
{
    private readonly List<Guid> _proCursorSourceIds = [];

    private ReviewJob()
    {
        this.Provider = ScmProvider.AzureDevOps;
        this.OrganizationUrl = string.Empty;
        this.ProjectId = string.Empty;
        this.RepositoryId = string.Empty;
    }

    /// <summary>
    ///     Creates a new <see cref="ReviewJob" />.
    /// </summary>
    public ReviewJob(
        Guid id,
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
        : this(
            new CodeReviewSourceContext(
                ScmProvider.AzureDevOps, organizationUrl, projectId, projectId,
                CodeReviewPlatformKind.PullRequest, pullRequestId.ToString()), id, clientId, organizationUrl, projectId, repositoryId, pullRequestId,
            iterationId)
    {
    }

    /// <summary>Creates work using explicitly captured source coordinates.</summary>
    public ReviewJob(
        CodeReviewRef codeReview,
        Guid id,
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
        : this(CodeReviewSourceContext.FromReview(codeReview), id, clientId, organizationUrl, projectId, repositoryId, pullRequestId, iterationId)
    {
    }

    /// <summary>Creates work using explicitly prepared source coordinates.</summary>
    public ReviewJob(
        CodeReviewSourceContext sourceContext,
        Guid id,
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Id must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(organizationUrl))
        {
            throw new ArgumentException("OrganizationUrl required.", nameof(organizationUrl));
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new ArgumentException("ProjectId required.", nameof(projectId));
        }

        if (string.IsNullOrWhiteSpace(repositoryId))
        {
            throw new ArgumentException("RepositoryId required.", nameof(repositoryId));
        }

        if (pullRequestId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pullRequestId));
        }

        if (iterationId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(iterationId));
        }

        this.Id = id;
        this.ClientId = clientId;
        this.OrganizationUrl = organizationUrl;
        this.ProjectId = projectId;
        this.RepositoryId = repositoryId;
        this.PullRequestId = pullRequestId;
        this.IterationId = iterationId;
        this.Provider = sourceContext.Provider;
        _ = new ProviderHostRef(sourceContext.Provider, organizationUrl);
        this.HostBaseUrl = new ProviderHostRef(sourceContext.Provider, sourceContext.HostBaseUrl).HostBaseUrl;
        this.RepositoryOwnerOrNamespace = sourceContext.OwnerOrNamespace;
        this.RepositoryProjectPath = sourceContext.ProjectPath;
        this.CodeReviewPlatformKind = sourceContext.Platform;
        this.ExternalCodeReviewId = sourceContext.ExternalReviewId;
        this.Status = JobStatus.Pending;
        this.SubmittedAt = DateTimeOffset.UtcNow;
        this.ExecutionDurationMilliseconds = 0;
    }

    /// <summary>
    ///     When the job was submitted.
    /// </summary>
    public DateTimeOffset SubmittedAt { get; init; }

    /// <summary>
    ///     When the job completed, if available.
    /// </summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>When the job began processing, if available.</summary>
    public DateTimeOffset? ProcessingStartedAt { get; set; }

    /// <summary>Total time spent in Processing across execution attempts, excluding queue time.</summary>
    public long? ExecutionDurationMilliseconds { get; set; }

    /// <summary>When protocol cleanup completed for a finished review.</summary>
    public DateTimeOffset? UsageFinalizedAt { get; set; }

    /// <summary>
    ///     Unique identifier for the review job.
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    ///     Iteration identifier within the pull request.
    /// </summary>
    public int IterationId { get; init; }

    /// <summary>
    ///     Pull request identifier.
    /// </summary>
    public int PullRequestId { get; init; }

    /// <summary>
    ///     Current status of the job.
    /// </summary>
    public JobStatus Status { get; set; }

    /// <summary>
    ///     Result of the review, if completed. Written only through <see cref="ApplyResult" /> so the
    ///     denormalized <see cref="ResultSummary" /> can never drift from it.
    /// </summary>
    public ReviewResult? Result { get; private set; }

    /// <summary>Optional frozen execution inventory and PR-wide generator evidence.</summary>
    public ModelReviewManifest? ModelEvidenceManifest { get; private set; }

    /// <summary>Retains a bounded manifest without changing execution or publication state.</summary>
    public void RecordModelEvidenceManifest(ModelReviewManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        this.ModelEvidenceManifest = manifest.JobId == this.Id && manifest.IsBounded
            ? manifest
            : new()
            {
                JobId = this.Id, Attempt = manifest.Attempt, UnavailableReason = "model-proof-limit-exceeded",
            };
    }

    /// <summary>
    ///     Denormalized copy of <see cref="ValueObjects.ReviewResult.Summary" />, populated when the result is
    ///     finalized via <see cref="ApplyResult" />. Lets the overview list render the summary without
    ///     materializing the full result blob. Null until the review result is finalized.
    /// </summary>
    public string? ResultSummary { get; private set; }

    /// <summary>
    ///     Organization URL containing the repository.
    /// </summary>
    public string OrganizationUrl { get; init; }

    /// <summary>
    ///     Project identifier in the organization.
    /// </summary>
    public string ProjectId { get; init; }

    /// <summary>
    ///     Repository identifier.
    /// </summary>
    public string RepositoryId { get; init; }

    /// <summary>Client that owns this job.</summary>
    public Guid ClientId { get; init; }

    /// <summary>Normalized source-control provider family for this review job.</summary>
    public ScmProvider Provider { get; private set; }

    /// <summary>Normalized provider host base URL for this review job.</summary>
    public string? HostBaseUrl { get; private set; }

    /// <summary>Provider-neutral repository owner, namespace, or project scope.</summary>
    public string? RepositoryOwnerOrNamespace { get; private set; }

    /// <summary>Provider-neutral repository project path.</summary>
    public string? RepositoryProjectPath { get; private set; }

    /// <summary>Native code-review platform kind for this review job.</summary>
    public CodeReviewPlatformKind CodeReviewPlatformKind { get; private set; } = CodeReviewPlatformKind.PullRequest;

    /// <summary>Provider-native external review identifier.</summary>
    public string? ExternalCodeReviewId { get; private set; }

    /// <summary>Normalized review revision head SHA when available.</summary>
    public string? RevisionHeadSha { get; private set; }

    /// <summary>Normalized review revision base SHA when available.</summary>
    public string? RevisionBaseSha { get; private set; }

    /// <summary>Normalized review revision start SHA when available.</summary>
    public string? RevisionStartSha { get; private set; }

    /// <summary>Provider-native revision identifier when available.</summary>
    public string? ProviderRevisionId { get; private set; }

    /// <summary>Patch identity used for deduplication when available.</summary>
    public string? ReviewPatchIdentity { get; private set; }

    /// <summary>Normalized provider host reference for this job.</summary>
    public ProviderHostRef ProviderHost => new(this.Provider, this.HostBaseUrl ?? this.OrganizationUrl);

    /// <summary>Normalized repository reference for this job.</summary>
    public RepositoryRef RepositoryReference => new(
        this.ProviderHost,
        this.RepositoryId,
        this.RepositoryOwnerOrNamespace ?? this.ProjectId,
        this.RepositoryProjectPath ?? this.ProjectId);

    /// <summary>Normalized code-review reference for this job.</summary>
    public CodeReviewRef CodeReviewReference => new(
        this.RepositoryReference,
        this.CodeReviewPlatformKind,
        this.ExternalCodeReviewId ?? this.PullRequestId.ToString(),
        this.PullRequestId);

    /// <summary>Normalized review revision for this job when available.</summary>
    public ReviewRevision? ReviewRevisionReference => string.IsNullOrWhiteSpace(this.RevisionHeadSha) ||
                                                      string.IsNullOrWhiteSpace(this.RevisionBaseSha)
        ? null
        : new ReviewRevision(
            this.RevisionHeadSha,
            this.RevisionBaseSha,
            this.RevisionStartSha,
            this.ProviderRevisionId,
            this.ReviewPatchIdentity);

    /// <summary>
    ///     Identity of the party currently holding this job's execution lease, or null when the job is not
    ///     leased. Set by the atomic claim and cleared when the job reaches a terminal state.
    /// </summary>
    public string? LeaseOwner { get; private set; }

    /// <summary>
    ///     Fencing token for the execution lease, incremented by every claim. A party still holding an older
    ///     generation has lost the job, so its writes are rejected rather than allowed to corrupt work that
    ///     someone else has since taken over. Zero on a job that has never been claimed.
    /// </summary>
    public int LeaseGeneration { get; private set; }

    /// <summary>
    ///     When the current lease expires. Evaluated against the database clock, never a host clock, so
    ///     skew between hosts cannot make one host consider another's lease expired early. Null when the
    ///     job is not leased.
    /// </summary>
    public DateTimeOffset? LeaseExpiresAt { get; private set; }

    /// <summary>
    ///     When the lease holder last renewed the lease. This, not elapsed processing time, is the evidence
    ///     that an execution is alive. Null when the job is not leased.
    /// </summary>
    public DateTimeOffset? LastHeartbeatAt { get; private set; }

    /// <summary>
    ///     Expiry-driven reclaims since this job last completed new per-file work. Completing a file resets
    ///     it, so only a job that keeps cycling without progress exhausts its budget, while a job that is
    ///     genuinely making headway across several interruptions is allowed to continue.
    /// </summary>
    public int ConsecutiveReclaimCount { get; private set; }

    /// <summary>
    ///     Every expiry-driven reclaim of this job. The consecutive count resets on progress, so this is the
    ///     absolute ceiling that still terminates a job completing exactly one file per attempt and crashing.
    /// </summary>
    public int TotalReclaimCount { get; private set; }

    /// <summary>When this job was last reclaimed after its lease expired. Null when it never has been.</summary>
    public DateTimeOffset? LastReclaimedAt { get; private set; }

    /// <summary>
    ///     When publication of this job's findings began. While it is set, the job is not reclaimable: a
    ///     reclaim racing outbound comment posting is how the same review gets published twice. Cleared when
    ///     publication finishes.
    /// </summary>
    public DateTimeOffset? PublishingStartedAt { get; private set; }

    /// <summary>
    ///     Why this job failed, in a form a caller can branch on. <see cref="ErrorMessage" /> carries the
    ///     detail; this says which kind of failure it was.
    /// </summary>
    public ReviewJobFailureReason FailureReason { get; private set; }

    /// <summary>
    ///     Why this job completed before it had reviewed everything in scope, or
    ///     <see cref="ReviewJobCompletionReason.None" />. Set from the result each time the job completes.
    /// </summary>
    public ReviewJobCompletionReason CompletionReason { get; private set; }

    /// <summary>
    ///     Error message if the job failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    ///     Number of retries performed for this job.
    /// </summary>
    public int RetryCount { get; set; } = 0;

    /// <summary>
    ///     The protocol records for this job's execution attempts.
    ///     Populated only when the job has been loaded via <c>IJobRepository.GetByIdWithProtocolsAsync</c>.
    /// </summary>
    public ICollection<ReviewJobProtocol> Protocols { get; } = [];

    /// <summary>
    ///     The per-file results of this review job.
    ///     Populated only when the job has been loaded via <c>IJobRepository.GetByIdWithFileResultsAsync</c>.
    /// </summary>
    public ICollection<ReviewFileResult> FileReviewResults { get; } = [];

    /// <summary>Optional internal pipeline profile selection captured at intake time.</summary>
    public string? ReviewPipelineProfileId { get; private set; }

    /// <summary>Whether to review related files together, as configured when the job was queued.</summary>
    public bool GroupFileReviews { get; private set; }

    /// <summary>The group input token limit configured when the job was queued.</summary>
    public int GroupFileReviewMaxInputTokens { get; private set; } = FileReviewGroupingSettings.DefaultMaxInputTokens;

    /// <summary>
    ///     Snapshotted ProCursor source-scope mode captured when this job was queued.
    /// </summary>
    public ProCursorSourceScopeMode ProCursorSourceScopeMode { get; private set; } =
        ProCursorSourceScopeMode.AllClientSources;

    /// <summary>
    ///     Snapshotted ProCursor source IDs captured when this job was queued.
    ///     Empty when the job uses the full client-wide source set.
    /// </summary>
    public IReadOnlyList<Guid> ProCursorSourceIds => this._proCursorSourceIds.AsReadOnly();

    /// <summary>Running aggregate of input tokens across all protocol passes.</summary>
    public long? TotalInputTokensAggregated { get; private set; }

    /// <summary>Running aggregate of output tokens across all protocol passes.</summary>
    public long? TotalOutputTokensAggregated { get; private set; }

    /// <summary>Running aggregate of cache-read input tokens across all protocol passes.</summary>
    public long? TotalCachedInputTokensAggregated { get; private set; }

    /// <summary>Running aggregate of cache-write tokens across all protocol passes.</summary>
    public long? TotalCacheWriteTokensAggregated { get; private set; }

    /// <summary>Running aggregate of reasoning tokens across all protocol passes.</summary>
    public long? TotalReasoningTokensAggregated { get; private set; }

    /// <summary>
    ///     Sum of the per-tier <see cref="TokenBreakdownEntry.EstimatedCostUsd" /> values across all priced
    ///     tiers, in USD. Null when no tier has configured pricing (distinct from a real cost of zero).
    /// </summary>
    public decimal? TotalEstimatedCostUsd { get; private set; }

    /// <summary>
    ///     True when the job cost rests on a fallback rate, a missing rate, estimated token counts, or a mix
    ///     of priced and unpriced tiers.
    /// </summary>
    public bool CostIsApproximate { get; private set; }

    /// <summary>
    ///     True when someone asked for this review explicitly, so it must run even though the revision has
    ///     already been reviewed or a prior review of it failed.
    /// </summary>
    /// <remarks>
    ///     The rule that stops a revision being reviewed twice is applied both when a job is queued and again
    ///     when it executes, and the two have to agree. Intake alone cannot decide it: a job that passes
    ///     intake is still dropped at execution unless the request that created it travels with it, which
    ///     this flag is for.
    /// </remarks>
    public bool AllowUnchangedResubmission { get; private set; }

    /// <summary>The budget scope whose cap held or stopped this job, or null when no budget blocked it.</summary>
    public BudgetScopeKind? BudgetBlockScope { get; private set; }

    /// <summary>Whether the soft or the hard cap held or stopped this job. Null when no budget blocked it.</summary>
    public BudgetCapKind? BudgetBlockCapKind { get; private set; }

    /// <summary>The USD threshold that held or stopped this job. Null when no budget blocked it.</summary>
    public decimal? BudgetBlockThresholdUsd { get; private set; }

    /// <summary>The scope spend that reached the threshold when this job was held or stopped. Null when no budget blocked it.</summary>
    public decimal? BudgetBlockSpentUsd { get; private set; }

    /// <summary>
    ///     Why review admission refused this job, in the words posted on the pull request. Null when admission
    ///     did not refuse it.
    /// </summary>
    public string? AdmissionRefusalReason { get; private set; }

    /// <summary>
    ///     The client's admission bounds as they stood when review admission refused this job. Null when
    ///     admission did not refuse it, and on a job refused before the bounds were recorded.
    /// </summary>
    /// <remarks>
    ///     An automatic trigger reads this to decide whether to review the same pull request head again. The
    ///     head measures the same on every attempt, so a second job is created once an administrator has
    ///     changed the bounds.
    /// </remarks>
    public string? AdmissionPolicyFingerprint { get; private set; }

    /// <summary>
    ///     When a job held by review admission becomes admissible again. Null when the job is not held. The
    ///     worker starts the job by itself once this time has passed.
    /// </summary>
    public DateTimeOffset? HeldUntil { get; private set; }

    /// <summary>
    ///     The number of in-scope changed files after exclusions for this iteration, fixed once at dispatch
    ///     planning. Null until dispatch planning runs. Denominator of the "files reviewed" progress metric.
    /// </summary>
    public int? InScopeChangedFileCount { get; private set; }

    /// <summary>
    ///     How many of this job's files reached a terminal successful review, maintained as each file
    ///     finishes. Numerator of the "files reviewed" progress metric.
    ///     Null on a job last written before the count was recorded; readers fall back to counting the
    ///     file results directly, exactly as they do for the aggregated token totals.
    /// </summary>
    public int? ReviewedFileCount { get; private set; }

    /// <summary>
    ///     Per-tier token cost breakdown. Serialised as JSONB.
    ///     Each entry represents one (effort tier, model ID) combination observed across all protocols in this job.
    /// </summary>
    public List<TokenBreakdownEntry> TokenBreakdown { get; } = [];

    /// <summary>Snapshot of the AI connection ID used when the job started. Nullable for backward compat.</summary>
    public Guid? AiConnectionId { get; private set; }

    /// <summary>Snapshot of the AI model deployment used when the job started. Nullable for backward compat.</summary>
    public string? AiModel { get; private set; }

    /// <summary>Snapshot of the review temperature used by this job. Nullable when default model behavior is used.</summary>
    public float? ReviewTemperature { get; private set; }

    /// <summary>PR display title captured from ADO at job-creation time. Null when unavailable.</summary>
    public string? PrTitle { get; private set; }

    /// <summary>Source branch display name (refs/heads/ stripped). Null when unavailable.</summary>
    public string? PrSourceBranch { get; private set; }

    /// <summary>Target branch display name (refs/heads/ stripped). Null when unavailable.</summary>
    public string? PrTargetBranch { get; private set; }

    /// <summary>Repository display name from ADO. Null when unavailable.</summary>
    public string? PrRepositoryName { get; private set; }

    /// <summary>
    ///     Provider-native user identifier of the account that opened the reviewed pull request. Null on a job
    ///     whose fetch named no author, and on every job written before the column existed.
    /// </summary>
    public string? PrAuthorExternalUserId { get; private set; }

    /// <summary>Provider login of the account that opened the reviewed pull request. Null when unavailable.</summary>
    public string? PrAuthorLogin { get; private set; }

    /// <summary>Display name of the account that opened the reviewed pull request. Null when unavailable.</summary>
    public string? PrAuthorDisplayName { get; private set; }

    /// <summary>
    ///     Whether the provider states the account that opened the reviewed pull request is a bot. Null where
    ///     the provider states nothing about it, which is a different answer from stating that it is not.
    /// </summary>
    /// <remarks>
    ///     The equivalent column on the mention reply job, <c>comment_author_is_bot</c>, is non-nullable and
    ///     defaults to false, so a mention row cannot express that the provider said nothing.
    /// </remarks>
    public bool? PrAuthorIsBot { get; private set; }

    /// <summary>
    ///     The pull request's author rebuilt from this row, or null when no author was recorded.
    /// </summary>
    /// <remarks>
    ///     The host half of the identity comes from <see cref="ProviderHost" />, which the job already carries,
    ///     so only the identifier and the labels are stored beside it. The fetch derives its host from the same
    ///     organization URL, and its provider from the same connection that stamped the provider on this row, so
    ///     the key rebuilt here matches the key of the author the fetch reported.
    /// </remarks>
    public PullRequestAuthor? PullRequestAuthorReference => string.IsNullOrWhiteSpace(this.PrAuthorExternalUserId)
        ? null
        : new PullRequestAuthor(
            this.ProviderHost,
            this.PrAuthorExternalUserId,
            this.PrAuthorLogin,
            this.PrAuthorDisplayName,
            this.PrAuthorIsBot);

    /// <summary>
    ///     Finalizes the review result onto the job and denormalizes its summary into
    ///     <see cref="ResultSummary" />. The single seam both repository implementations use, so the stored
    ///     summary stays consistent across first runs, restarts, and resumes (all re-finalize through here).
    ///     The completion reason is taken from the result as well, so a job that is restarted and then reviews
    ///     everything no longer carries the reason of the earlier run.
    /// </summary>
    /// <param name="result">The completed review result.</param>
    public void ApplyResult(ReviewResult result)
    {
        this.Result = result;
        this.ResultSummary = result.Summary;
        this.CompletionReason = result.TimeLimitReached
            ? ReviewJobCompletionReason.TimeLimitReached
            : ReviewJobCompletionReason.None;
    }

    /// <summary>Increments the token aggregates. Called after each protocol pass completes.</summary>
    public void AccumulateTokens(
        long inputTokens,
        long outputTokens,
        long cachedInputTokens = 0,
        long cacheWriteTokens = 0,
        long reasoningTokens = 0)
    {
        this.TotalInputTokensAggregated = (this.TotalInputTokensAggregated ?? 0) + inputTokens;
        this.TotalOutputTokensAggregated = (this.TotalOutputTokensAggregated ?? 0) + outputTokens;
        this.TotalCachedInputTokensAggregated = (this.TotalCachedInputTokensAggregated ?? 0) + cachedInputTokens;
        this.TotalCacheWriteTokensAggregated = (this.TotalCacheWriteTokensAggregated ?? 0) + cacheWriteTokens;
        this.TotalReasoningTokensAggregated = (this.TotalReasoningTokensAggregated ?? 0) + reasoningTokens;
    }

    /// <summary>
    ///     Merges tokens into the per-tier breakdown and increments the flat aggregates.
    ///     If an entry for the (category, modelId) pair already exists it is updated in-place;
    ///     otherwise a new entry is appended. Then calls <see cref="AccumulateTokens" />.
    /// </summary>
    public void AccumulateTierTokens(
        AiConnectionModelCategory category,
        string modelId,
        long inputTokens,
        long outputTokens,
        long cachedInputTokens = 0,
        long cacheWriteTokens = 0,
        long reasoningTokens = 0,
        string? logicalModelName = null)
    {
        var existing = this.TokenBreakdown.Find(e =>
            e.ConnectionCategory == category &&
            string.Equals(e.ModelId, modelId, StringComparison.Ordinal) &&
            string.Equals(e.LogicalModelName, logicalModelName, StringComparison.Ordinal));

        if (existing is not null)
        {
            this.TokenBreakdown.Remove(existing);
            this.TokenBreakdown.Add(
                existing with
                {
                    TotalInputTokens = existing.TotalInputTokens + inputTokens,
                    TotalOutputTokens = existing.TotalOutputTokens + outputTokens,
                    TotalCachedInputTokens = existing.TotalCachedInputTokens + cachedInputTokens,
                    TotalCacheWriteTokens = existing.TotalCacheWriteTokens + cacheWriteTokens,
                    TotalReasoningTokens = existing.TotalReasoningTokens + reasoningTokens,
                });
        }
        else
        {
            this.TokenBreakdown.Add(
                new TokenBreakdownEntry(
                    category,
                    modelId,
                    inputTokens,
                    outputTokens,
                    cachedInputTokens,
                    cacheWriteTokens,
                    reasoningTokens,
                    LogicalModelName: logicalModelName));
        }

        this.AccumulateTokens(inputTokens, outputTokens, cachedInputTokens, cacheWriteTokens, reasoningTokens);
    }

    /// <summary>
    ///     Records the estimated USD cost for the tier/model breakdown entry matching
    ///     (<paramref name="category" />, <paramref name="modelId" />), then recomputes the null-aware job
    ///     total and approximation flag. Idempotent: the cost is derived from the entry's cumulative token
    ///     totals, so repeated calls after top-up merges converge on the same value. No-op when no matching
    ///     entry exists yet.
    /// </summary>
    /// <param name="category">The AI connection category (effort tier) whose entry to update.</param>
    /// <param name="modelId">The effective model deployment name whose entry to update.</param>
    /// <param name="estimatedCostUsd">The estimated USD cost for the entry, or <see langword="null" /> when the model has no configured pricing.</param>
    /// <param name="costIsApproximate">True when the estimate rests on a fallback rate, a missing rate, or estimated token counts.</param>
    public void SetTierCost(
        AiConnectionModelCategory category,
        string modelId,
        decimal? estimatedCostUsd,
        bool costIsApproximate,
        string? logicalModelName = null)
    {
        var index = this.TokenBreakdown.FindIndex(e =>
            e.ConnectionCategory == category &&
            string.Equals(e.ModelId, modelId, StringComparison.Ordinal) &&
            string.Equals(e.LogicalModelName, logicalModelName, StringComparison.Ordinal));

        if (index >= 0)
        {
            this.TokenBreakdown[index] = this.TokenBreakdown[index] with
            {
                EstimatedCostUsd = estimatedCostUsd,
                CostIsApproximate = costIsApproximate,
            };
        }

        this.RecomputeCost();
    }

    /// <summary>
    ///     Recomputes <see cref="TotalEstimatedCostUsd" /> as the null-aware sum of the per-tier costs (null
    ///     when every tier is unpriced) and <see cref="CostIsApproximate" /> as true when any tier is
    ///     approximate or the job mixes priced and unpriced tiers.
    /// </summary>
    private void RecomputeCost()
    {
        decimal? total = null;
        var anyApproximate = false;
        var anyPriced = false;
        var anyUnpriced = false;

        foreach (var entry in this.TokenBreakdown)
        {
            if (entry.EstimatedCostUsd is { } cost)
            {
                total = (total ?? 0m) + cost;
                anyPriced = true;
            }
            else
            {
                anyUnpriced = true;
            }

            if (entry.CostIsApproximate)
            {
                anyApproximate = true;
            }
        }

        this.TotalEstimatedCostUsd = total;
        this.CostIsApproximate = anyApproximate || (anyPriced && anyUnpriced);
    }

    /// <summary>
    ///     Records why a budget held or stopped this job: the binding scope, whether the soft or hard cap was
    ///     reached, the USD threshold, and the scope spend that reached it. Surfaced to operators as the reason.
    ///     The scope, threshold and spend are null where a refusal reached this job without naming the cap
    ///     behind it, and the cap kind alone then says the job was stopped by a budget nothing here can detail.
    /// </summary>
    public void SetBudgetBlock(
        BudgetScopeKind? scope,
        BudgetCapKind capKind,
        decimal? thresholdUsd,
        decimal? spentUsd)
    {
        this.BudgetBlockScope = scope;
        this.BudgetBlockCapKind = capKind;
        this.BudgetBlockThresholdUsd = thresholdUsd;
        this.BudgetBlockSpentUsd = spentUsd;
    }

    /// <summary>
    ///     Records why review admission refused this job. The reason is written in the words an author reads on
    ///     the pull request, because it is posted there as well as shown in the review record.
    /// </summary>
    /// <param name="reason">Why review admission refused this job.</param>
    /// <param name="policyFingerprint">
    ///     The client's admission bounds as they stood at the refusal, so a later trigger can tell whether they
    ///     have changed since.
    /// </param>
    public void SetAdmissionRefusal(string reason, string? policyFingerprint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        this.AdmissionRefusalReason = reason;
        this.AdmissionPolicyFingerprint = policyFingerprint;
        this.HeldUntil = null;
    }

    /// <summary>
    ///     Records when a job held by review admission becomes admissible again. No reason is stored: a hold is
    ///     not reported on the pull request and resolves on its own.
    /// </summary>
    public void SetAdmissionHold(DateTimeOffset heldUntil)
    {
        this.HeldUntil = heldUntil;
        this.AdmissionRefusalReason = null;
    }

    /// <summary>Clears an admission hold, which returns the job to the queue.</summary>
    public void ClearAdmissionHold()
    {
        this.HeldUntil = null;
    }

    /// <summary>
    ///     Records the lease stamped onto this job by a claim. The claim itself is a single conditional
    ///     database update, so this exists for readers, in-memory stores, and tests rather than as the write
    ///     path a live claim takes.
    /// </summary>
    /// <param name="owner">Identity of the claiming party.</param>
    /// <param name="generation">The generation the claim assigned.</param>
    /// <param name="expiresAt">When the lease expires.</param>
    /// <param name="lastHeartbeatAt">When the lease was last renewed; the claim counts as the first renewal.</param>
    public void ApplyLease(string owner, int generation, DateTimeOffset expiresAt, DateTimeOffset lastHeartbeatAt)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new ArgumentException("Lease owner required.", nameof(owner));
        }

        if (generation < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(generation), "A claimed lease starts at generation 1.");
        }

        this.LeaseOwner = owner;
        this.LeaseGeneration = generation;
        this.LeaseExpiresAt = expiresAt;
        this.LastHeartbeatAt = lastHeartbeatAt;
    }

    /// <summary>
    ///     Clears the lease, leaving the generation intact so a party still holding it stays recognisably
    ///     stale. Called when the job reaches a terminal state and when a lease is released gracefully.
    /// </summary>
    public void ClearLease()
    {
        this.LeaseOwner = null;
        this.LeaseExpiresAt = null;
        this.LastHeartbeatAt = null;
    }

    /// <summary>
    ///     Records that this job's lease expired and it was taken back for another attempt. Reclaims are
    ///     counted; a graceful release is not, because a deploy or a scale-in says nothing about whether the
    ///     job itself is healthy.
    /// </summary>
    /// <param name="reclaimedAt">When the reclaim happened.</param>
    public void RecordReclaim(DateTimeOffset reclaimedAt)
    {
        this.ConsecutiveReclaimCount++;
        this.TotalReclaimCount++;
        this.LastReclaimedAt = reclaimedAt;
        this.ClearLease();
    }

    /// <summary>
    ///     Records that this job has completed new per-file work, which clears the run of interruptions
    ///     against it. Progress is the difference between a job that keeps being interrupted and a job that
    ///     cannot get anywhere.
    /// </summary>
    public void ResetConsecutiveReclaims()
    {
        this.ConsecutiveReclaimCount = 0;
    }

    /// <summary>Records that publication has begun, which makes the job unreclaimable until it finishes.</summary>
    public void MarkPublishingStarted(DateTimeOffset startedAt)
    {
        this.PublishingStartedAt = startedAt;
    }

    /// <summary>Records that publication has finished, one way or another.</summary>
    public void ClearPublishing()
    {
        this.PublishingStartedAt = null;
    }

    /// <summary>Records the categorised reason this job failed.</summary>
    public void SetFailureReason(ReviewJobFailureReason reason)
    {
        this.FailureReason = reason;
    }

    /// <summary>Records the AI connection and model used at job-start time.</summary>
    public void SetAiConfig(Guid? connectionId, string? model, float? reviewTemperature = null)
    {
        this.AiConnectionId = connectionId;
        this.AiModel = model;
        this.ReviewTemperature = reviewTemperature;
    }

    /// <summary>Stores the internal pipeline profile snapshot selected at intake time.</summary>
    public void SetReviewPipelineProfile(string? pipelineProfileId)
    {
        this.ReviewPipelineProfileId = string.IsNullOrWhiteSpace(pipelineProfileId) ? null : pipelineProfileId;
    }

    /// <summary>Captures the client's file review grouping settings for this execution and its retries.</summary>
    public void SetFileReviewGrouping(FileReviewGroupingSettings? settings)
    {
        settings ??= FileReviewGroupingSettings.Default;
        this.GroupFileReviews = settings.Enabled;
        this.GroupFileReviewMaxInputTokens = Math.Clamp(
            settings.MaxInputTokens,
            FileReviewGroupingSettings.MinimumMaxInputTokens,
            FileReviewGroupingSettings.MaximumMaxInputTokens);
    }

    /// <summary>
    ///     Records the count of in-scope changed files after exclusions, computed once at dispatch planning.
    ///     Deterministic per job/iteration, so re-running dispatch on a retry recomputes the same value.
    /// </summary>
    /// <param name="count">The in-scope changed-file count; negative inputs are clamped to zero.</param>
    public void SetInScopeChangedFileCount(int count)
    {
        this.InScopeChangedFileCount = count < 0 ? 0 : count;
    }

    /// <summary>Records how many of this job's files have completed review.</summary>
    /// <param name="count">The reviewed-file count; negative inputs are clamped to zero.</param>
    public void SetReviewedFileCount(int count)
    {
        this.ReviewedFileCount = count < 0 ? 0 : count;
    }

    /// <summary>
    ///     Records that this review was asked for explicitly, so execution reviews the revision even when
    ///     nothing about it has changed since the last review.
    /// </summary>
    /// <param name="allowUnchangedResubmission">Whether the request that created this job was an explicit one.</param>
    public void SetAllowUnchangedResubmission(bool allowUnchangedResubmission)
    {
        this.AllowUnchangedResubmission = allowUnchangedResubmission;
    }

    /// <summary>Records the PR context snapshot captured from ADO at job-creation time.</summary>
    public void SetPrContext(string? title, string? repositoryName, string? sourceBranch, string? targetBranch)
    {
        this.PrTitle = title;
        this.PrRepositoryName = repositoryName;
        this.PrSourceBranch = StripRefsHeads(sourceBranch);
        this.PrTargetBranch = StripRefsHeads(targetBranch);
    }

    /// <summary>Records the author the provider reported for the reviewed pull request.</summary>
    /// <remarks>
    ///     A later fetch of the same pull request overwrites what an earlier one recorded. The author of record
    ///     is the account that opened the pull request at review time, and a pull request does not change
    ///     author, so the two fetches agree in practice.
    /// </remarks>
    /// <param name="author">The author the fetch reported.</param>
    public void SetPullRequestAuthor(PullRequestAuthor author)
    {
        ArgumentNullException.ThrowIfNull(author);

        if (!Equals(author.Host, this.ProviderHost))
        {
            throw new InvalidOperationException("The pull request author must belong to the job's provider host.");
        }

        this.PrAuthorExternalUserId = author.ExternalUserId;
        this.PrAuthorLogin = author.Login;
        this.PrAuthorDisplayName = author.DisplayName;
        this.PrAuthorIsBot = author.IsBot;
    }

    /// <summary>Stores the normalized review target for this job while preserving legacy ADO compatibility fields.</summary>
    public void SetProviderReviewContext(CodeReviewRef codeReview)
    {
        ArgumentNullException.ThrowIfNull(codeReview);

        if (!string.Equals(codeReview.Repository.ExternalRepositoryId, this.RepositoryId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normalized repository reference must match the stored repository identifier.");
        }

        if (codeReview.Number != this.PullRequestId)
        {
            throw new InvalidOperationException("The normalized code review number must match the stored pull request identifier.");
        }

        this.Provider = codeReview.Repository.Host.Provider;
        this.HostBaseUrl = codeReview.Repository.Host.HostBaseUrl;
        this.RepositoryOwnerOrNamespace = codeReview.Repository.OwnerOrNamespace;
        this.RepositoryProjectPath = codeReview.Repository.ProjectPath;
        this.CodeReviewPlatformKind = codeReview.Platform;
        this.ExternalCodeReviewId = codeReview.ExternalReviewId;
    }

    /// <summary>Stores the normalized review revision for this job.</summary>
    public void SetReviewRevision(ReviewRevision? reviewRevision)
    {
        this.RevisionHeadSha = reviewRevision?.HeadSha;
        this.RevisionBaseSha = reviewRevision?.BaseSha;
        this.RevisionStartSha = reviewRevision?.StartSha;
        this.ProviderRevisionId = reviewRevision?.ProviderRevisionId;
        this.ReviewPatchIdentity = reviewRevision?.PatchIdentity;
    }

    /// <summary>Records the ProCursor source scope snapshotted when the job was queued.</summary>
    public void SetProCursorSourceScope(ProCursorSourceScopeMode scopeMode, IReadOnlyList<Guid>? sourceIds)
    {
        this.ProCursorSourceScopeMode = scopeMode;
        this._proCursorSourceIds.Clear();

        if (scopeMode != ProCursorSourceScopeMode.SelectedSources)
        {
            return;
        }

        foreach (var sourceId in sourceIds ?? [])
        {
            if (sourceId == Guid.Empty || this._proCursorSourceIds.Contains(sourceId))
            {
                continue;
            }

            this._proCursorSourceIds.Add(sourceId);
        }
    }

    private static string? StripRefsHeads(string? branch)
    {
        return branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? branch[11..] : branch;
    }

    private static string NormalizeHostBaseUrl(string organizationUrl)
    {
        return new ProviderHostRef(ScmProvider.AzureDevOps, organizationUrl).HostBaseUrl;
    }
}
