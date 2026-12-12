// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Diagnostics;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;

/// <summary>
///     Azure DevOps runtime credentials resolved from a client SCM connection.
///     Crosses the Application -> Infrastructure boundary so Infrastructure can build the
///     appropriate VSS credential type without leaking Azure or VSS SDK types into Application.
/// </summary>
public sealed record AdoConnectionCredentials(
    ScmAuthenticationKind AuthenticationKind,
    string Secret,
    string? OAuthTenantId = null,
    string? OAuthClientId = null,
    string? UserName = null)
{
    /// <summary>Renders the credentials without the secret; see <see cref="SecretSafeRendering" />.</summary>
    public override string ToString()
    {
        return $"{nameof(AdoConnectionCredentials)} {{ AuthenticationKind = {this.AuthenticationKind}, "
               + $"Secret = {SecretSafeRendering.Elide(this.Secret)}, OAuthTenantId = {this.OAuthTenantId}, "
               + $"OAuthClientId = {this.OAuthClientId}, UserName = {this.UserName} }}";
    }

    public static AdoConnectionCredentials ForOAuthClientCredentials(string tenantId, string clientId, string secret)
    {
        return new AdoConnectionCredentials(
            ScmAuthenticationKind.OAuthClientCredentials,
            secret,
            tenantId,
            clientId);
    }

    public static AdoConnectionCredentials ForPersonalAccessToken(string secret)
    {
        return new AdoConnectionCredentials(ScmAuthenticationKind.PersonalAccessToken, secret);
    }

    public static AdoConnectionCredentials ForWindowsUserAccount(string userName, string secret)
    {
        return new AdoConnectionCredentials(
            ScmAuthenticationKind.WindowsUserAccount,
            secret,
            UserName: userName);
    }
}
