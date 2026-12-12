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
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Discovery;

internal sealed class GitHubDiscoveryService(
    GitHubConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IRepositoryDiscoveryProvider, IPersonalScmTokenProbe
{
    public ScmProvider Provider => ScmProvider.GitHub;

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

        return new PersonalScmTokenCheck(native.AuthenticatedLogin, PersonalTokenCredentials.ToRepositoriesOf(owner, repositories));
    }

    /// <summary>Lists the repositories of a user account other than the token's own that the token reaches.</summary>
    /// <remarks>
    ///     GitHub lists the public repositories of a user under <c>/users/{username}/repos</c>. A private repository of
    ///     that user is listed only under <c>/user/repos</c> of an account that collaborates on it, so the
    ///     collaborations of the token's account are read as well and kept when the user owns them.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No organization and no user of this name exists on the host.</exception>
    private async Task<IReadOnlyList<RepositoryRef>> ListUserRepositoriesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context, ProviderHostRef host, string user, CancellationToken ct)
    {
        IReadOnlyList<GitHubRepositoryResponse> owned;
        try
        {
            owned = await this.LoadRepositoriesAsync(context, host, $"/users/{Uri.EscapeDataString(user)}/repos", "type=owner", user, ct)
                .ConfigureAwait(false);
        }
        catch (ProviderScopeNotFoundException ex)
        {
            throw new InvalidOperationException($"GitHub knows no organization and no user named {user}.", ex);
        }

        var collaborations = await this.LoadRepositoriesAsync(context, host, "/user/repos", "affiliation=collaborator", user, ct)
            .ConfigureAwait(false);
        var repositories = owned
            .Concat(collaborations.Where(repository => string.Equals(repository.Owner?.Login, user, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(repository => repository.Id);
        return ToRepositoryRefs(host, repositories);
    }

    private Task<IReadOnlyList<GitHubRepositoryResponse>> LoadRepositoriesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context, ProviderHostRef host, string path, string filter, string owner, CancellationToken ct) =>
        ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<GitHubRepositoryResponse>(
                context,
                host,
                path,
                page,
                pageSize,
                "repository",
                pageCt,
                filter, requireComplete: true),
            repository => repository.Id.ToString(CultureInfo.InvariantCulture),
            $"GitHub's repository listing for {owner}",
            ct,
            requireComplete: true);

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
            new("github", repository.ExternalRepositoryId), repository.ProjectPath, null)).ToList();
    }


    public async Task<IReadOnlyList<string>> ListScopesAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
        => await this.ListScopesCoreAsync(await connectionVerifier.VerifyAsync(clientId, host, ct), host, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> ListScopesCoreAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context, ProviderHostRef host, CancellationToken ct)
    {
        if (context.Connection.AuthenticationKind == ScmAuthenticationKind.AppInstallation)
        {
            var installationRepositories = await this.ListInstallationRepositoriesAsync(context, host, ct);
            var installationScopePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var repository in installationRepositories)
            {
                if (!string.IsNullOrWhiteSpace(repository.Owner?.Login))
                {
                    installationScopePaths.Add(repository.Owner.Login.Trim());
                }
            }

            if (!string.IsNullOrWhiteSpace(context.AuthenticatedLogin))
            {
                installationScopePaths.Add(context.AuthenticatedLogin);
            }

            return installationScopePaths.OrderBy(scope => scope, StringComparer.OrdinalIgnoreCase)
                .ToList()
                .AsReadOnly();
        }

        // Read across pages: an operator whose account belongs to more organizations than one page holds
        // would otherwise be offered a truncated list with nothing said about the rest.
        var organizations = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<GitHubOrganizationResponse>(
                context,
                host,
                "/user/orgs",
                page,
                pageSize,
                "organization",
                pageCt),
            organization => organization.Login ?? string.Empty,
            "GitHub's organization listing",
            ct);

        var scopePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            context.AuthenticatedLogin,
        };

        foreach (var organization in organizations)
        {
            if (!string.IsNullOrWhiteSpace(organization.Login))
            {
                scopePaths.Add(organization.Login.Trim());
            }
        }

        return scopePaths.OrderBy(scope => scope, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
    }

    public async Task<IReadOnlyList<RepositoryRef>> ListRepositoriesAsync(
        Guid clientId,
        ProviderHostRef host,
        string scopePath,
        CancellationToken ct = default)
        => await this.ListRepositoriesCoreAsync(await connectionVerifier.VerifyAsync(clientId, host, ct), host, scopePath, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<RepositoryRef>> ListRepositoriesCoreAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context, ProviderHostRef host, string scopePath, CancellationToken ct, bool requireComplete = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePath);
        var normalizedScopePath = scopePath.Trim();

        if (context.Connection.AuthenticationKind == ScmAuthenticationKind.AppInstallation)
        {
            var installationRepositories = await this.ListInstallationRepositoriesAsync(context, host, ct, requireComplete);
            return installationRepositories
                .Where(repository => !string.IsNullOrWhiteSpace(repository.FullName)
                                     && !string.IsNullOrWhiteSpace(repository.Owner?.Login)
                                     && string.Equals(
                                         repository.Owner.Login,
                                         normalizedScopePath,
                                         StringComparison.OrdinalIgnoreCase))
                .Select(repository => new RepositoryRef(
                    host,
                    repository.Id.ToString(CultureInfo.InvariantCulture),
                    repository.Owner!.Login!.Trim(),
                    repository.FullName!.Trim(), repository.FullName.Trim().Split('/').Last()))
                .ToList()
                .AsReadOnly();
        }

        var isPersonalScope = string.Equals(
            normalizedScopePath,
            context.AuthenticatedLogin,
            StringComparison.OrdinalIgnoreCase);
        var path = isPersonalScope
            ? "/user/repos"
            : $"/orgs/{Uri.EscapeDataString(normalizedScopePath)}/repos";
        var filter = isPersonalScope
            ? "affiliation=owner,collaborator,organization_member"
            : "type=all";

        // Read to the end for an owner with more repositories than one page holds. A truncated list would
        // offer only part of the owner's repositories, with nothing to say the rest exist.
        var discoveredRepositories = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<GitHubRepositoryResponse>(
                context,
                host,
                path,
                page,
                pageSize,
                "repository",
                pageCt,
                filter, requireComplete),
            repository => repository.Id.ToString(CultureInfo.InvariantCulture),
            $"GitHub's repository listing for {normalizedScopePath}",
            ct,
            requireComplete: requireComplete);

        return ToRepositoryRefs(host, discoveredRepositories);
    }

    private static IReadOnlyList<RepositoryRef> ToRepositoryRefs(ProviderHostRef host, IEnumerable<GitHubRepositoryResponse> repositories) =>
        repositories
            .Where(repository => !string.IsNullOrWhiteSpace(repository.FullName) &&
                                 !string.IsNullOrWhiteSpace(repository.Owner?.Login))
            .Select(repository => new RepositoryRef(
                host,
                repository.Id.ToString(CultureInfo.InvariantCulture),
                repository.Owner!.Login!.Trim(),
                repository.FullName!.Trim(), repository.FullName.Trim().Split('/').Last()))
            .ToList()
            .AsReadOnly();

    /// <summary>Reads one page of a GitHub listing, following its own answer about whether more remains.</summary>
    /// <remarks>
    ///     A repository listing answers 404 for a scope the connection cannot see, which is an empty result
    ///     rather than a failure: an operator who picked an owner they have no access to is told by the empty
    ///     list, where a fault would suggest the connection itself is broken.
    /// </remarks>
    private async Task<ProviderRestPager.RestPage<T>> LoadPageAsync<T>(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        string collectionKind,
        CancellationToken ct,
        string? filter = null, bool requireComplete = false)
    {
        var pageQuery = string.Create(
            CultureInfo.InvariantCulture,
            $"per_page={pageSize}&page={page}");
        var query = string.IsNullOrEmpty(filter) ? pageQuery : $"{pageQuery}&{filter}";

        using var request = await context.CreateAuthenticatedRequestAsync(
            GitHubConnectionVerifier.BuildApiUri(host, path, query),
            ct: ct);
        using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return requireComplete
                ? throw new ProviderScopeNotFoundException($"GitHub {collectionKind} discovery failed with status 404.")
                : new ProviderRestPager.RestPage<T>([], HasMore: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub {collectionKind} discovery failed with status {(int)response.StatusCode}.");
        }

        var items = await response.Content.ReadFromJsonAsync<IReadOnlyList<T>>(ct) ?? [];
        return new ProviderRestPager.RestPage<T>(items, GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    private async Task<IReadOnlyList<GitHubRepositoryResponse>> ListInstallationRepositoriesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        CancellationToken ct, bool requireComplete = false)
    {
        var repositories = new List<GitHubRepositoryResponse>();
        var complete = false;

        for (var page = 1; page <= 10; page++)
        {
            using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(
                    host,
                    "/installation/repositories",
                    $"per_page=100&page={page.ToString(CultureInfo.InvariantCulture)}"),
                ct: ct);
            using var response = await httpClientFactory.CreateClient("GitHubProvider").SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"GitHub installation repository discovery failed with status {(int)response.StatusCode}.");
            }

            var payload = await response.Content.ReadFromJsonAsync<GitHubInstallationRepositoriesResponse>(ct)
                          ?? throw new InvalidOperationException("GitHub installation repository discovery returned an empty payload.");

            if (payload.Repositories.Count == 0)
            {
                complete = true;
                break;
            }

            repositories.AddRange(payload.Repositories);
            if (payload.Repositories.Count < 100)
            {
                complete = true;
                break;
            }
        }

        if (requireComplete && !complete)
        {
            throw new InvalidOperationException("The installation repository listing did not establish complete coverage within its page bound.");
        }

        return repositories.AsReadOnly();
    }

    private sealed record GitHubInstallationRepositoriesResponse(
        [property: JsonPropertyName("repositories")]
        IReadOnlyList<GitHubRepositoryResponse> Repositories);

    private sealed record GitHubOrganizationResponse([property: JsonPropertyName("login")] string? Login);

    private sealed record GitHubRepositoryResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("full_name")]
        string? FullName,
        [property: JsonPropertyName("owner")] GitHubOwnerResponse? Owner);

    private sealed record GitHubOwnerResponse([property: JsonPropertyName("login")] string? Login);
}
