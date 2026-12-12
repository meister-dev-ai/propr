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
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

internal sealed class ForgejoConnectionVerifier(
    IClientScmConnectionRepository connectionRepository,
    IHttpClientFactory httpClientFactory)
{
    public Task<ForgejoConnectionContext> VerifyAsync(ConnectionDiscoveryContext context, CancellationToken ct = default) =>
        this.VerifySelectedAsync(context, false, ct);

    /// <summary>Verifies the stored credentials of the selected connection, also while the connection is inactive.</summary>
    /// <remarks>
    ///     Only the verification of a connection calls this, because a connection is verified before it is activated.
    ///     Operational callers use <see cref="VerifyAsync(ConnectionDiscoveryContext, CancellationToken)" />, which refuses
    ///     an inactive connection.
    /// </remarks>
    public Task<ForgejoConnectionContext> VerifyStoredCredentialsAsync(ConnectionDiscoveryContext context, CancellationToken ct = default) =>
        this.VerifySelectedAsync(context, true, ct);

    private async Task<ForgejoConnectionContext> VerifySelectedAsync(ConnectionDiscoveryContext context, bool includeInactive, CancellationToken ct)
    {
        EnsureForgejo(context.Host);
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

    public async Task<ForgejoConnectionContext> VerifyAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        EnsureForgejo(host);

        var connection = await connectionRepository.GetOperationalConnectionAsync(clientId, host, ct);
        if (connection is null)
        {
            throw new InvalidOperationException("No active Forgejo connection is configured for the supplied host.");
        }

        return await this.VerifyConnectionAsync(connection, host, ct).ConfigureAwait(false);
    }

    public async Task<ForgejoConnectionContext> VerifyAsync(Guid clientId, ProviderHostRef host, ReviewDiscoveryContext context, CancellationToken ct = default)
    {
        EnsureForgejo(host);
        var connection = await ManualReviewDiscoveryCredentials.ResolveAsync(
            connectionRepository, clientId, host, context, new ForgejoReviewSourcePolicy().IsSelectedScopeCompatible, ct).ConfigureAwait(false);
        return await this.VerifyConnectionAsync(connection, host, ct, true, context.ProviderScopePath).ConfigureAwait(false);
    }

    /// <summary>
    ///     Verifies a credential that ProPR holds in memory, such as a user's personal token, the same way it verifies
    ///     the credential of a client connection.
    /// </summary>
    /// <param name="credential">The credential to verify.</param>
    /// <param name="host">The host the credential is used for.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<ForgejoConnectionContext> VerifyCredentialAsync(ClientScmConnectionCredentialDto credential, ProviderHostRef host, CancellationToken ct) =>
        this.VerifyConnectionAsync(credential, host, ct);

    private async Task<ForgejoConnectionContext> VerifyConnectionAsync(
        ClientScmConnectionCredentialDto connection, ProviderHostRef host, CancellationToken ct, bool readOutcomes = false, string? scopePath = null)
    {
        if (connection.AuthenticationKind != ScmAuthenticationKind.PersonalAccessToken)
        {
            throw new InvalidOperationException("Forgejo onboarding currently requires personal access token authentication.");
        }

        var verificationUri = BuildApiUri(host, "/user");
        if (scopePath is not null)
        {
            verificationUri = ReviewOverviewReadSession.ScopedUri(verificationUri, scopePath, host.HostBaseUrl);
        }

        using var request = CreateAuthenticatedRequest(verificationUri, connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);

        if (readOutcomes)
        {
            ForgejoReadFailures.ThrowIfDeniedOrThrottled(response, true);
        }

        // A rate limit and an error answer raise the typed failure with the message of a failed verification, so the
        // callers that handle a failed verification see no difference and the PR view tells them from rejected credentials.
        var throttled = ForgejoReadFailures.IsThrottled(response);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            const string authenticationFailed = "Forgejo connection authentication failed.";
            throw throttled
                ? new ProviderVerificationFailedException(authenticationFailed, response.StatusCode, true)
                : new InvalidOperationException(authenticationFailed);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderVerificationFailedException(
                $"Forgejo connection verification failed with status {(int)response.StatusCode}.", response.StatusCode, throttled);
        }

        var user = await response.Content.ReadFromJsonAsync<ForgejoUserResponse>(ct);
        if (string.IsNullOrWhiteSpace(user?.Login))
        {
            throw new InvalidOperationException("Forgejo connection verification did not return an authenticated username.");
        }

        return new ForgejoConnectionContext(connection, user.Login.Trim());
    }

    internal static HttpRequestMessage CreateAuthenticatedRequest(Uri uri, string token, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Authorization", $"token {token}");
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    internal static Uri BuildApiUri(ProviderHostRef host, string relativePath, string? query = null)
    {
        EnsureForgejo(host);

        var normalizedPath = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        var baseUri = new Uri(host.HostBaseUrl);
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var builder = new UriBuilder(baseUri)
        {
            Path = $"{basePath}/api/v1{normalizedPath}",
            Query = query ?? string.Empty,
        };

        return builder.Uri;
    }

    private static void EnsureForgejo(ProviderHostRef host)
    {
        if (host.Provider != ScmProvider.Forgejo)
        {
            throw new InvalidOperationException("This Forgejo adapter only supports Forgejo provider references.");
        }
    }

    internal sealed record ForgejoConnectionContext(
        ClientScmConnectionCredentialDto Connection,
        string AuthenticatedUsername);

    private sealed record ForgejoUserResponse([property: JsonPropertyName("login")] string? Login);
}
