// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>
///     Configures a substitute <see cref="IClientRegistry" /> for tests that set the review settings of a client through
///     the methods that read one setting each.
/// </summary>
public static class ClientRegistrySubstitutes
{
    /// <summary>
    ///     Makes <see cref="IClientRegistry.GetReviewSettingsAsync" /> answer with the values that the single-setting
    ///     methods of the substitute return at the time of the call. A test that configures those methods then reaches a
    ///     service that reads the settings together.
    /// </summary>
    /// <param name="registry">The substitute.</param>
    /// <returns>The same substitute.</returns>
    public static IClientRegistry ServeReviewSettingsFromSingleReads(this IClientRegistry registry)
    {
        registry.GetReviewSettingsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => ComposeAsync(registry, call.ArgAt<Guid>(0), call.ArgAt<CancellationToken>(1)));
        return registry;
    }

    private static async Task<ClientReviewSettings> ComposeAsync(IClientRegistry registry, Guid clientId, CancellationToken ct)
    {
        return new ClientReviewSettings(
            new ClientReviewBehaviourSettings(
                await registry.GetCustomSystemMessageAsync(clientId, ct),
                await registry.GetOutputLanguageAsync(clientId, ct),
                await registry.GetMultiPassUnionEnabledAsync(clientId, ct),
                await registry.GetIncludeLinkedItemsInContextEnabledAsync(clientId, ct),
                await registry.GetReviewPassesAsync(clientId, ct) ?? [],
                await registry.GetBaselineReasoningLevelAsync(clientId, ct),
                await registry.GetCommentResolutionBehaviorAsync(clientId, ct),
                await registry.GetCodeInsightsCollectionEnabledAsync(clientId, ct),
                await registry.GetReviewEveryIncrementEnabledAsync(clientId, ct),
                await registry.GetDefaultReviewPipelineProfileIdAsync(clientId, ct)),
            new ClientPublicationSettings(
                await registry.GetScmCommentPostingEnabledAsync(clientId, ct),
                await registry.GetMinimumSeverityToPostAsync(clientId, ct),
                await registry.GetWithholdOutOfScopeFindingsAsync(clientId, ct),
                await registry.GetMinimumRiskSeverityToPostAsync(clientId, ct),
                await registry.GetFindingTypeDestinationsAsync(clientId, ct) ?? FindingPostDestinationMap.Default,
                await registry.GetMaximumFindingsToPostAsync(clientId, ct),
                await registry.GetFindingBadgeStyleAsync(clientId, ct),
                await registry.GetAutoResolveSeveritiesAsync(clientId, ct) ?? []),
            await registry.GetReviewAdmissionPolicyAsync(clientId, ct) ?? ReviewAdmissionPolicy.None,
            await registry.GetTenantReviewLimitsAsync(clientId, ct) ?? TenantReviewLimits.None,
            await registry.GetFileReviewGroupingSettingsAsync(clientId, ct) ?? FileReviewGroupingSettings.Default);
    }
}
