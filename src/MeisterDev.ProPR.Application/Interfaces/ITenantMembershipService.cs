// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Administrative operations for tenant memberships and tenant-scoped roles.</summary>
public interface ITenantMembershipService
{
    /// <summary>
    ///     Lists memberships for a tenant.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The tenant memberships.</returns>
    Task<IReadOnlyList<TenantMembershipDto>> ListAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    ///     Gets a tenant membership by membership identifier.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="membershipId">Membership identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The membership when found; otherwise <c>null</c>.</returns>
    Task<TenantMembershipDto?> GetByIdAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default);

    /// <summary>
    ///     Gets a tenant membership by user identifier.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="userId">User identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The membership when found; otherwise <c>null</c>.</returns>
    Task<TenantMembershipDto?> GetByUserAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Creates a membership for an existing user without changing an existing membership.</summary>
    /// <returns>The created membership, or <c>null</c> when the user does not exist.</returns>
    /// <exception cref="InvalidOperationException">The user already belongs to the tenant or the tenant is not editable.</exception>
    Task<TenantMembershipDto?> CreateAsync(Guid tenantId, Guid userId, TenantRole role, CancellationToken ct = default);

    /// <summary>
    ///     Creates or updates a tenant membership.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="userId">User identifier.</param>
    /// <param name="role">Tenant role to assign.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The upserted membership.</returns>
    Task<TenantMembershipDto> UpsertAsync(
        Guid tenantId,
        Guid userId,
        TenantRole role,
        CancellationToken ct = default);

    /// <summary>
    ///     Updates the role of an existing tenant membership.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="membershipId">Membership identifier.</param>
    /// <param name="role">Tenant role to assign.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The updated membership when found; otherwise <c>null</c>.</returns>
    Task<TenantMembershipDto?> PatchAsync(
        Guid tenantId,
        Guid membershipId,
        TenantRole role,
        CancellationToken ct = default);

    /// <summary>
    ///     Deletes a tenant membership.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="membershipId">Membership identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns><c>true</c> when a membership was deleted; otherwise <c>false</c>.</returns>
    Task<bool> DeleteAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default);
}
