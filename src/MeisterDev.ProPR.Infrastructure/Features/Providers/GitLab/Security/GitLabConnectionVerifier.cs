// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

internal sealed class GitLabConnectionVerifier(
    IClientScmConnectionRepository connectionRepository,
    IHttpClientFactory httpClientFactory)
{
    public Task<GitLabConnectionContext> VerifyAsync(ConnectionDiscoveryContext context, CancellationToken ct = default) =>
        this.VerifySelectedAsync(context, false, ct);

    /// <summary>Verifies the stored credentials of the selected connection, also while the connection is inactive.</summary>
    /// <remarks>
    ///     Only the verification of a connection calls this, because a connection is verified before it is activated.
    ///     Operational callers use <see cref="VerifyAsync(ConnectionDiscoveryContext, CancellationToken)" />, which refuses
    ///     an inactive connection.
    /// </remarks>
    public Task<GitLabConnectionContext> VerifyStoredCredentialsAsync(ConnectionDiscoveryContext context, CancellationToken ct = default) =>
        this.VerifySelectedAsync(context, true, ct);

    private async Task<GitLabConnectionContext> VerifySelectedAsync(ConnectionDiscoveryContext context, bool includeInactive, CancellationToken ct)
    {
        EnsureGitLab(context.Host);
        var connection = includeInactive
            ? await connectionRepository.GetConnectionForVerificationAsync(context.ClientId, context.ConnectionId, ct).ConfigureAwait(false)
            : await connectionRepository.GetOperationalConnectionByIdAsync(context.ClientId, context.ConnectionId, ct).ConfigureAwait(false);
        if (connection is null || (!connection.IsActive && !includeInactive) || connection.Id != context.ConnectionId ||
            connection.ClientId != context.ClientId || connection.ProviderFamily != context.Host.Provider ||
            !string.Equals(
                new ProviderHostRef(connection.ProviderFamily, connection.HostBaseUrl).HostBaseUrl,
                context.Host.HostBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The selected connection is not available for this client and host.");
        }

        return await this.VerifyConnectionAsync(connection, context.Host, ct).ConfigureAwait(false);
    }

    public async Task<GitLabConnectionContext> VerifyAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        EnsureGitLab(host);

        var connection = await connectionRepository.GetOperationalConnectionAsync(clientId, host, ct);
        if (connection is null)
        {
            throw new InvalidOperationException("No active GitLab connection is configured for the supplied host.");
        }

        return await this.VerifyConnectionAsync(connection, host, ct).ConfigureAwait(false);
    }

    public async Task<GitLabConnectionContext> VerifyAsync(Guid clientId, ProviderHostRef host, ReviewDiscoveryContext context, CancellationToken ct = default)
    {
        EnsureGitLab(host);
        var connection = await ManualReviewDiscoveryCredentials.ResolveAsync(
            connectionRepository, clientId, host, context, new GitLabReviewSourcePolicy().IsSelectedScopeCompatible, ct).ConfigureAwait(false);
        return await this.VerifyConnectionAsync(connection, host, ct, true).ConfigureAwait(false);
    }

    /// <summary>
    ///     Verifies a credential that ProPR holds in memory, such as a user's personal token, the same way it verifies
    ///     the credential of a client connection.
    /// </summary>
    /// <param name="credential">The credential to verify.</param>
    /// <param name="host">The host the credential is used for.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<GitLabConnectionContext> VerifyCredentialAsync(ClientScmConnectionCredentialDto credential, ProviderHostRef host, CancellationToken ct) =>
        this.VerifyConnectionAsync(credential, host, ct);

    private async Task<GitLabConnectionContext> VerifyConnectionAsync(
        ClientScmConnectionCredentialDto connection, ProviderHostRef host, CancellationToken ct, bool readOutcomes = false)
    {
        if (connection.AuthenticationKind != ScmAuthenticationKind.PersonalAccessToken)
        {
            throw new InvalidOperationException("GitLab onboarding currently requires personal access token authentication.");
        }

        using var request = CreateAuthenticatedRequest(BuildApiUri(host, "/user"), connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider").SendAsync(request, ct);

        if (readOutcomes)
        {
            GitLabReadFailures.ThrowIfDeniedOrThrottled(response, true);
        }

        // A rate limit and an error answer raise the typed failure with the message of a failed verification, so the
        // callers that handle a failed verification see no difference and the PR view tells them from rejected credentials.
        var throttled = GitLabReadFailures.IsThrottled(response);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            const string authenticationFailed = "GitLab connection authentication failed.";
            throw throttled
                ? new ProviderVerificationFailedException(authenticationFailed, response.StatusCode, true)
                : new InvalidOperationException(authenticationFailed);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderVerificationFailedException(
                $"GitLab connection verification failed with status {(int)response.StatusCode}.", response.StatusCode, throttled);
        }

        var user = await response.Content.ReadFromJsonAsync<GitLabUserResponse>(ct);
        if (string.IsNullOrWhiteSpace(user?.Username))
        {
            throw new InvalidOperationException("GitLab connection verification did not return an authenticated username.");
        }

        return new GitLabConnectionContext(connection, user.Username.Trim());
    }

    /// <summary>The header in which GitLab expects a personal, project or group access token.</summary>
    internal const string TokenHeader = "PRIVATE-TOKEN";

    internal static HttpRequestMessage CreateAuthenticatedRequest(Uri uri, string token, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        request.Headers.Add(TokenHeader, token);
        return request;
    }

    internal static Uri BuildApiUri(ProviderHostRef host, string relativePath, string? query = null)
    {
        EnsureGitLab(host);

        var normalizedPath = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        var baseUri = new Uri(host.HostBaseUrl);

        // ProviderHostRef keeps only the scheme, host and port of the connection, so the API path starts at the
        // root of the host. A GitLab instance installed under a path is not supported.
        var builder = new UriBuilder(baseUri)
        {
            Path = $"{baseUri.AbsolutePath.TrimEnd('/')}/api/v4{normalizedPath}",
            Query = query ?? string.Empty,
        };

        return builder.Uri;
    }

    private static void EnsureGitLab(ProviderHostRef host)
    {
        if (host.Provider != ScmProvider.GitLab)
        {
            throw new InvalidOperationException("This GitLab adapter only supports GitLab provider references.");
        }
    }

    internal sealed record GitLabConnectionContext(
        ClientScmConnectionCredentialDto Connection,
        string AuthenticatedUsername);

    private sealed record GitLabUserResponse(
        [property: JsonPropertyName("username")]
        string? Username);
}
