// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>
///     The changes to the settings of a client that one update applies. A property that is <see langword="null" />
///     leaves the stored value unchanged. A group that is replaced as a whole, such as the budget caps or the admission
///     bounds, can clear a single value with a null inside the group. <see cref="MaximumFindingsToPost" /> is the
///     exception: <see cref="UpdateMaximumFindingsToPost" /> decides whether it changes, and a null limit then clears it.
/// </summary>
public sealed record ClientChangeDto
{
    /// <summary>When non-null, sets the active flag.</summary>
    public bool? IsActive { get; init; }

    /// <summary>When non-null, replaces the display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>When non-null, sets the comment resolution behavior.</summary>
    public CommentResolutionBehavior? CommentResolutionBehavior { get; init; }

    /// <summary>
    ///     When non-null, updates the custom AI system message. An empty string clears an existing value, so the stored
    ///     value becomes <see langword="null" />.
    /// </summary>
    public string? CustomSystemMessage { get; init; }

    /// <summary>
    ///     When non-null, updates the default review pipeline profile for newly submitted jobs. An empty string clears an
    ///     existing value, so the stored value becomes <see langword="null" />.
    /// </summary>
    public string? DefaultReviewPipelineProfileId { get; init; }

    /// <summary>When non-null, sets whether new review comments are posted back to SCM.</summary>
    public bool? ScmCommentPostingEnabled { get; init; }

    /// <summary>When non-null, sets whether multi-pass union generation runs for new reviews.</summary>
    public bool? EnableMultiPassUnion { get; init; }

    /// <summary>When non-null, sets whether linked work items and issues are included in the review context.</summary>
    public bool? IncludeLinkedItemsInContext { get; init; }

    /// <summary>
    ///     When non-null, replaces the client's ordered review-pass list as a whole. An empty list clears it. Each entry
    ///     binds one additional multi-pass union pass to a configured model.
    /// </summary>
    public IReadOnlyList<ReviewPassDto>? ReviewPasses { get; init; }

    /// <summary>
    ///     When non-null, sets the client-level reasoning level for the implicit tier baseline review pass. An empty
    ///     string clears it. The baseline pass uses it when neither the purpose assignment nor the logical model of the
    ///     file's tier sets a level.
    /// </summary>
    public string? BaselineReasoningLevel { get; init; }

    /// <summary>
    ///     When non-null, replaces the client's USD budget caps as a whole. Each cap within it may be null to clear that
    ///     limit, because a null property of this change leaves a value unchanged and cannot clear a single cap.
    /// </summary>
    public BudgetConfigDto? BudgetConfig { get; init; }

    /// <summary>When non-null, sets the minimum severity a finding needs for its comment to be posted to the SCM provider.</summary>
    public CommentSeverity? MinimumSeverityToPost { get; init; }

    /// <summary>
    ///     When non-null, replaces the set of severities whose comments are posted already resolved. An empty list clears
    ///     it.
    /// </summary>
    public IReadOnlyList<CommentSeverity>? AutoResolveSeverities { get; init; }

    /// <summary>When non-null, sets whether the client collects Code Insights from its reviews.</summary>
    public bool? CodeInsightsCollectionEnabled { get; init; }

    /// <summary>When non-null, sets the IETF BCP 47 language tag ProPR writes this client's reviewer-facing prose in.</summary>
    public string? OutputLanguage { get; init; }

    /// <summary>
    ///     When non-null, sets whether an automatic trigger reviews every pushed update to a pull request. Otherwise it
    ///     reviews only the first revision it sees.
    /// </summary>
    public bool? ReviewEveryIncrementEnabled { get; init; }

    /// <summary>
    ///     When non-null, sets whether findings in pre-existing code outside the pull request's changed lines are kept off
    ///     the pull request. They remain in the persisted review result either way.
    /// </summary>
    public bool? WithholdOutOfScopeFindings { get; init; }

    /// <summary>
    ///     When non-null, replaces the admission bounds as a whole. A null bound inside it clears that bound.
    /// </summary>
    public ReviewAdmissionPolicyDto? AdmissionPolicy { get; init; }

    /// <summary>When non-null, sets the metadata badge style for SCM finding comments.</summary>
    public FindingBadgeStyle? FindingBadgeStyle { get; init; }

    /// <summary>When non-null, sets the lowest assessed risk a finding needs to be posted to the pull request.</summary>
    public FindingRiskSeverity? MinimumRiskSeverityToPost { get; init; }

    /// <summary>
    ///     When non-null, sets the listed core finding types to <see cref="FindingPostDestination.ReviewOnly" />, and posts
    ///     every other type that had that destination as a comment again. A listed type that did not have that
    ///     destination before loses its keys with a qualifier, and a listed type that had it keeps them, so writing back
    ///     the list that was read changes nothing. Other entries of the destination map stay as they are. The property
    ///     serves API consumers that write the list of finding types that are not posted.
    /// </summary>
    public IReadOnlyList<string>? WithheldFindingTypes { get; init; }

    /// <summary>
    ///     When non-null, replaces the destination per finding type. Keys are core type slugs or core type slugs with a
    ///     qualifier. An empty map posts every finding as a comment.
    /// </summary>
    public IReadOnlyDictionary<string, FindingPostDestination>? FindingTypeDestinations { get; init; }

    /// <summary>
    ///     The largest number of findings posted as comments on one pull request, or <see langword="null" /> for no limit.
    ///     Applied only when <see cref="UpdateMaximumFindingsToPost" /> is <see langword="true" />.
    /// </summary>
    public int? MaximumFindingsToPost { get; init; }

    /// <summary>
    ///     Whether <see cref="MaximumFindingsToPost" /> replaces the stored limit. A <see langword="null" /> limit cannot
    ///     mean "unchanged" here, because it clears the limit.
    /// </summary>
    public bool UpdateMaximumFindingsToPost { get; init; }

    /// <summary>When non-null, sets whether related files are reviewed together.</summary>
    public bool? GroupFileReviews { get; init; }

    /// <summary>When non-null, sets the input token limit of a group of files.</summary>
    public int? GroupFileReviewMaxInputTokens { get; init; }
}
