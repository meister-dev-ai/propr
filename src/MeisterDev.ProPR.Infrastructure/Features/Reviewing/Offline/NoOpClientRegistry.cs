// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     Offline placeholder for client-scoped review settings when live provider state is unavailable.
/// </summary>
public sealed class NoOpClientRegistry : IClientRegistry
{
    public Task<ReviewerIdentity?> GetReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        return Task.FromResult<ReviewerIdentity?>(null);
    }

    public Task<ReviewerIdentity?> GetEffectiveReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        return Task.FromResult<ReviewerIdentity?>(null);
    }

    public Task<ClientReviewSettings> GetReviewSettingsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(ClientReviewSettings.Default);
    }

    public Task<CommentResolutionBehavior> GetCommentResolutionBehaviorAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(CommentResolutionBehavior.Silent);
    }

    public Task<string?> GetCustomSystemMessageAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<string?>(null);
    }

    public Task<string> GetOutputLanguageAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(ReviewOutputLanguage.Default);
    }

    public Task<bool> GetScmCommentPostingEnabledAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(true);
    }

    public Task<bool> GetMultiPassUnionEnabledAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<FileReviewGroupingSettings> GetFileReviewGroupingSettingsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(FileReviewGroupingSettings.Default);
    }

    public Task<bool> GetCodeInsightsCollectionEnabledAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<bool> GetIncludeLinkedItemsInContextEnabledAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(true);
    }

    public Task<bool> GetReviewEveryIncrementEnabledAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<FindingBadgeStyle> GetFindingBadgeStyleAsync(Guid clientId, CancellationToken ct = default) => Task.FromResult(FindingBadgeStyle.ShieldsIo);

    public Task<CommentSeverity> GetMinimumSeverityToPostAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(CommentSeverity.Info);
    }

    public Task<IReadOnlyList<CommentSeverity>> GetAutoResolveSeveritiesAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<CommentSeverity>>([]);
    }

    public Task<bool> GetWithholdOutOfScopeFindingsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(false);
    }

    public Task<FindingRiskSeverity> GetMinimumRiskSeverityToPostAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(FindingRiskSeverity.Low);
    }

    public Task<IReadOnlyDictionary<string, FindingPostDestination>> GetFindingTypeDestinationsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(FindingPostDestinationMap.Default);
    }

    public Task<int?> GetMaximumFindingsToPostAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<int?>(FindingPostLimit.Default);
    }

    public Task<IReadOnlyList<ReviewPassSpec>> GetReviewPassesAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ReviewPassSpec>>([]);
    }

    public Task<string?> GetBaselineReasoningLevelAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<string?>(null);
    }

    public Task<string?> GetDefaultReviewPipelineProfileIdAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<string?>(null);
    }

    public Task<Guid?> GetTenantIdAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<Guid?>(null);
    }

    public Task<ReviewAdmissionPolicy> GetReviewAdmissionPolicyAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(ReviewAdmissionPolicy.None);
    }

    public Task<TenantReviewLimits> GetTenantReviewLimitsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(TenantReviewLimits.None);
    }
}
