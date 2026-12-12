// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>Resolves the credentials of the Azure DevOps connection that a read names, for one organization.</summary>
internal static class AdoSelectedConnection
{
    /// <summary>Returns the organization address and the credentials of the selected connection.</summary>
    /// <param name="connectionRepository">The connections of the clients.</param>
    /// <param name="scopeRepository">The scopes of the connections.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="host">The Azure DevOps host.</param>
    /// <param name="context">The selected connection and the organization address.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The connection is unavailable for the organization.</exception>
    /// <remarks>
    ///     A connection to the host root reaches every organization of the host, so the organization of the context has to
    ///     be an enabled scope of that connection, as review discovery requires.
    /// </remarks>
    public static async Task<(string OrganizationUrl, AdoConnectionCredentials Credentials)> ResolveAsync(
        IClientScmConnectionRepository connectionRepository,
        IClientScmScopeRepository scopeRepository,
        Guid clientId,
        ProviderHostRef host,
        ReviewDiscoveryContext context,
        CancellationToken ct)
    {
        var selectedConnection = await ManualReviewDiscoveryCredentials.ResolveAsync(
                connectionRepository, clientId, host, context, new AdoReviewSourcePolicy().IsSelectedScopeCompatible, ct)
            .ConfigureAwait(false);

        if (new Uri(selectedConnection.HostBaseUrl).AbsolutePath == "/")
        {
            var scopes = await scopeRepository.GetByConnectionIdAsync(clientId, selectedConnection.Id, ct).ConfigureAwait(false);
            if (!scopes.Any(scope => scope.ClientId == clientId && scope.ConnectionId == selectedConnection.Id && scope.IsEnabled &&
                                     string.Equals(scope.ScopeType, "organization", StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(scope.ScopePath.TrimEnd('/'), context.ProviderScopePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("The selected connection has no enabled organization scope for this review target.");
            }
        }

        var credentials = ToAdoCredentials(selectedConnection)
                          ?? throw new InvalidOperationException("The selected connection is unavailable for this review target.");
        return (context.ProviderScopePath.TrimEnd('/'), credentials);
    }
}
