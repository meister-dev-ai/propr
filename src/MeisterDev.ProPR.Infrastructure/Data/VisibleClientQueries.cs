// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain;
using MeisterDev.ProPR.Infrastructure.Data.Models;

namespace MeisterDev.ProPR.Infrastructure.Data;

/// <summary>
///     The clients in scope for the installation. The client administration, the configuration copy and the license
///     count apply the same rule, so the rule lives next to the client records and not in one of these features.
/// </summary>
public static class VisibleClientQueries
{
    /// <summary>
    ///     Whether a client belonging to <paramref name="tenantId" /> is in scope for the installation.
    ///     <para>
    ///         Without multi-tenancy only the System tenant is in scope, together with clients that carry no
    ///         tenant at all: those predate tenancy and stay reachable so an upgrade does not hide them.
    ///     </para>
    /// </summary>
    /// <param name="tenantId">The tenant the client belongs to.</param>
    /// <param name="multiTenancyAvailable">Whether the multi-tenancy capability is available.</param>
    /// <returns>Whether the client is visible.</returns>
    public static bool IsClientVisible(Guid tenantId, bool multiTenancyAvailable)
    {
        return multiTenancyAvailable || tenantId == Guid.Empty || SystemTenant.Is(tenantId);
    }

    /// <summary>
    ///     Narrows a client query to the clients in scope for the installation.
    /// </summary>
    /// <remarks>
    ///     The same rule as <see cref="IsClientVisible" />, expressed as a query so a read that has to decide
    ///     over many rows does not load them first. Every surface that lists, counts or resolves clients
    ///     narrows through here, so an installation cannot report holding a client it cannot show.
    /// </remarks>
    /// <param name="clients">The clients to narrow.</param>
    /// <param name="multiTenancyAvailable">Whether the multi-tenancy capability is available.</param>
    /// <returns>The clients in scope.</returns>
    public static IQueryable<ClientRecord> VisibleClients(
        IQueryable<ClientRecord> clients,
        bool multiTenancyAvailable)
    {
        ArgumentNullException.ThrowIfNull(clients);

        return multiTenancyAvailable
            ? clients
            : clients.Where(client => client.TenantId == Guid.Empty || client.TenantId == SystemTenant.Id);
    }
}
