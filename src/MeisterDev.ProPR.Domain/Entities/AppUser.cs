// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     An application user who may authenticate through local credentials, through a tenant identity provider, or
///     through the identity provider for platform administrators.
/// </summary>
public sealed class AppUser
{
    /// <summary>Unique identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>Login username (unique, case-insensitive).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Optional email address used for sign-in, account recovery, and SSO provisioning.</summary>
    public string? Email { get; set; }

    /// <summary>Normalized email for case-insensitive lookups.</summary>
    public string? NormalizedEmail { get; set; }

    /// <summary>Optional BCrypt hash of the user's password for tenants that allow local sign-in.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    ///     Global role. Admins have access across all clients; other users are scoped via
    ///     <see cref="ClientAssignments" />.
    /// </summary>
    public AppUserRole GlobalRole { get; set; } = AppUserRole.User;

    /// <summary>Whether the account is active. Disabled users cannot authenticate.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>When the account was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Consecutive failed local-login attempts since the last successful sign-in.</summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>When set and in the future, local sign-in is blocked until this instant (failed-attempt lockout).</summary>
    public DateTimeOffset? LockoutEndAt { get; set; }

    /// <summary>Per-client role assignments. Only used when <see cref="GlobalRole" /> is <see cref="AppUserRole.User" />.</summary>
    public ICollection<UserClientRole> ClientAssignments { get; } = [];

    /// <summary>Tenant memberships that grant access within specific tenants.</summary>
    public ICollection<TenantMembership> TenantMemberships { get; } = [];

    /// <summary>External identities linked to this user for sign-in through an identity provider.</summary>
    public ICollection<ExternalIdentity> ExternalIdentities { get; } = [];

    /// <summary>Personal access tokens issued by this user.</summary>
    public ICollection<UserPat> Pats { get; } = [];

    /// <summary>Active refresh tokens for this user.</summary>
    public ICollection<RefreshToken> RefreshTokens { get; } = [];
}
