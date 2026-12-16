// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Admin CRUD operations for managing clients.</summary>
public interface IClientAdminService
{
    /// <summary>Returns all clients ordered by creation date descending.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ClientDto>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Returns a single client by ID, or <c>null</c> if not found.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ClientDto?> GetByIdAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Creates a new active client and returns its data.</summary>
    /// <param name="tenantId">Tenant that owns the client.</param>
    /// <param name="displayName">Human-readable name for the client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ClientDto> CreateAsync(Guid tenantId, string displayName, CancellationToken ct = default);

    /// <summary>
    ///     Applies partial updates to a client.
    ///     Returns the updated client, or <c>null</c> if not found.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="change">
    ///     The changes to apply. A property that is <see langword="null" /> leaves the stored value unchanged. The
    ///     maximum number of findings to post is the exception: <see cref="ClientChangeDto.UpdateMaximumFindingsToPost" />
    ///     decides whether it changes, and a <see langword="null" /> limit then clears it.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<ClientDto?> PatchAsync(Guid clientId, ClientChangeDto change, CancellationToken ct = default);

    /// <summary>Returns <c>true</c> when a client with <paramref name="clientId" /> exists.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> ExistsAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns clients with the given IDs. Silently omits IDs that do not exist.</summary>
    /// <param name="ids">Collection of client identifiers to look up.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ClientDto>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default);

    /// <summary>Returns the most recent provider-connection audit entries for the given client.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="take">Maximum number of entries to return.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProviderConnectionAuditEntryDto>> GetProviderConnectionAuditTrailAsync(
        Guid clientId,
        int take = 20,
        CancellationToken ct = default);

    /// <summary>Returns the published selectable review pipeline profiles for client administration.</summary>
    Task<IReadOnlyList<ReviewPipelineProfile>> GetSelectableReviewPipelineProfilesAsync(CancellationToken ct = default);
}
