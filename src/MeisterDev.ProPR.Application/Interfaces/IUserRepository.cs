// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Persistence interface for application users.</summary>
public interface IUserRepository
{
    /// <summary>Returns a user by username (case-insensitive), or null.</summary>
    Task<AppUser?> GetByUsernameAsync(string username, CancellationToken ct = default);

    /// <summary>Returns a user by id, or null.</summary>
    Task<AppUser?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Returns a user with their client assignments loaded, or null.</summary>
    Task<AppUser?> GetByIdWithAssignmentsAsync(Guid id, CancellationToken ct = default);

    /// <summary>Persists a new user.</summary>
    Task AddAsync(AppUser user, CancellationToken ct = default);

    /// <summary>
    ///     Sets whether the account is active, as a platform administrator decides it. For a provisioned user, the
    ///     decision also ends the inactive state that ProPR keeps while the user holds no membership, so a membership
    ///     that the hosting platform sets later does not enable an account that an administrator disabled. The method
    ///     takes the lock of the provisioned user that the membership changes of the platform take, so a change that runs
    ///     at the same time cannot overwrite the decision.
    /// </summary>
    Task SetActiveAsync(Guid id, bool isActive, CancellationToken ct = default);

    /// <summary>Returns the number of users that are global administrators and currently active.</summary>
    Task<int> CountActiveAdminsAsync(CancellationToken ct = default);

    /// <summary>
    ///     Permanently removes the user. Dependent rows (client assignments, tenant memberships,
    ///     external identities, PATs, refresh tokens) are removed by database cascade; nullable audit
    ///     references to the user are set to null. No-op when the user does not exist.
    /// </summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>Updates the password hash for the given user.</summary>
    Task UpdatePasswordHashAsync(Guid id, string passwordHash, CancellationToken ct = default);

    /// <summary>Atomically increments the consecutive failed-login count for the user and returns the new value.</summary>
    Task<int> IncrementFailedLoginAttemptsAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sets (or clears) the lockout expiry for the user without touching the failure count.</summary>
    Task SetLockoutEndAsync(Guid id, DateTimeOffset? lockoutEndAt, CancellationToken ct = default);

    /// <summary>Clears the failed-login count and lockout after a successful sign-in.</summary>
    Task ResetFailedLoginsAsync(Guid id, CancellationToken ct = default);

    /// <summary>Adds a client role assignment for a user.</summary>
    Task AddClientAssignmentAsync(UserClientRole assignment, CancellationToken ct = default);

    /// <summary>Removes a client role assignment for a user.</summary>
    Task RemoveClientAssignmentAsync(Guid userId, Guid clientId, CancellationToken ct = default);

    /// <summary>Returns all users, newest first.</summary>
    Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken ct = default);

    /// <summary>Returns all client-role assignments for the given user as a dictionary keyed by client ID.</summary>
    Task<Dictionary<Guid, ClientRole>> GetUserClientRolesAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Returns a user linked to the supplied tenant-scoped external identity, or null.</summary>
    Task<AppUser?> GetByExternalIdentityAsync(
        Guid tenantId,
        Guid ssoProviderId,
        string issuer,
        string subject,
        CancellationToken ct = default);

    /// <summary>Returns the tenant membership for the supplied tenant and user, or null.</summary>
    Task<TenantMembership?> GetTenantMembershipAsync(Guid tenantId, Guid userId, CancellationToken ct = default);

    /// <summary>Returns all memberships for the supplied tenant.</summary>
    Task<IReadOnlyList<TenantMembership>> ListTenantMembershipsAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Creates or updates a tenant membership keyed by tenant and user.</summary>
    Task<TenantMembership> UpsertTenantMembershipAsync(TenantMembership membership, CancellationToken ct = default);

    /// <summary>Updates the role of an existing tenant membership, or returns null when not found.</summary>
    Task<TenantMembership?> UpdateTenantMembershipRoleAsync(
        Guid tenantId,
        Guid membershipId,
        TenantRole role,
        CancellationToken ct = default);

    /// <summary>Deletes a tenant membership when it exists.</summary>
    Task<bool> RemoveTenantMembershipAsync(Guid tenantId, Guid membershipId, CancellationToken ct = default);

    /// <summary>Persists a new external identity link.</summary>
    Task AddExternalIdentityAsync(ExternalIdentity externalIdentity, CancellationToken ct = default);
}
