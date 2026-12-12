// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>
///     Carries client data across the Application/Infrastructure boundary. The secret key and SCM client secret are
///     never included.
/// </summary>
public sealed record ClientDto(
    Guid Id,
    string DisplayName,
    bool IsActive,
    DateTimeOffset CreatedAt,
    CommentResolutionBehavior CommentResolutionBehavior,
    string? CustomSystemMessage,
    string? DefaultReviewPipelineProfileId,
    DateTimeOffset? DefaultReviewPipelineProfileUpdatedAtUtc,
    bool ScmCommentPostingEnabled,
    bool EnableMultiPassUnion = false,
    bool IncludeLinkedItemsInContext = true,
    IReadOnlyList<ReviewPassDto>? ReviewPasses = null,
    string? BaselineReasoningLevel = null,
    Guid? TenantId = null,
    string? TenantSlug = null,
    string? TenantDisplayName = null,
    BudgetConfigDto? BudgetConfig = null,
    CommentSeverity MinimumSeverityToPost = CommentSeverity.Info,
    IReadOnlyList<CommentSeverity>? AutoResolveSeverities = null,
    bool CodeInsightsCollectionEnabled = false,
    string OutputLanguage = ReviewOutputLanguage.Default,
    bool ReviewEveryIncrementEnabled = false,
    bool WithholdOutOfScopeFindings = false,
    ReviewAdmissionPolicyDto? AdmissionPolicy = null,
    FindingBadgeStyle FindingBadgeStyle = FindingBadgeStyle.ShieldsIo,
    FindingRiskSeverity MinimumRiskSeverityToPost = FindingRiskSeverity.Low,
    IReadOnlyDictionary<string, FindingPostDestination>? FindingTypeDestinations = null,
    int? MaximumFindingsToPost = FindingPostLimit.Default,
    bool GroupFileReviews = false,
    int GroupFileReviewMaxInputTokens = FileReviewGroupingSettings.DefaultMaxInputTokens)
{
    /// <summary>
    ///     The destination per finding type, keyed by core type slug or by core type slug with a qualifier. A client
    ///     without a stored map has the default map, which lists requests for missing tests and documentation in the
    ///     review summary and posts every other finding as a comment.
    /// </summary>
    public IReadOnlyDictionary<string, FindingPostDestination> FindingTypeDestinationsOrDefault =>
        this.FindingTypeDestinations ?? FindingPostDestinationMap.Default;

    /// <summary>
    ///     The core finding types whose findings are neither posted nor listed, which is every type whose key alone has
    ///     the destination <see cref="FindingPostDestination.ReviewOnly" />. Empty when no type has it.
    /// </summary>
    public IReadOnlyList<string> WithheldFindingTypesOrEmpty =>
        FindingPostDestinationMap.ReviewOnlyTypes(this.FindingTypeDestinationsOrDefault);

    /// <summary>The ordered review-pass list, or an empty list when none are configured.</summary>
    public IReadOnlyList<ReviewPassDto> ReviewPassesOrEmpty => this.ReviewPasses ?? [];

    /// <summary>The client's budget caps, or an all-null (uncapped) config when none are stored.</summary>
    public BudgetConfigDto BudgetConfigOrEmpty => this.BudgetConfig ?? new BudgetConfigDto();

    /// <summary>The client's admission bounds, or an all-null (unbounded) policy when none are stored.</summary>
    public ReviewAdmissionPolicyDto AdmissionPolicyOrEmpty => this.AdmissionPolicy ?? new ReviewAdmissionPolicyDto();

    /// <summary>The severities posted already resolved, or an empty list when none are configured.</summary>
    public IReadOnlyList<CommentSeverity> AutoResolveSeveritiesOrEmpty => this.AutoResolveSeverities ?? [];
}

/// <summary>
///     A client's review admission bounds. Every bound is optional; a null bound means that dimension is
///     unbounded. A review measured past a bound is refused before any model call, with the measured value and
///     the bound named in the notice posted on the pull request. The reviews-per-hour bound holds a job instead
///     of refusing it, and releases it once the window has passed.
/// </summary>
public sealed record ReviewAdmissionPolicyDto(
    int? MaxChangedFiles = null,
    int? MaxChangedLines = null,
    int? MaxDiffBytes = null,
    int? MaxReviewsPerPullRequestPerHour = null,
    int? MaxRepositoryMegabytes = null);

/// <summary>
///     A client's USD budget caps. Every value is optional; a null cap means no limit. Monthly-client and per-PR
///     soft caps stop admitting new jobs; the increment soft cap instead stops a running job from scanning further
///     files and concludes it with a synthesis. Hard caps apply to all three scopes and cut further model calls.
/// </summary>
public sealed record BudgetConfigDto(
    decimal? MonthlySoftCapUsd = null,
    decimal? MonthlyHardCapUsd = null,
    decimal? PullRequestSoftCapUsd = null,
    decimal? PullRequestHardCapUsd = null,
    decimal? IncrementSoftCapUsd = null,
    decimal? IncrementHardCapUsd = null);

/// <summary>
///     One entry in a client's ordered review-pass list: an additional multi-pass union pass bound to a configured
///     model, with an optional specialist lens, an optional scope, and a shadow flag. <see cref="Ordinal" /> is the
///     zero-based position after the implicit tier baseline pass; <see cref="Lens" /> is <see langword="null" /> for an
///     ordinary resample pass; <see cref="Scope" /> is <see langword="null" /> for the per-file default; <see
///     cref="Shadow" /> is additive metadata the runtime does not act on yet.
/// </summary>
public sealed record ReviewPassDto(
    int Ordinal,
    Guid ConfiguredModelId,
    string? Lens = null,
    string? Scope = null,
    bool Shadow = false,
    string? ReasoningLevel = null,
    string? LogicalModelName = null);
