// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.ValueObjects;

/// <summary>
///     The review settings of a client at one moment. A review job in the host reads them once at its start, so every
///     stage of the job works with the same values, and a change an administrator saves while the job runs applies to
///     the next job. A job on a runner reads them at dispatch and again for the publication of its result.
/// </summary>
/// <param name="Behaviour">The settings that decide how ProPR reviews and when it starts a review.</param>
/// <param name="Publication">The settings that decide what ProPR posts on the pull request.</param>
/// <param name="Admission">The size bounds the client puts on a review before it starts.</param>
/// <param name="Limits">The per-file byte limits of the client's tenant.</param>
/// <param name="Grouping">The settings for reviewing related files together.</param>
public sealed record ClientReviewSettings(
    ClientReviewBehaviourSettings Behaviour,
    ClientPublicationSettings Publication,
    ReviewAdmissionPolicy Admission,
    TenantReviewLimits Limits,
    FileReviewGroupingSettings Grouping)
{
    /// <summary>The settings of a client that does not exist or stores nothing of its own.</summary>
    public static ClientReviewSettings Default { get; } = new(
        ClientReviewBehaviourSettings.Default,
        ClientPublicationSettings.Default,
        ReviewAdmissionPolicy.None,
        TenantReviewLimits.None,
        FileReviewGroupingSettings.Default);
}

/// <summary>The settings of a client that decide how ProPR reviews and when it starts a review.</summary>
/// <param name="CustomSystemMessage">The client's own text for the system prompt, or null.</param>
/// <param name="OutputLanguage">The language of the review text as an IETF BCP 47 tag.</param>
/// <param name="EnableMultiPassUnion">Whether the review runs the additional review passes and unites their findings.</param>
/// <param name="IncludeLinkedItemsInContext">Whether the work items linked to the pull request are part of the review context.</param>
/// <param name="ReviewPasses">The additional review passes in their configured order.</param>
/// <param name="BaselineReasoningLevel">The reasoning level of the baseline review pass, or null.</param>
/// <param name="CommentResolutionBehavior">How ProPR answers when a reviewer resolves one of its threads.</param>
/// <param name="CodeInsightsCollectionEnabled">Whether the client collects Code Insights from its reviews.</param>
/// <param name="ReviewEveryIncrementEnabled">Whether an automatic trigger reviews every pushed update of a pull request.</param>
/// <param name="DefaultReviewPipelineProfileId">The review pipeline profile of a new job, or null.</param>
public sealed record ClientReviewBehaviourSettings(
    string? CustomSystemMessage,
    string OutputLanguage,
    bool EnableMultiPassUnion,
    bool IncludeLinkedItemsInContext,
    IReadOnlyList<ReviewPassSpec> ReviewPasses,
    string? BaselineReasoningLevel,
    CommentResolutionBehavior CommentResolutionBehavior,
    bool CodeInsightsCollectionEnabled,
    bool ReviewEveryIncrementEnabled,
    string? DefaultReviewPipelineProfileId)
{
    /// <summary>
    ///     The behaviour of a client that does not exist. Thread interaction is switched off for it, so ProPR neither
    ///     resolves nor answers threads on behalf of a client it cannot find. A newly created client starts with
    ///     <see cref="Domain.Enums.CommentResolutionBehavior.Silent" /> from its stored default.
    /// </summary>
    public static ClientReviewBehaviourSettings Default { get; } = new(
        null,
        ReviewOutputLanguage.Default,
        false,
        true,
        [],
        null,
        CommentResolutionBehavior.Disabled,
        false,
        false,
        null);
}

/// <summary>The settings of a client that decide what ProPR posts on the pull request.</summary>
/// <param name="ScmCommentPostingEnabled">
///     Whether ProPR posts review comments on the pull request. The publication reads this value again before it
///     posts, so an operator who switches posting off stops a running job from posting.
/// </param>
/// <param name="MinimumSeverityToPost">The lowest severity a finding needs for its comment to be posted.</param>
/// <param name="WithholdOutOfScopeFindings">Whether findings outside the changed lines stay off the pull request.</param>
/// <param name="MinimumRiskSeverityToPost">The lowest assessed risk a finding needs for its comment to be posted.</param>
/// <param name="FindingTypeDestinations">The destination of each finding type, as <see cref="FindingPostDestinationMap" /> describes.</param>
/// <param name="MaximumFindingsToPost">The largest number of findings posted as comments on one pull request, or null for no limit.</param>
/// <param name="FindingBadgeStyle">The style of the badges in a posted finding.</param>
/// <param name="AutoResolveSeverities">The severities whose posted threads ProPR resolves with a note.</param>
public sealed record ClientPublicationSettings(
    bool ScmCommentPostingEnabled,
    CommentSeverity MinimumSeverityToPost,
    bool WithholdOutOfScopeFindings,
    FindingRiskSeverity MinimumRiskSeverityToPost,
    IReadOnlyDictionary<string, FindingPostDestination> FindingTypeDestinations,
    int? MaximumFindingsToPost,
    FindingBadgeStyle FindingBadgeStyle,
    IReadOnlyList<CommentSeverity> AutoResolveSeverities)
{
    /// <summary>The publication settings of a client that does not exist: ProPR posts every finding up to the default limit.</summary>
    public static ClientPublicationSettings Default { get; } = new(
        true,
        CommentSeverity.Info,
        false,
        FindingRiskSeverity.Low,
        FindingPostDestinationMap.Default,
        FindingPostLimit.Default,
        FindingBadgeStyle.ShieldsIo,
        []);
}
