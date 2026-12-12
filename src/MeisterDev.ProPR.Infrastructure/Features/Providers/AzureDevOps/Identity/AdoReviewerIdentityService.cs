// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;

internal sealed class AdoReviewerIdentityService(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    IIdentityResolver identityResolver) : IReviewerIdentityService
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public async Task<IReadOnlyList<ReviewerIdentity>> ResolveCandidatesAsync(
        Guid clientId,
        ProviderHostRef host,
        string searchText,
        Guid? connectionId = null,
        CancellationToken ct = default)
    {
        EnsureAzureDevOps(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(searchText);

        var matchingScopes = connectionId.HasValue
            ? (await scopeRepository.GetByConnectionIdAsync(clientId, connectionId.Value, ct))
            .Where(scope => string.Equals(scope.ScopeType, "organization", StringComparison.OrdinalIgnoreCase))
            .Where(scope => scope.IsEnabled)
            .ToList()
            : (await ResolveOrganizationScopesAsync(
                connectionRepository,
                scopeRepository,
                clientId,
                host,
                ct))
            .Where(scope => scope.IsEnabled)
            .ToList();

        var identities = new Dictionary<string, ReviewerIdentity>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in matchingScopes)
        {
            var organizationUrl = NormalizeOrganizationUrl(scope.ScopePath);
            var credentials = await ResolveScopeCredentialsAsync(connectionRepository, scope, ct);
            EnsureRuntimeCredentialsAvailable(organizationUrl, credentials);
            var resolvedIdentities = await identityResolver.ResolveAsync(
                organizationUrl,
                searchText,
                clientId,
                scope.ConnectionId,
                ct);
            foreach (var resolvedIdentity in resolvedIdentities)
            {
                identities.TryAdd(
                    resolvedIdentity.Id.ToString("D"),
                    new ReviewerIdentity(
                        host,
                        resolvedIdentity.Id.ToString("D"),
                        resolvedIdentity.DisplayName,
                        resolvedIdentity.DisplayName,
                        false));
            }
        }

        return identities.Values.ToList().AsReadOnly();
    }
}
