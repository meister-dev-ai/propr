// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Entities;

/// <summary>
///     Mapping from an external identity to an internal user, made through a tenant identity provider or through the
///     identity provider for platform administrators.
/// </summary>
public sealed class ExternalIdentity
{
    /// <summary>Unique identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>
    ///     Tenant this identity link belongs to, or <see langword="null" /> for a link made through the identity
    ///     provider for platform administrators.
    /// </summary>
    public Guid? TenantId { get; set; }

    /// <summary>Internal application user linked to the external identity.</summary>
    public Guid UserId { get; set; }

    /// <summary>
    ///     Tenant provider configuration that issued this identity, or <see langword="null" /> for a link made through
    ///     the identity provider for platform administrators.
    /// </summary>
    public Guid? SsoProviderId { get; set; }

    /// <summary>External issuer identifier.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Stable external subject identifier.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Email reported by the external provider.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Whether the external provider verified the reported email.</summary>
    public bool EmailVerified { get; set; }

    /// <summary>
    ///     Whether a sign-in proved the issuer and subject of this link. For an OpenID Connect provider, ProPR validated
    ///     the ID token with the keys that the issuer publishes itself. For GitHub, ProPR read the identity from the host
    ///     that the issuer names. A sign-in through another provider with the same issuer reaches the account of the link
    ///     only when this is set.
    /// </summary>
    public bool IssuerVerified { get; set; }

    /// <summary>When the identity link was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the linked external identity last signed in successfully.</summary>
    public DateTimeOffset? LastSignInAt { get; set; }
}
