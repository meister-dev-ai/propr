// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Data;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Application.Features.Clients.Contracts;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>Copies the selected client-owned configuration in one database write.</summary>
public sealed partial class ClientConfigurationCopyService(
    MeisterProPRDbContext db,
    IAiProviderDriverRegistry providerDrivers,
    ITenantProviderPolicyProvider providerPolicies,
    ILicensingCapabilityService licensing,
    TimeProvider clock,
    ILogger<ClientConfigurationCopyService> logger,
    IProCursorConfigurationNotifier? proCursorNotifier = null) : IClientConfigurationCopyService
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ClientConfigurationSource>?> ListSourcesAsync(Guid clientId, ClientConfigurationCopyAccess access, CancellationToken ct)
    {
        var clients = (await this.EligibleClientsAsync(access, ct)).AsNoTracking();
        if (!await clients.AnyAsync(client => client.Id == clientId, ct))
        {
            return null;
        }

        return await clients.Where(client => client.Id != clientId)
            .OrderBy(client => client.DisplayName).ThenBy(client => client.Id)
            .Select(client => new ClientConfigurationSource(client.Id, client.DisplayName, client.Tenant == null ? null : client.Tenant.DisplayName))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<ClientConfigurationSourceConnections?> GetSourceConnectionsAsync(
        Guid clientId, Guid sourceClientId, ClientConfigurationCopyAccess access, CancellationToken ct)
    {
        var clients = await this.EligibleClientsAsync(access, ct);
        if (clientId == sourceClientId ||
            await clients.CountAsync(client => client.Id == clientId || client.Id == sourceClientId, ct) != 2)
        {
            return null;
        }

        var scm = await db.ClientScmConnections.AsNoTracking().Where(connection => connection.ClientId == sourceClientId)
            .OrderBy(connection => connection.DisplayName).ThenBy(connection => connection.Id)
            .Select(connection => new ClientConfigurationConnection(connection.Id, connection.DisplayName, connection.Provider.ToString()))
            .ToListAsync(ct);
        var ai = await db.AiConnectionProfiles.AsNoTracking().Where(connection => connection.ClientId == sourceClientId)
            .OrderBy(connection => connection.DisplayName).ThenBy(connection => connection.Id)
            .Select(connection => new ClientConfigurationConnection(connection.Id, connection.DisplayName, connection.ProviderKind))
            .ToListAsync(ct);
        return new ClientConfigurationSourceConnections(scm, ai);
    }

    /// <inheritdoc />
    public async Task<ClientConfigurationCopyResult> CopyAsync(
        Guid clientId, ClientConfigurationCopyRequest request, ClientConfigurationCopyAccess access, CancellationToken ct)
    {
        if (request.SourceClientId == Guid.Empty || request.SourceClientId == clientId)
        {
            return new(ClientConfigurationCopyError.InvalidSelection, "Choose another client as the source.");
        }

        if (!(request.ClientSettings || request.ScmConnections || request.AiConnections || request.BudgetSettings ||
              request.ProCursorSettings || request.CodeInsightsSettings || request.AiDefinitions))
        {
            return new(ClientConfigurationCopyError.InvalidSelection, "Select at least one configuration category.");
        }

        var scmIds = request.ScmConnectionIds?.ToHashSet() ?? [];
        var aiIds = request.AiConnectionIds?.ToHashSet() ?? [];
        if (request.ScmConnections != (scmIds.Count > 0) || request.AiConnections != (aiIds.Count > 0))
        {
            return new(ClientConfigurationCopyError.InvalidSelection, "Select at least one connection in each selected connection category.");
        }

        IReadOnlyList<Guid> copiedSourceIds = [];
        try
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
                : null;
            var clients = await this.EligibleClientsAsync(access, ct);
            var source = await clients.AsNoTracking().SingleOrDefaultAsync(client => client.Id == request.SourceClientId, ct);
            var target = await clients.SingleOrDefaultAsync(client => client.Id == clientId, ct);
            if (source is null || target is null)
            {
                return new(ClientConfigurationCopyError.NotFound);
            }

            var now = clock.GetUtcNow();
            var scopes = request.ScmConnections
                ? await this.CopyScmConnectionsAsync(source.Id, target.Id, scmIds, now, ct)
                : new Dictionary<Guid, Guid>();

            IReadOnlyDictionary<Guid, AiConfiguredModelRecord> models = new Dictionary<Guid, AiConfiguredModelRecord>();
            if (request.AiConnections || request.ClientSettings)
            {
                // Serialize with the existing routing writers before inspecting or changing model references.
                await using var routing = await ClientAiRoutingMutation.BeginAsync(db, target.Id, ct);
                if (request.AiConnections)
                {
                    models = await this.CopyAiConnectionsAsync(source, target, aiIds, now, ct);
                }

                if (request.ClientSettings)
                {
                    await this.CopyReviewPassesAsync(source.Id, target, models, ct);
                    CopyClientSettings(source, target, now);
                }
            }

            if (request.BudgetSettings)
            {
                target.MonthlyBudgetSoftCapUsd = source.MonthlyBudgetSoftCapUsd;
                target.MonthlyBudgetHardCapUsd = source.MonthlyBudgetHardCapUsd;
                target.PullRequestBudgetSoftCapUsd = source.PullRequestBudgetSoftCapUsd;
                target.PullRequestBudgetHardCapUsd = source.PullRequestBudgetHardCapUsd;
                target.IncrementBudgetSoftCapUsd = source.IncrementBudgetSoftCapUsd;
                target.IncrementBudgetHardCapUsd = source.IncrementBudgetHardCapUsd;
            }

            if (request.ProCursorSettings)
            {
                copiedSourceIds = await this.CopyProCursorSourcesAsync(source.Id, target.Id, scopes, ct);
            }

            if (request.CodeInsightsSettings)
            {
                target.CodeInsightsCollectionEnabled = source.CodeInsightsCollectionEnabled;
                await this.CopyCodeInsightTagsAsync(source.Id, target.Id, now, ct);
            }

            if (request.AiDefinitions)
            {
                await this.CopyAiDefinitionsAsync(source, target, models, access.ActorUserId, now, ct);
            }

            await this.RecordCopyAsync(source, target, access.ActorUserId, now, ct);
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }
        }
        catch (CopyRejectedException rejected)
        {
            return new(rejected.Error, rejected.Message);
        }
        catch (Exception ex) when (IsConcurrentChange(ex))
        {
            return new(ClientConfigurationCopyError.Conflict, "The configuration changed during the copy. Review the destination and try again.");
        }

        await this.NotifyProCursorAsync(copiedSourceIds, ct);
        return new();
    }

    private async Task NotifyProCursorAsync(IReadOnlyList<Guid> sourceIds, CancellationToken ct)
    {
        if (proCursorNotifier is null)
        {
            return;
        }

        foreach (var sourceId in sourceIds)
        {
            try
            {
                await proCursorNotifier.SourceChangedAsync(sourceId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to invalidate ProCursor configuration for copied source {SourceId}.", sourceId);
            }
        }
    }

    private async Task RecordCopyAsync(ClientRecord source, ClientRecord target, Guid? actorUserId, DateTimeOffset now, CancellationToken ct)
    {
        if (target.TenantId == Guid.Empty)
        {
            return;
        }

        var actor = actorUserId is { } userId && await db.AppUsers.AnyAsync(user => user.Id == userId, ct)
            ? actorUserId
            : null;
        db.TenantAuditEntries.Add(
            new TenantAuditEntryRecord
            {
                Id = Guid.NewGuid(),
                TenantId = target.TenantId,
                ActorUserId = actor,
                EventType = "client.configuration.copied",
                Summary = "Client configuration copied.",
                Detail = source.TenantId == target.TenantId
                    ? $"destinationClientId={target.Id}, sourceClientId={source.Id}"
                    : $"destinationClientId={target.Id}",
                OccurredAt = now,
            });
    }

    private async Task<IQueryable<ClientRecord>> EligibleClientsAsync(ClientConfigurationCopyAccess access, CancellationToken ct)
    {
        var multiTenancyAvailable = await licensing.IsEnabledAsync(PremiumCapabilityKey.MultiTenancy, ct);
        var clients = TenantCatalog.VisibleClients(db.Clients.Where(client => client.WorkStoppedAt == null), multiTenancyAvailable);
        return access.IsPlatformAdmin
            ? clients
            : clients.Where(client => access.ClientIds.Contains(client.Id) && access.TenantIds.Contains(client.TenantId));
    }

    private static void CopyClientSettings(ClientRecord source, ClientRecord target, DateTimeOffset now)
    {
        target.CommentResolutionBehavior = source.CommentResolutionBehavior;
        target.CustomSystemMessage = source.CustomSystemMessage;
        if (target.DefaultReviewPipelineProfileId != source.DefaultReviewPipelineProfileId)
        {
            target.DefaultReviewPipelineProfileId = source.DefaultReviewPipelineProfileId;
            target.DefaultReviewPipelineProfileUpdatedAtUtc = source.DefaultReviewPipelineProfileId is null ? null : now;
        }

        target.ScmCommentPostingEnabled = source.ScmCommentPostingEnabled;
        target.EnableMultiPassUnion = source.EnableMultiPassUnion;
        target.GroupFileReviews = source.GroupFileReviews;
        target.GroupFileReviewMaxInputTokens = source.GroupFileReviewMaxInputTokens;
        target.BaselineReasoningLevel = source.BaselineReasoningLevel;
        target.IncludeLinkedItemsInContext = source.IncludeLinkedItemsInContext;
        target.ReviewEveryIncrementEnabled = source.ReviewEveryIncrementEnabled;
        target.OutputLanguage = source.OutputLanguage;
        target.MinimumSeverityToPost = source.MinimumSeverityToPost;
        target.FindingBadgeStyle = source.FindingBadgeStyle;
        target.AutoResolveSeverities = source.AutoResolveSeverities.ToArray();
        target.WithholdOutOfScopeFindings = source.WithholdOutOfScopeFindings;
        target.MinimumRiskSeverityToPost = source.MinimumRiskSeverityToPost;
        target.FindingTypeDestinations = new Dictionary<string, FindingPostDestination>(source.FindingTypeDestinations);
        target.MaximumFindingsToPost = source.MaximumFindingsToPost;
        target.RequiredRunnerTags = source.RequiredRunnerTags;
        target.AdmissionMaxChangedFiles = source.AdmissionMaxChangedFiles;
        target.AdmissionMaxChangedLines = source.AdmissionMaxChangedLines;
        target.AdmissionMaxDiffBytes = source.AdmissionMaxDiffBytes;
        target.AdmissionMaxReviewsPerPullRequestPerHour = source.AdmissionMaxReviewsPerPullRequestPerHour;
        target.AdmissionMaxRepositoryMegabytes = source.AdmissionMaxRepositoryMegabytes;
    }

    private async Task<Dictionary<Guid, Guid>> CopyScmConnectionsAsync(
        Guid sourceId, Guid targetId, HashSet<Guid> selected, DateTimeOffset now, CancellationToken ct)
    {
        var connections = await db.ClientScmConnections.AsNoTracking().Include(connection => connection.Scopes)
            .Where(connection => connection.ClientId == sourceId && selected.Contains(connection.Id)).ToListAsync(ct);
        if (connections.Count != selected.Count)
        {
            throw InvalidSelection("Select only SCM connections that belong to the source client.");
        }

        var destinationHosts = await db.ClientScmConnections.AsNoTracking().Where(connection => connection.ClientId == targetId)
            .Select(connection => new { connection.Provider, connection.HostBaseUrl }).ToListAsync(ct);
        var hosts = destinationHosts.Select(connection => (connection.Provider, connection.HostBaseUrl)).ToHashSet();
        var scopes = new Dictionary<Guid, Guid>();
        foreach (var connection in connections)
        {
            var host = WithoutUrlCredentials(connection.HostBaseUrl);
            if (!hosts.Add((connection.Provider, host)))
            {
                throw Conflict($"The destination already has an SCM connection for the provider and host of '{connection.DisplayName}'.");
            }

            var copy = new ClientScmConnectionRecord
            {
                Id = Guid.NewGuid(),
                ClientId = targetId,
                Provider = connection.Provider,
                HostBaseUrl = host,
                AuthenticationKind = connection.AuthenticationKind,
                UserName = connection.UserName,
                OAuthTenantId = connection.OAuthTenantId,
                OAuthClientId = connection.OAuthClientId,
                GitHubAppId = connection.GitHubAppId,
                GitHubAppInstallationId = connection.GitHubAppInstallationId,
                DisplayName = connection.DisplayName,
                IsActive = false,
                StoreThreads = connection.StoreThreads,
                StoreDiffs = connection.StoreDiffs,
                RetentionDays = connection.RetentionDays,
                CreatedAt = now,
                UpdatedAt = now,
            };
            foreach (var scope in connection.Scopes)
            {
                var scopeId = Guid.NewGuid();
                scopes.Add(scope.Id, scopeId);
                copy.Scopes.Add(
                    new ClientScmScopeRecord
                    {
                        Id = scopeId,
                        ClientId = targetId,
                        ConnectionId = copy.Id,
                        ScopeType = scope.ScopeType,
                        ExternalScopeId = scope.ExternalScopeId,
                        ScopePath = scope.ScopePath,
                        DisplayName = scope.DisplayName,
                        IsEnabled = scope.IsEnabled,
                        CreatedAt = now,
                        UpdatedAt = now,
                    });
            }

            db.ClientScmConnections.Add(copy);
        }

        return scopes;
    }

    private async Task<IReadOnlyList<Guid>> CopyProCursorSourcesAsync(
        Guid sourceId, Guid targetId, IReadOnlyDictionary<Guid, Guid> copiedScopes, CancellationToken ct)
    {
        var sources = await db.ProCursorKnowledgeSources.AsNoTracking().Include(source => source.TrackedBranches)
            .Where(source => source.ClientId == sourceId).ToListAsync(ct);
        if (sources.Count == 0)
        {
            return [];
        }

        var existing = await db.ProCursorKnowledgeSources.AsNoTracking()
            .Where(source => source.ClientId == targetId).ToListAsync(ct);
        var coordinates = existing.Select(SourceCoordinates).ToHashSet();
        var copiedIds = new List<Guid>(sources.Count);
        foreach (var source in sources)
        {
            if (!coordinates.Add(SourceCoordinates(source)))
            {
                throw Conflict($"The destination already has a ProCursor source with the coordinates of '{source.DisplayName}'.");
            }

            var scopeId = await this.ResolveProCursorScopeAsync(source, targetId, copiedScopes, ct);
            var copy = new ProCursorKnowledgeSource(
                Guid.NewGuid(), targetId, source.DisplayName, source.SourceKind, source.ProviderScopePath,
                source.ProviderProjectKey, source.RepositoryId, source.DefaultBranch, source.RootPath,
                source.IsEnabled, source.SymbolMode, scopeId, source.CanonicalSourceProvider,
                source.CanonicalSourceValue, source.SourceDisplayName);
            foreach (var branch in source.TrackedBranches)
            {
                var copiedBranch = copy.AddTrackedBranch(Guid.NewGuid(), branch.BranchName, branch.RefreshTriggerMode, branch.MiniIndexEnabled);
                copiedBranch.SetEnabled(branch.IsEnabled);
            }

            db.ProCursorKnowledgeSources.Add(copy);
            copiedIds.Add(copy.Id);
        }

        return copiedIds;
    }

    private async Task<Guid?> ResolveProCursorScopeAsync(
        ProCursorKnowledgeSource source, Guid targetId, IReadOnlyDictionary<Guid, Guid> copiedScopes, CancellationToken ct)
    {
        if (source.OrganizationScopeId is not { } sourceScopeId)
        {
            return null;
        }

        if (copiedScopes.TryGetValue(sourceScopeId, out var copiedId))
        {
            return copiedId;
        }

        var matches = await (
            from original in db.ClientScmScopes
            from candidate in db.ClientScmScopes
            where original.Id == sourceScopeId && original.ClientId == source.ClientId && candidate.ClientId == targetId &&
                  original.ExternalScopeId == candidate.ExternalScopeId && original.ScopeType == candidate.ScopeType &&
                  original.Connection!.Provider == candidate.Connection!.Provider &&
                  original.Connection.HostBaseUrl == candidate.Connection.HostBaseUrl
            select candidate.Id).Take(2).ToListAsync(ct);
        return matches.Count == 1
            ? matches[0]
            : throw Conflict($"Select the SCM connection for ProCursor source '{source.DisplayName}', or configure one matching scope on the destination.");
    }

    private static (ProCursorSourceKind, string, string, string, string?) SourceCoordinates(ProCursorKnowledgeSource source) =>
        (source.SourceKind, source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId, source.RootPath);

    private async Task CopyCodeInsightTagsAsync(Guid sourceId, Guid targetId, DateTimeOffset now, CancellationToken ct)
    {
        var tags = await db.CodeInsightCustomTags.AsNoTracking().Where(tag => tag.ClientId == sourceId).ToListAsync(ct);
        var existing = await db.CodeInsightCustomTags.AsNoTracking().Where(tag => tag.ClientId == targetId).ToDictionaryAsync(tag => tag.Slug, ct);
        foreach (var tag in tags)
        {
            if (existing.TryGetValue(tag.Slug, out var current))
            {
                if (current.DisplayName != tag.DisplayName || current.Definition != tag.Definition || current.IsActive != tag.IsActive)
                {
                    throw Conflict($"The destination already has a custom finding type '{tag.Slug}' with a different label, definition, or retirement status.");
                }

                continue;
            }

            db.CodeInsightCustomTags.Add(
                new CodeInsightCustomTag
                {
                    Id = Guid.NewGuid(),
                    ClientId = targetId,
                    Slug = tag.Slug,
                    DisplayName = tag.DisplayName,
                    Definition = tag.Definition,
                    RetiredAt = tag.IsActive ? null : now,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
        }
    }

    private static bool IsConcurrentChange(Exception exception) =>
        exception is DbUpdateConcurrencyException ||
        (exception as PostgresException ?? exception.InnerException as PostgresException) is
        {
            SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.SerializationFailure
            or PostgresErrorCodes.DeadlockDetected
        };

    private static CopyRejectedException InvalidSelection(string message) => new(ClientConfigurationCopyError.InvalidSelection, message);

    private static CopyRejectedException Conflict(string message) => new(ClientConfigurationCopyError.Conflict, message);

    private sealed class CopyRejectedException(ClientConfigurationCopyError error, string message) : Exception(message)
    {
        public ClientConfigurationCopyError Error { get; } = error;
    }
}
