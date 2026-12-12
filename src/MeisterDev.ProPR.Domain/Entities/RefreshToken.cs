// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>A server-persisted refresh token used to obtain new JWT access tokens.</summary>
public sealed class RefreshToken
{
    /// <summary>Unique identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>User this refresh token belongs to.</summary>
    public Guid UserId { get; set; }

    /// <summary>SHA-256 hash of the plaintext token value.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>When this refresh token expires.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When this refresh token was issued.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    ///     When this refresh token was last exchanged for an access token. Advanced on every successful
    ///     refresh and used to enforce the idle-timeout bound of the session policy.
    /// </summary>
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this refresh token was revoked, if applicable.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>True if the token has been explicitly revoked or has expired.</summary>
    public bool IsActive => this.RevokedAt is null && this.ExpiresAt > DateTimeOffset.UtcNow;
}
