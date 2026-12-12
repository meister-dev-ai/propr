// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Features.Crawling.Configuration;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.Wiki.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;


namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Discovery;

/// <summary>
///     Azure DevOps-backed discovery service for guided admin configuration flows.
/// </summary>
public class AdoDiscoveryService(
    VssConnectionFactory connectionFactory,
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository) : IProviderAdminDiscoveryService
{
    private const string AzureDevOpsProvider = "azureDevOps";

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    internal async Task<IReadOnlyList<RepositoryRef>> ListScheduledProjectRepositoriesAsync(
        Guid clientId, Guid connectionId, string savedOrganization, string savedProject, CancellationToken ct)
    {
        var selected = await connectionRepository.GetOperationalConnectionByIdAsync(clientId, connectionId, ct).ConfigureAwait(false);
        if (selected is null || selected.Id != connectionId || selected.ClientId != clientId || !selected.IsActive ||
            selected.ProviderFamily != this.Provider ||
            !new AdoReviewSourcePolicy().IsSelectedScopeCompatible(selected.HostBaseUrl, savedOrganization))
        {
            throw new InvalidOperationException("The selected connection is not available for the saved organization.");
        }

        var credentials = AdoProviderAdapterHelpers.ToAdoCredentials(selected);
        AdoProviderAdapterHelpers.EnsureRuntimeCredentialsAvailable(savedOrganization, credentials);
        var connection = await connectionFactory.GetOverviewConnectionAsync(savedOrganization, credentials!, ct).ConfigureAwait(false);
        var projects = await this.GetProjectsAsync(connection, ct).ConfigureAwait(false);
        var matches = projects.Where(project => string.Equals(project.Id.ToString(), savedProject, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
        {
            matches = projects.Where(project => string.Equals(project.Name, savedProject, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        if (matches.Length != 1)
        {
            throw new InvalidOperationException("The saved project does not resolve to one project.");
        }

        var project = matches[0];
        var repositories = await this.ListEnabledRepositoriesAsync(connection, project.Id.ToString(), ct).ConfigureAwait(false);
        return repositories.Select(repository => new RepositoryRef(
            new(this.Provider, savedOrganization), repository.Id.ToString(),
            project.Id.ToString(), project.Id.ToString(), repository.Name, project.Name)).ToArray();
    }

    public Task<GuidedSourceSelection> ResolveGuidedSourceAsync(
        Guid clientId, Guid scopeId, string projectId, ProCursorSourceKind sourceKind,
        CanonicalSourceReferenceDto? reference, CancellationToken ct = default, Guid? connectionId = null) =>
        AdoGuidedDiscovery.ResolveSourceAsync(this, clientId, scopeId, projectId, sourceKind, reference, ct, connectionId);

    public Task<ClientScmScopeDto?> GetScopeAsync(
        Guid clientId,
        Guid scopeId,
        CancellationToken ct = default, Guid? connectionId = null)
    {
        if (connectionId.HasValue)
        {
            return scopeRepository.GetByIdAsync(clientId, connectionId.Value, scopeId, ct);
        }

        return AdoProviderAdapterHelpers.ResolveOrganizationScopeByIdAsync(
            connectionRepository,
            scopeRepository,
            clientId,
            scopeId,
            ct);
    }

    public async Task<IReadOnlyList<ScmDiscoveryProjectOption>> ListProjectOptionsAsync(
        Guid clientId,
        Guid scopeId,
        CancellationToken ct = default, Guid? connectionId = null)
    {
        var (_, _, connection) = await this.ResolveSelectedScopeAsync(clientId, scopeId, connectionId, ct);
        var projects = await this.GetProjectsAsync(connection, ct);

        return projects
            .Select(project => new ScmDiscoveryProjectOption(
                scopeId,
                project.Id.ToString(),
                string.IsNullOrWhiteSpace(project.Name) ? project.Id.ToString() : project.Name))
            .OrderBy(project => project.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The operational lookups find no credentials for an inactive connection, and on <c>dev.azure.com</c> the
    ///     connection factory then falls back to the installation credential, which would verify the identity of the
    ///     installation in place of the connection. The verification therefore reads the connection with its stored
    ///     credentials and fails when they cannot be used.
    /// </remarks>
    public async Task VerifyConnectionAsync(ConnectionDiscoveryContext context, CancellationToken ct = default)
    {
        var selected = await connectionRepository.GetConnectionForVerificationAsync(context.ClientId, context.ConnectionId, ct)
            .ConfigureAwait(false);
        if (selected is null || selected.Id != context.ConnectionId || selected.ClientId != context.ClientId ||
            selected.ProviderFamily != this.Provider || context.Host.Provider != this.Provider ||
            !string.Equals(
                new ProviderHostRef(this.Provider, selected.HostBaseUrl).HostBaseUrl,
                context.Host.HostBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The selected connection is not available for this client and host.");
        }

        var scope = (await scopeRepository.GetByConnectionIdAsync(context.ClientId, context.ConnectionId, ct).ConfigureAwait(false))
                    .FirstOrDefault(candidate => candidate.IsEnabled &&
                                                 candidate.ScopeType.Equals("organization", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(new AdoReviewSourcePolicy().MissingVerificationScopeMessage);
        var credentials = AdoProviderAdapterHelpers.ToAdoCredentials(selected)
                          ?? throw new InvalidOperationException("The Azure DevOps connection stores no credentials that this host can use.");
        var connection = await connectionFactory.GetConnectionAsync(scope.ScopePath, credentials, ct).ConfigureAwait(false);
        await this.GetProjectsAsync(connection, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScmDiscoverySourceOption>> ListSourceOptionsAsync(
        Guid clientId,
        Guid scopeId,
        string projectId,
        ProCursorSourceKind sourceKind,
        CancellationToken ct = default, Guid? connectionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        var (_, _, connection) = await this.ResolveSelectedScopeAsync(clientId, scopeId, connectionId, ct);
        return sourceKind switch
        {
            ProCursorSourceKind.Repository => await this.ListRepositoriesAsync(connection, projectId, ct),
            ProCursorSourceKind.AdoWiki => await this.ListWikisAsync(connection, projectId, ct),
            _ => [],
        };
    }

    public async Task<IReadOnlyList<ScmDiscoveryBranchOption>> ListBranchOptionsAsync(
        Guid clientId,
        Guid scopeId,
        string projectId,
        ProCursorSourceKind sourceKind,
        CanonicalSourceReferenceDto canonicalSourceRef,
        CancellationToken ct = default, Guid? connectionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(canonicalSourceRef);

        var (_, _, connection) = await this.ResolveSelectedScopeAsync(clientId, scopeId, connectionId, ct);
        var repositoryId = await this.ResolveRepositoryIdAsync(
            connection,
            projectId,
            sourceKind,
            canonicalSourceRef,
            ct);
        if (string.IsNullOrWhiteSpace(repositoryId))
        {
            return [];
        }

        var repository = await this.GetRepositoryAsync(connection, projectId, repositoryId, ct);
        var defaultBranch = NormalizeBranchName(repository.DefaultBranch);
        var branches = await this.GetBranchesAsync(connection, projectId, repositoryId, ct);

        return branches
            .Select(branch => NormalizeBranchName(branch.Name))
            .Where(static branchName => !string.IsNullOrWhiteSpace(branchName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(branchName => branchName, StringComparer.OrdinalIgnoreCase)
            .Select(branchName => new ScmDiscoveryBranchOption(
                branchName!,
                string.Equals(branchName, defaultBranch, StringComparison.OrdinalIgnoreCase)))
            .ToList()
            .AsReadOnly();
    }

    public async Task<IReadOnlyList<ScmDiscoveryCrawlFilterOption>> ListCrawlFilterOptionsAsync(
        Guid clientId,
        Guid scopeId,
        string projectId,
        CancellationToken ct = default, Guid? connectionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);

        var (_, _, connection) = await this.ResolveSelectedScopeAsync(clientId, scopeId, connectionId, ct);
        var repositories = await this.ListEnabledRepositoriesAsync(connection, projectId, ct);

        return repositories
            .Select(repository => new ScmDiscoveryCrawlFilterOption(
                new CanonicalSourceReferenceDto(AzureDevOpsProvider, repository.Id.ToString()),
                repository.Name ?? repository.Id.ToString(),
                BuildBranchSuggestions(repository.DefaultBranch)))
            .OrderBy(repository => repository.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();
    }

    protected internal virtual async Task<IReadOnlyList<ScmDiscoverySourceOption>> ListRepositoriesAsync(
        VssConnection connection,
        string projectId,
        CancellationToken ct)
    {
        var repositories = await this.ListEnabledRepositoriesAsync(connection, projectId, ct);

        return repositories
            .Select(repository => new ScmDiscoverySourceOption(
                ProCursorSourceKind.Repository.ToString("G"),
                new CanonicalSourceReferenceDto(AzureDevOpsProvider, repository.Id.ToString()),
                repository.Name ?? repository.Id.ToString(),
                NormalizeBranchName(repository.DefaultBranch)))
            .OrderBy(repository => repository.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();
    }

    protected internal virtual async Task<IReadOnlyList<ScmDiscoverySourceOption>> ListWikisAsync(
        VssConnection connection,
        string projectId,
        CancellationToken ct)
    {
        var wikis = await this.GetWikisAsync(connection, projectId, ct);

        return wikis
            .Select(wiki => new ScmDiscoverySourceOption(
                ProCursorSourceKind.AdoWiki.ToString("G"),
                new CanonicalSourceReferenceDto(AzureDevOpsProvider, wiki.Id.ToString()),
                wiki.Name ?? wiki.Id.ToString(),
                NormalizeBranchName(wiki.Versions?.FirstOrDefault()?.Version)))
            .OrderBy(wiki => wiki.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();
    }

    protected internal virtual async Task<string?> ResolveRepositoryIdAsync(
        VssConnection connection,
        string projectId,
        ProCursorSourceKind sourceKind,
        CanonicalSourceReferenceDto canonicalSourceRef,
        CancellationToken ct)
    {
        if (!string.Equals(canonicalSourceRef.Provider, AzureDevOpsProvider, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return sourceKind switch
        {
            ProCursorSourceKind.Repository => canonicalSourceRef.Value,
            ProCursorSourceKind.AdoWiki => await this.ResolveWikiRepositoryIdAsync(
                connection,
                projectId,
                canonicalSourceRef.Value,
                ct),
            _ => null,
        };
    }

    private static IReadOnlyList<ScmDiscoveryBranchOption> BuildBranchSuggestions(string? defaultBranch)
    {
        var normalizedDefaultBranch = NormalizeBranchName(defaultBranch);
        if (string.IsNullOrWhiteSpace(normalizedDefaultBranch))
        {
            return [];
        }

        return [new ScmDiscoveryBranchOption(normalizedDefaultBranch, true)];
    }

    private static string? NormalizeBranchName(string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return null;
        }

        return branchName.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
            ? branchName["refs/heads/".Length..]
            : branchName;
    }

    protected internal virtual async Task<string?> ResolveWikiRepositoryIdAsync(
        VssConnection connection,
        string projectId,
        string wikiId,
        CancellationToken ct)
    {
        var wikis = await this.GetWikisAsync(connection, projectId, ct);
        var wiki = wikis.FirstOrDefault(candidate => string.Equals(
            candidate.Id.ToString(),
            wikiId,
            StringComparison.OrdinalIgnoreCase));
        if (wiki is null || wiki.RepositoryId == Guid.Empty)
        {
            return null;
        }

        return wiki.RepositoryId.ToString();
    }

    private async Task<(ClientAdoOrganizationScopeDto Scope, AdoConnectionCredentials? Credentials, VssConnection Connection)> ResolveSelectedScopeAsync(
        Guid clientId, Guid scopeId, Guid? connectionId, CancellationToken ct)
    {
        if (!connectionId.HasValue)
        {
            return await this.ResolveScopeAsync(clientId, scopeId, ct).ConfigureAwait(false);
        }

        var scope = await scopeRepository.GetByIdAsync(clientId, connectionId.Value, scopeId, ct).ConfigureAwait(false);
        if (scope is null || !scope.IsEnabled || scope.ClientId != clientId || scope.ConnectionId != connectionId ||
            !scope.ScopeType.Equals("organization", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The selected organization scope does not belong to this connection.");
        }

        var selectedConnection = await connectionRepository.GetOperationalConnectionByIdAsync(clientId, connectionId.Value, ct).ConfigureAwait(false);
        if (selectedConnection is null || !selectedConnection.IsActive || selectedConnection.Id != connectionId.Value ||
            selectedConnection.ClientId != clientId || selectedConnection.ProviderFamily != this.Provider)
        {
            throw new InvalidOperationException("The selected connection is not available for this client.");
        }

        var credentials = AdoProviderAdapterHelpers.ToAdoCredentials(selectedConnection);
        AdoProviderAdapterHelpers.EnsureRuntimeCredentialsAvailable(scope.ScopePath, credentials);
        var connection = await connectionFactory.GetConnectionAsync(scope.ScopePath, credentials, ct).ConfigureAwait(false);
        return (AdoProviderAdapterHelpers.ToAdoOrganizationScopeDto(scope), credentials, connection);
    }

    protected internal virtual async
        Task<(ClientAdoOrganizationScopeDto Scope, AdoConnectionCredentials? Credentials, VssConnection Connection
            )> ResolveScopeAsync(
            Guid clientId,
            Guid organizationScopeId,
            CancellationToken ct)
    {
        var scope = await AdoProviderAdapterHelpers.ResolveOrganizationScopeByIdAsync(
                        connectionRepository,
                        scopeRepository,
                        clientId,
                        organizationScopeId,
                        ct)
                    ?? throw new KeyNotFoundException($"Organization scope {organizationScopeId} was not found for client {clientId}.");

        if (!scope.IsEnabled)
        {
            throw new InvalidOperationException("The selected organization scope is disabled.");
        }

        var organizationUrl = scope.ScopePath;
        var credentials = await AdoProviderAdapterHelpers.ResolveScopeCredentialsAsync(connectionRepository, scope, ct);
        AdoProviderAdapterHelpers.EnsureRuntimeCredentialsAvailable(organizationUrl, credentials);
        var connection = await connectionFactory.GetConnectionAsync(organizationUrl, credentials, ct);
        return (AdoProviderAdapterHelpers.ToAdoOrganizationScopeDto(scope), credentials, connection);
    }

    protected internal virtual async Task<IReadOnlyList<TeamProjectReference>> GetProjectsAsync(
        VssConnection connection,
        CancellationToken ct)
    {
        var projectClient = await connection.GetClientAsync<ProjectHttpClient>(ct);
        var projects = await projectClient.GetProjects(top: 500, skip: 0, continuationToken: null);
        return projects.ToList().AsReadOnly();
    }

    // Azure DevOps lists disabled repositories as well, and refuses every read of one with TF401019. Discovery offers
    // only the repositories that can be read.
    private async Task<IReadOnlyList<GitRepository>> ListEnabledRepositoriesAsync(VssConnection connection, string projectId, CancellationToken ct)
    {
        var repositories = await this.GetRepositoriesAsync(connection, projectId, ct).ConfigureAwait(false);
        return repositories.Where(repository => repository.IsDisabled != true).ToList().AsReadOnly();
    }

    protected internal virtual async Task<IReadOnlyList<GitRepository>> GetRepositoriesAsync(
        VssConnection connection,
        string projectId,
        CancellationToken ct)
    {
        var gitClient = await connection.GetClientAsync<GitHttpClient>(ct);
        var repositories = await gitClient.GetRepositoriesAsync(projectId, includeHidden: false, cancellationToken: ct);
        return repositories.ToList().AsReadOnly();
    }

    protected internal virtual Task<GitRepository> GetRepositoryAsync(
        VssConnection connection,
        string projectId,
        string repositoryId,
        CancellationToken ct)
    {
        var gitClient = connection.GetClient<GitHttpClient>();
        return gitClient.GetRepositoryAsync(projectId, repositoryId, cancellationToken: ct);
    }

    protected internal virtual async Task<IReadOnlyList<GitBranchStats>> GetBranchesAsync(
        VssConnection connection,
        string projectId,
        string repositoryId,
        CancellationToken ct)
    {
        var gitClient = await connection.GetClientAsync<GitHttpClient>(ct);
        var branches = await gitClient.GetBranchesAsync(projectId, repositoryId, cancellationToken: ct);
        return branches.ToList().AsReadOnly();
    }

    protected internal virtual async Task<IReadOnlyList<WikiV2>> GetWikisAsync(
        VssConnection connection,
        string projectId,
        CancellationToken ct)
    {
        var wikiClient = await connection.GetClientAsync<WikiHttpClient>(ct);
        var wikis = await wikiClient.GetAllWikisAsync(projectId, null, ct);
        return wikis.ToList().AsReadOnly();
    }
}
