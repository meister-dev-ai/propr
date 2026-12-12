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
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Discovery;

internal sealed class GitLabDiscoveryService(
    GitLabConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IRepositoryDiscoveryProvider, IPersonalScmTokenProbe
{
    public ScmProvider Provider => ScmProvider.GitLab;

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
            // The group endpoint answers 404 for a user namespace, which a client can cover as its organization.
            repositories = await this.ListUserProjectsAsync(native, host, owner, ct).ConfigureAwait(false);
        }

        return new PersonalScmTokenCheck(native.AuthenticatedUsername, PersonalTokenCredentials.ToRepositoriesOf(owner, repositories));
    }

    /// <summary>Lists the projects in the namespace of a user other than the token's own that the token reaches.</summary>
    /// <remarks>
    ///     <c>/users/:user_id/projects</c> accepts a username and lists the projects of the user's personal namespace
    ///     that the authenticated account can see, private projects of which it is a member included.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No group and no user of this name exists on the host.</exception>
    private async Task<IReadOnlyList<RepositoryRef>> ListUserProjectsAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context, ProviderHostRef host, string user, CancellationToken ct)
    {
        IReadOnlyList<GitLabProjectResponse> projects;
        try
        {
            projects = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.LoadPageAsync<GitLabProjectResponse>(
                        context,
                        host,
                        $"/users/{Uri.EscapeDataString(user)}/projects",
                        page,
                        pageSize,
                        "repository",
                        pageCt,
                        "simple=true", requireComplete: true),
                    project => project.Id.ToString(CultureInfo.InvariantCulture),
                    $"GitLab's project listing for {user}",
                    ct,
                    requireComplete: true)
                .ConfigureAwait(false);
        }
        catch (ProviderScopeNotFoundException ex)
        {
            throw new InvalidOperationException($"GitLab knows no group and no user named {user}.", ex);
        }

        return projects
            .Where(project => !string.IsNullOrWhiteSpace(project.PathWithNamespace))
            .Select(project => ToRepository(host, project))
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
        this.Provider, "Owner or group", null,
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
            new("gitLab", repository.ExternalRepositoryId), repository.ProjectPath, null)).ToList();
    }


    public async Task<IReadOnlyList<string>> ListScopesAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
        => await this.ListScopesCoreAsync(await connectionVerifier.VerifyAsync(clientId, host, ct), host, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> ListScopesCoreAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context, ProviderHostRef host, CancellationToken ct)
    {
        // Read across pages: an operator belonging to more groups than one page holds would otherwise be
        // offered a truncated list with nothing said about the rest.
        var groups = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<GitLabGroupResponse>(
                context,
                host,
                "/groups",
                page,
                pageSize,
                "scope",
                pageCt,
                "min_access_level=10"),
            group => group.FullPath ?? group.Path ?? string.Empty,
            "GitLab's group listing",
            ct);

        var scopePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            context.AuthenticatedUsername,
        };

        foreach (var group in groups)
        {
            var scopePath = string.IsNullOrWhiteSpace(group.FullPath)
                ? group.Path
                : group.FullPath;

            if (!string.IsNullOrWhiteSpace(scopePath))
            {
                scopePaths.Add(scopePath.Trim());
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
        GitLabConnectionVerifier.GitLabConnectionContext context, ProviderHostRef host, string scopePath, CancellationToken ct, bool requireComplete = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePath);
        var normalizedScopePath = scopePath.Trim();
        var isPersonalScope = string.Equals(
            normalizedScopePath,
            context.AuthenticatedUsername,
            StringComparison.OrdinalIgnoreCase);

        var path = isPersonalScope
            ? "/projects"
            : $"/groups/{Uri.EscapeDataString(normalizedScopePath)}/projects";
        var filter = isPersonalScope
            ? "owned=true&membership=true&simple=true"
            : "include_subgroups=true&simple=true";

        // A group with more projects than one page holds is read to the end, nested subgroups included. A
        // truncated list would offer only part of the group's projects.
        var repositories = await ProviderRestPager.LoadAllAsync(
            (page, pageSize, pageCt) => this.LoadPageAsync<GitLabProjectResponse>(
                context,
                host,
                path,
                page,
                pageSize,
                "repository",
                pageCt,
                filter, requireComplete),
            project => project.Id.ToString(CultureInfo.InvariantCulture),
            $"GitLab's project listing for {normalizedScopePath}",
            ct,
            requireComplete: requireComplete);

        return repositories
            .Where(project => !string.IsNullOrWhiteSpace(project.PathWithNamespace))
            .Select(project => ToRepository(host, project))
            .ToList()
            .AsReadOnly();
    }

    /// <summary>Reads one page of a GitLab listing, following the host's own answer about the next page.</summary>
    /// <remarks>
    ///     A 404 is a scope the connection cannot see, which is an empty result rather than a failure: an
    ///     operator who picked a group they have no access to is told by the empty list, where a fault would
    ///     suggest the connection itself is broken.
    /// </remarks>
    private async Task<ProviderRestPager.RestPage<T>> LoadPageAsync<T>(
        GitLabConnectionVerifier.GitLabConnectionContext context,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        string collectionKind,
        CancellationToken ct,
        string? filter = null, bool requireComplete = false)
    {
        var pageQuery = string.Create(CultureInfo.InvariantCulture, $"per_page={pageSize}&page={page}");
        var query = string.IsNullOrEmpty(filter) ? pageQuery : $"{pageQuery}&{filter}";

        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, path, query),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider").SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return requireComplete
                ? throw new ProviderScopeNotFoundException($"GitLab {collectionKind} discovery failed with status 404.")
                : new ProviderRestPager.RestPage<T>([], HasMore: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitLab {collectionKind} discovery failed with status {(int)response.StatusCode}.");
        }

        var items = await response.Content.ReadFromJsonAsync<IReadOnlyList<T>>(ct) ?? [];
        return new ProviderRestPager.RestPage<T>(items, GitLabPaginationHeaders.ReadGitLabHasMore(response));
    }

    private static RepositoryRef ToRepository(ProviderHostRef host, GitLabProjectResponse project)
    {
        var projectPath = project.PathWithNamespace!.Trim();
        var ownerOrNamespace = project.Namespace?.FullPath;
        if (string.IsNullOrWhiteSpace(ownerOrNamespace))
        {
            var separatorIndex = projectPath.LastIndexOf('/');
            ownerOrNamespace = separatorIndex > 0
                ? projectPath[..separatorIndex]
                : projectPath;
        }

        return new RepositoryRef(
            host,
            project.Id.ToString(CultureInfo.InvariantCulture),
            ownerOrNamespace,
            projectPath, projectPath.Split('/').Last());
    }

    private sealed record GitLabGroupResponse(
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("full_path")]
        string? FullPath);

    private sealed record GitLabProjectResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("path_with_namespace")]
        string? PathWithNamespace,
        [property: JsonPropertyName("namespace")]
        GitLabNamespaceResponse? Namespace);

    private sealed record GitLabNamespaceResponse(
        [property: JsonPropertyName("full_path")]
        string? FullPath);
}
