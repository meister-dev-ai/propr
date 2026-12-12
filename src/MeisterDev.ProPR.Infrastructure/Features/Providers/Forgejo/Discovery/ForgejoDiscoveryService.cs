// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Discovery;

internal sealed class ForgejoDiscoveryService(
    ForgejoConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IRepositoryDiscoveryProvider, IPersonalScmTokenProbe
{
    public ScmProvider Provider => ScmProvider.Forgejo;

    /// <inheritdoc />
    public async Task<PersonalScmTokenCheck> CheckAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct)
    {
        var native = await connectionVerifier
            .VerifyCredentialAsync(PersonalTokenCredentials.Describe(host, token), host, ct)
            .ConfigureAwait(false);
        var owner = PersonalTokenCredentials.ReadOwner(host, scopePath);
        IReadOnlyList<RepositoryRef> repositories;
        try
        {
            repositories = await this.ListRepositoriesCoreAsync(native, host, owner, ct, requireComplete: true).ConfigureAwait(false);
        }
        catch (ProviderScopeNotFoundException)
        {
            // The organization endpoint answers 404 for a user account, which a client can cover as its organization.
            repositories = await this.ListUserRepositoriesAsync(native, host, owner, ct).ConfigureAwait(false);
        }

        return new PersonalScmTokenCheck(native.AuthenticatedUsername, PersonalTokenCredentials.ToRepositoriesOf(owner, repositories));
    }

    /// <summary>Lists the repositories of a user account other than the token's own that the token reaches.</summary>
    /// <remarks>
    ///     <c>/users/{username}/repos</c> lists the repositories the user owns. For a signed-in caller Forgejo includes
    ///     the private ones and keeps every repository the caller has access to, so the list holds the repositories the
    ///     token reaches.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No organization and no user of this name exists on the host.</exception>
    private async Task<IReadOnlyList<RepositoryRef>> ListUserRepositoriesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context, ProviderHostRef host, string user, CancellationToken ct)
    {
        IReadOnlyList<ForgejoRepositoryResponse> repositories;
        try
        {
            repositories = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.LoadPageAsync<ForgejoRepositoryResponse>(
                        context,
                        host,
                        $"/users/{Uri.EscapeDataString(user)}/repos",
                        page,
                        pageSize,
                        "repository",
                        pageCt, requireComplete: true),
                    repository => repository.Id.ToString(CultureInfo.InvariantCulture),
                    $"Forgejo's repository listing for {user}",
                    ct,
                    requireComplete: true)
                .ConfigureAwait(false);
        }
        catch (ProviderScopeNotFoundException ex)
        {
            throw new InvalidOperationException($"Forgejo knows no organization and no user named {user}.", ex);
        }

        return repositories
            .Where(repository => !string.IsNullOrWhiteSpace(repository.FullName))
            .Select(repository => ToRepository(host, repository))
            .ToList()
            .AsReadOnly();
    }

    public async Task<IReadOnlyList<RepositoryRef>> ListRepositoriesAsync(
        ConnectionDiscoveryContext context, string savedScope, string savedProject, CancellationToken ct = default)
    {
        var native = await connectionVerifier.VerifyAsync(context, ct).ConfigureAwait(false);
        return await this.ListRepositoriesCoreAsync(native, new(this.Provider, savedScope), savedProject, ct, requireComplete: true).ConfigureAwait(false);
    }

    public ConnectionDiscoveryCoordinates GetConfigurationCoordinates(ConnectionDiscoveryContext context, ConnectionDiscoveryScope scope, string? projectId) =>
        string.IsNullOrWhiteSpace(projectId) || projectId == scope.ScopeKey
            ? new(null, context.Host.HostBaseUrl, scope.ScopeKey)
            : throw new InvalidOperationException("The supplied project conflicts with the selected scope.");

    public ConnectionDiscoveryDescriptor Descriptor => new(
        this.Provider, "Owner or organization", null,
        [new(ProCursorSourceKind.Repository, "Repository")], false, false);

    public async Task<IReadOnlyList<ConnectionDiscoveryScope>> ListScopesAsync(ConnectionDiscoveryContext context, CancellationToken ct = default)
    {
        var native = await connectionVerifier.VerifyAsync(context, ct).ConfigureAwait(false);
        return (await this.ListScopesCoreAsync(native, context.Host, ct).ConfigureAwait(false))
            .Select(scope => new ConnectionDiscoveryScope(scope, scope)).ToList();
    }

    public async Task VerifyConnectionAsync(ConnectionDiscoveryContext context, CancellationToken ct = default)
    {
        var native = await connectionVerifier.VerifyStoredCredentialsAsync(context, ct).ConfigureAwait(false);
        await this.ListScopesCoreAsync(native, context.Host, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ConnectionDiscoverySource>> ListSourcesAsync(
        ConnectionDiscoveryContext context, string scopeKey, string? projectId, ProCursorSourceKind sourceKind, CancellationToken ct = default)
    {
        if (sourceKind != ProCursorSourceKind.Repository ||
            !string.IsNullOrWhiteSpace(projectId) && !string.Equals(projectId, scopeKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The selected source kind or project is not supported.");
        }

        var native = await connectionVerifier.VerifyAsync(context, ct).ConfigureAwait(false);
        var repositories = await this.ListRepositoriesCoreAsync(native, context.Host, scopeKey, ct).ConfigureAwait(false);
        return repositories.Select(repository => new ConnectionDiscoverySource(
            null, context.Host.HostBaseUrl, scopeKey, repository.ExternalRepositoryId, sourceKind,
            new("forgejo", repository.ExternalRepositoryId), repository.ProjectPath, null)).ToList();
    }


    public async Task<IReadOnlyList<string>> ListScopesAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
        => await this.ListScopesCoreAsync(await connectionVerifier.VerifyAsync(clientId, host, ct), host, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> ListScopesCoreAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context, ProviderHostRef host, CancellationToken ct)
    {
        // Read across pages: an operator belonging to more organizations than one page holds would otherwise
        // be offered a truncated list with nothing said about the rest.
        var payload = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<ForgejoOrganizationResponse>(
                context,
                host,
                "/user/orgs",
                page,
                pageSize,
                "scope",
                pageCt),
            organization => organization.Username ?? string.Empty,
            "Forgejo's organization listing",
            ct);

        // The authenticated account is an owner in its own right, alongside the organizations it belongs to.
        var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            context.AuthenticatedUsername,
        };

        foreach (var organization in payload)
        {
            var scope = organization.Username;
            if (!string.IsNullOrWhiteSpace(scope))
            {
                scopes.Add(scope.Trim());
            }
        }

        return scopes.OrderBy(scope => scope, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
    }

    public async Task<IReadOnlyList<RepositoryRef>> ListRepositoriesAsync(
        Guid clientId,
        ProviderHostRef host,
        string scopePath,
        CancellationToken ct = default)
        => await this.ListRepositoriesCoreAsync(await connectionVerifier.VerifyAsync(clientId, host, ct), host, scopePath, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<RepositoryRef>> ListRepositoriesCoreAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext context, ProviderHostRef host, string scopePath, CancellationToken ct, bool requireComplete = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePath);
        var normalizedScope = scopePath.Trim();
        var isPersonalScope = string.Equals(
            normalizedScope,
            context.AuthenticatedUsername,
            StringComparison.OrdinalIgnoreCase);

        var path = isPersonalScope
            ? "/user/repos"
            : $"/orgs/{Uri.EscapeDataString(normalizedScope)}/repos";

        // An owner with more repositories than one page holds is read to the end. Forgejo also clamps a
        // requested page size to the host's own maximum, so how much remains comes from its total rather than
        // from counting what came back.
        var payload = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<ForgejoRepositoryResponse>(
                context,
                host,
                path,
                page,
                pageSize,
                "repository",
                pageCt, requireComplete),
            repository => repository.Id.ToString(CultureInfo.InvariantCulture),
            $"Forgejo's repository listing for {normalizedScope}",
            ct,
            requireComplete: requireComplete);

        return payload
            .Where(repository => !string.IsNullOrWhiteSpace(repository.FullName))
            .Select(repository => ToRepository(host, repository))
            .ToList()
            .AsReadOnly();
    }

    /// <summary>Reads one page of a Forgejo listing, following the total the host reports.</summary>
    /// <remarks>
    ///     A 404 is a scope the connection cannot see, which is an empty result rather than a failure: an
    ///     operator who picked an owner they have no access to is told by the empty list, where a fault would
    ///     suggest the connection itself is broken.
    /// </remarks>
    private async Task<ProviderRestPager.RestPage<T>> LoadPageAsync<T>(
        ForgejoConnectionVerifier.ForgejoConnectionContext context,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        string collectionKind,
        CancellationToken ct, bool requireComplete = false)
    {
        // The first page asks for a size and no page number, which is the request a single-page collection
        // made before this read was paginated.
        var size = string.Create(CultureInfo.InvariantCulture, $"limit={pageSize}");
        var query = page <= 1 ? size : string.Create(CultureInfo.InvariantCulture, $"page={page}&{size}");

        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, path, query),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider").SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return requireComplete
                ? throw new ProviderScopeNotFoundException($"Forgejo {collectionKind} discovery failed with status 404.")
                : new ProviderRestPager.RestPage<T>([], HasMore: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo {collectionKind} discovery failed with status {(int)response.StatusCode}.");
        }

        var items = await response.Content.ReadFromJsonAsync<IReadOnlyList<T>>(ct) ?? [];
        return new ProviderRestPager.RestPage<T>(
            items,
            TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
    }

    private static RepositoryRef ToRepository(ProviderHostRef host, ForgejoRepositoryResponse repository)
    {
        var projectPath = repository.FullName!.Trim();
        var owner = repository.Owner?.Login;
        if (string.IsNullOrWhiteSpace(owner))
        {
            owner = projectPath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new InvalidOperationException("Forgejo repository discovery did not return an owner or namespace.");
        }

        return new RepositoryRef(
            host,
            repository.Id.ToString(CultureInfo.InvariantCulture),
            owner,
            projectPath, projectPath.Split('/').Last());
    }

    private sealed record ForgejoOrganizationResponse(
        [property: JsonPropertyName("username")]
        string? Username);

    private sealed record ForgejoRepositoryResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("full_name")]
        string? FullName,
        [property: JsonPropertyName("owner")] ForgejoOwnerResponse? Owner);

    private sealed record ForgejoOwnerResponse([property: JsonPropertyName("login")] string? Login);
}
