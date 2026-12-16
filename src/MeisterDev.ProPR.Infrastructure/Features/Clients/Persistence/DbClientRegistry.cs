// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>Database-backed provider for per-client review settings.</summary>
/// <remarks>
///     The tenant lookup takes its own short-lived context when a factory is available. Logical-model resolution
///     calls it from the per-file review loop, which reviews several files at once, and the scoped context serves one
///     operation at a time.
/// </remarks>
public sealed class DbClientRegistry(
    MeisterProPRDbContext dbContext,
    IClientScmConnectionRepository connectionRepository,
    IClientReviewerIdentityRepository reviewerIdentityRepository,
    Func<ProviderHostRef, ClientScmConnectionCredentialDto, CancellationToken, Task<ReviewerIdentity?>>?
        deriveReviewerIdentityAsync = null,
    ILogger<DbClientRegistry>? logger = null,
    IDbContextFactory<MeisterProPRDbContext>? contextFactory = null,
    IEnumerable<IScmIdentityPolicy>? identityPolicies = null) : IClientRegistry
{
    private readonly IReadOnlyDictionary<ScmProvider, IScmIdentityPolicy> _identityPolicies =
        (identityPolicies ?? ScmLocalPolicyFactory.CreateIdentityPolicies()).ToDictionary(policy => policy.Provider);

    private readonly Func<ProviderHostRef, ClientScmConnectionCredentialDto, CancellationToken, Task<ReviewerIdentity?>>?
        _deriveReviewerIdentityAsync = deriveReviewerIdentityAsync;

    private readonly ILogger<DbClientRegistry> _logger = logger ?? NullLogger<DbClientRegistry>.Instance;

    /// <inheritdoc />
    public async Task<ReviewerIdentity?> GetReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(host);

        var connection = await connectionRepository.GetOperationalConnectionAsync(clientId, host, ct);
        if (connection is null)
        {
            return null;
        }

        var identity = await reviewerIdentityRepository.GetByConnectionIdAsync(clientId, connection.Id, ct);
        if (identity is null)
        {
            return null;
        }

        return new ReviewerIdentity(
            host,
            identity.ExternalUserId,
            identity.Login,
            identity.DisplayName,
            identity.IsBot);
    }

    /// <inheritdoc />
    public async Task<ReviewerIdentity?> GetEffectiveReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        var configuredIdentity = await this.GetReviewerIdentityAsync(clientId, host, ct);
        if (configuredIdentity is not null)
        {
            return configuredIdentity;
        }

        if (this._deriveReviewerIdentityAsync is null
            || !this._identityPolicies.TryGetValue(host.Provider, out var policy)
            || !policy.CanDeriveAutomaticReviewerIdentity)
        {
            return null;
        }

        var connection = await connectionRepository.GetOperationalConnectionAsync(clientId, host, ct);
        if (connection is null || !policy.IsAutomaticReviewerIdentityEligible(connection.AuthenticationKind))
        {
            return null;
        }

        try
        {
            return await this._deriveReviewerIdentityAsync(host, connection, ct);
        }
        catch (Exception ex)
        {
            var safeHostBaseUrl = host.HostBaseUrl.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
            this._logger.LogWarning(
                ex,
                "Failed to derive GitHub App reviewer identity for client {ClientId} on host {HostBaseUrl}; continuing without fallback reviewer identity.",
                clientId,
                safeHostBaseUrl);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<ClientReviewSettings> GetReviewSettingsAsync(Guid clientId, CancellationToken ct = default)
    {
        // One query reads the client row, the limits of its tenant and its review passes. The tenant values are
        // projected as nullables, so a client whose tenant row is missing reads as a tenant stating no limits.
        var row = await dbContext.Clients
            .AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => new
            {
                c.CustomSystemMessage,
                c.OutputLanguage,
                c.EnableMultiPassUnion,
                c.IncludeLinkedItemsInContext,
                ReviewPasses = c.ReviewPasses
                    .OrderBy(pass => pass.Ordinal)
                    .Select(pass => new ReviewPassSpec(
                        pass.ConfiguredModelId ?? Guid.Empty,
                        pass.Lens,
                        pass.Scope,
                        pass.Shadow,
                        pass.ReasoningLevel,
                        pass.LogicalModelName))
                    .ToList(),
                c.BaselineReasoningLevel,
                c.CommentResolutionBehavior,
                c.CodeInsightsCollectionEnabled,
                c.ReviewEveryIncrementEnabled,
                c.DefaultReviewPipelineProfileId,
                c.ScmCommentPostingEnabled,
                c.MinimumSeverityToPost,
                c.WithholdOutOfScopeFindings,
                c.MinimumRiskSeverityToPost,
                c.FindingTypeDestinations,
                c.MaximumFindingsToPost,
                c.FindingBadgeStyle,
                c.AutoResolveSeverities,
                c.AdmissionMaxChangedFiles,
                c.AdmissionMaxChangedLines,
                c.AdmissionMaxDiffBytes,
                c.AdmissionMaxReviewsPerPullRequestPerHour,
                c.AdmissionMaxRepositoryMegabytes,
                MaxFileSizeBytes = c.Tenant == null ? null : c.Tenant.AiMaxFileSizeBytes,
                MaxStructuralParseBytes = c.Tenant == null ? null : c.Tenant.AiMaxStructuralParseBytes,
                c.GroupFileReviews,
                c.GroupFileReviewMaxInputTokens,
            })
            .FirstOrDefaultAsync(ct);

        if (row is null)
        {
            return ClientReviewSettings.Default;
        }

        return new ClientReviewSettings(
            new ClientReviewBehaviourSettings(
                row.CustomSystemMessage,
                ReviewOutputLanguage.Normalize(row.OutputLanguage),
                row.EnableMultiPassUnion,
                row.IncludeLinkedItemsInContext,
                row.ReviewPasses,
                row.BaselineReasoningLevel,
                row.CommentResolutionBehavior,
                row.CodeInsightsCollectionEnabled,
                row.ReviewEveryIncrementEnabled,
                row.DefaultReviewPipelineProfileId),
            new ClientPublicationSettings(
                row.ScmCommentPostingEnabled,
                row.MinimumSeverityToPost,
                row.WithholdOutOfScopeFindings,
                row.MinimumRiskSeverityToPost,
                row.FindingTypeDestinations ?? FindingPostDestinationMap.Default,
                row.MaximumFindingsToPost,
                Enum.IsDefined(row.FindingBadgeStyle) ? row.FindingBadgeStyle : FindingBadgeStyle.ShieldsIo,
                row.AutoResolveSeverities ?? []),
            new ReviewAdmissionPolicy(
                row.AdmissionMaxChangedFiles,
                row.AdmissionMaxChangedLines,
                row.AdmissionMaxDiffBytes,
                row.AdmissionMaxReviewsPerPullRequestPerHour,
                row.AdmissionMaxRepositoryMegabytes),
            new TenantReviewLimits(row.MaxFileSizeBytes, row.MaxStructuralParseBytes),
            new FileReviewGroupingSettings(row.GroupFileReviews, row.GroupFileReviewMaxInputTokens));
    }

    /// <inheritdoc />
    public async Task<Guid?> GetTenantIdAsync(Guid clientId, CancellationToken ct = default)
    {
        if (contextFactory is null)
        {
            return await ReadTenantIdAsync(dbContext, clientId, ct);
        }

        await using var isolated = await contextFactory.CreateDbContextAsync(ct);
        return await ReadTenantIdAsync(isolated, clientId, ct);
    }

    private static async Task<Guid?> ReadTenantIdAsync(MeisterProPRDbContext context, Guid clientId, CancellationToken ct)
    {
        return await context.Clients
            .AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => (Guid?)c.TenantId)
            .FirstOrDefaultAsync(ct);
    }
}
