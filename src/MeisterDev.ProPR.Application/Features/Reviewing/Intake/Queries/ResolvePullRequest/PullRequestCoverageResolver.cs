// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;

/// <summary>The coordinates of a pull request in one client, as a request for its coverage names them.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
/// <param name="IsCustomerRequest">
///     Whether the request comes through a tenant machine credential of the hosted platform. Such a request is covered
///     by a configuration only.
/// </param>
internal sealed record PullRequestCoverageRequest(
    Guid ClientId,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    bool IsCustomerRequest);

/// <summary>
///     Decides whether a client governs a pull request: a crawl or webhook configuration of the client covers its
///     coordinates, or the pull request index lists its repository for an enabled scope on an active connection of the
///     client. The start of a review by coordinates and the PR view apply the same rule, so a client that may start a
///     review of a pull request is the client whose connection the view reads it with.
/// </summary>
/// <remarks>
///     <para>
///         Matching is by exact agreement on the scope path and the project key, compared without case. A configuration
///         that names no repositories covers its whole scope. A configuration that names repositories and recorded their
///         provider identities covers only those. A configuration whose named repositories carry no identity covers its
///         scope, because webhook filters record names where the caller has an identity.
///     </para>
///     <para>
///         When no configuration covers the coordinates, a repository of the pull request index counts as coverage. The
///         source must belong to the same client, agree on the scope path, the project key and the repository identifier,
///         and a scope that listed the repository must still exist, be enabled and belong to an active connection of the
///         client. A configuration wins when both match, because it carries the review settings the client chose for the
///         repository. A request through a tenant machine credential gets no index coverage, because the hosted platform
///         limits the number of enabled review targets of a customer and a repository of the index need not be one.
///     </para>
/// </remarks>
public sealed class PullRequestCoverageResolver(
    ICrawlConfigurationRepository crawlConfigurationRepository,
    IWebhookConfigurationRepository webhookConfigurationRepository,
    IScmProviderRegistry providerRegistry,
    IPullRequestIndexStore? indexStore = null,
    IClientScmConnectionRepository? connectionRepository = null,
    IClientScmScopeRepository? scopeRepository = null)
{
    /// <summary>Returns whether the client governs the pull request at the given coordinates of the provider family.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="provider">The provider family of the pull request.</param>
    /// <param name="providerScopePath">The scope coordinate that review jobs of the client record for the repository.</param>
    /// <param name="providerProjectKey">The project coordinate that review jobs of the client record for the repository.</param>
    /// <param name="repositoryId">The repository coordinate.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> CoversAsync(
        Guid clientId,
        ScmProvider provider,
        string providerScopePath,
        string providerProjectKey,
        string repositoryId,
        CancellationToken ct)
    {
        var request = new PullRequestCoverageRequest(clientId, providerScopePath, providerProjectKey, repositoryId, false);
        return await this.FindAsync(request, ct, provider: provider).ConfigureAwait(false) is not null;
    }

    /// <summary>
    ///     Finds the configuration that both authorizes the request and names the provider family it runs against,
    ///     preferring one that describes the repository.
    /// </summary>
    /// <param name="request">The coordinates to cover.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="authoritativeRepository">The repository as the provider described it, once ProPR asked the provider.</param>
    /// <param name="provider">The provider family the coverage must have, once it is known.</param>
    internal async Task<PullRequestCoverage?> FindAsync(
        PullRequestCoverageRequest request,
        CancellationToken ct,
        RepositoryRef? authoritativeRepository = null,
        ScmProvider? provider = null)
    {
        Guid[] clientIds = [request.ClientId];
        var crawlConfigurations = await crawlConfigurationRepository.GetByClientIdsAsync(clientIds, ct);
        var webhookConfigurations = await webhookConfigurationRepository.GetByClientIdsAsync(clientIds, ct);

        if (request.IsCustomerRequest)
        {
            var targets = await crawlConfigurationRepository.GetManagementTargetsAsync(request.ClientId, ct).ConfigureAwait(false);
            if (targets.Any(target => target.ClientId == request.ClientId && target.ReviewTargetLifecycle != ReviewTargetLifecycle.Enabled &&
                                      (provider is null || target.Provider == provider) && Matches(
                                          target.ProviderScopePath.TrimEnd('/'), request.ProviderScopePath.TrimEnd('/')) &&
                                      Matches(target.ProviderProjectKey, request.ProviderProjectKey) && target.RepoFilters.Count == 1 &&
                                      target.RepoFilters[0].CanonicalSourceRef is { } reference &&
                                      providerRegistry.GetSourceIdentityPolicy(target.Provider).MatchesCapturedRepository(
                                          reference.Value, target.RepoFilters[0].RepositoryName, target.ProviderProjectKey,
                                          authoritativeRepository?.ExternalRepositoryId ?? request.RepositoryId,
                                          authoritativeRepository?.ProjectPath ?? request.RepositoryId, normalizeWhitespace: true)))
            {
                return null;
            }
        }

        var coverages = new List<PullRequestCoverage>(crawlConfigurations.Count + webhookConfigurations.Count);
        coverages.AddRange(crawlConfigurations.Select(PullRequestCoverage.FromCrawlConfiguration));
        coverages.AddRange(
            webhookConfigurations.Select(configuration => PullRequestCoverage.FromWebhookConfiguration(
                configuration, providerRegistry.CompatibilityCodec.ResolveCoverageProvider(configuration.ProviderType))));

        var configured = coverages
            // Scoping the read to the client is not enough on its own: a repository that over-returns would
            // otherwise let one client's request run under another client's configuration.
            .Where(coverage => coverage.ClientId == request.ClientId
                               && (provider is null || coverage.Provider == provider)
                               && Matches(coverage.ProviderScopePath, request.ProviderScopePath)
                               && Matches(coverage.ProviderProjectKey, request.ProviderProjectKey)
                               && (authoritativeRepository is not null && coverage.IsCanonicalRepositoryTarget
                                   ? this.MatchesCanonicalRepository(coverage, authoritativeRepository)
                                   : CoversRepository(coverage, request.RepositoryId)))
            // An inactive configuration still authorizes. Switching a crawl or webhook configuration off
            // means "stop starting reviews by yourself", not "revoke the right to ask for one", and asking
            // by hand against an otherwise idle configuration is a mode that installations run in.
            .OrderByDescending(coverage => this.CanonicalTargetPriority(coverage, request.RepositoryId, authoritativeRepository))
            .ThenByDescending(coverage => FindNamedRepository(coverage, request.RepositoryId) is not null)
            .ThenByDescending(coverage => coverage.IsActive)
            .FirstOrDefault();

        // A tenant machine credential acts for a customer of the hosted platform. The plan of such a customer limits
        // the number of enabled review targets, so a request through it is covered by a configuration only. Index
        // coverage would let it review a repository of an enabled scope that is not a review target.
        if (configured is not null || request.IsCustomerRequest)
        {
            return configured;
        }

        return await this.FindIndexedRepositoryAsync(request, provider, ct);
    }

    /// <summary>Returns whether the single repository that a canonical repository target names is the given repository.</summary>
    internal bool MatchesCanonicalRepository(PullRequestCoverage coverage, RepositoryRef repository)
    {
        if (!coverage.IsCanonicalRepositoryTarget)
        {
            return false;
        }

        var named = coverage.CoveredRepositories[0];
        return providerRegistry.GetSourceIdentityPolicy(coverage.Provider).MatchesCapturedRepository(
            named.ExternalRepositoryId!, named.Name, coverage.ProviderProjectKey,
            repository.ExternalRepositoryId, repository.ProjectPath);
    }

    /// <summary>Returns the repository of a coverage whose provider identity is the given repository coordinate.</summary>
    internal static CoveredRepository? FindNamedRepository(PullRequestCoverage coverage, string repositoryId)
    {
        return coverage.CoveredRepositories.FirstOrDefault(repository =>
            string.Equals(repository.ExternalRepositoryId, repositoryId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Finds the repository in the pull request index of the client, for coordinates that no crawl or webhook
    ///     configuration covers.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The index keeps a repository until an enumeration of the client's scopes completes without finding it,
    ///         and an enumeration with a failure keeps every stored repository. The index is therefore no proof that a
    ///         scope still covers the repository. The connections and their scopes are read again here, so a connection
    ///         or a scope that an administrator switched off or removed stops covering its repositories at once.
    ///     </para>
    ///     <para>
    ///         A source covers the coordinates when one of the scopes that listed it in the last enumeration is enabled
    ///         and belongs to an active connection of the client. The source records one connection, and two
    ///         connections of the client can list the same repository, so the scope can belong to another connection
    ///         than the one the source records; the source then covers the coordinates when its own connection is
    ///         inactive. The coverage carries no connection: the review reads the pull request with the credentials
    ///         that the client has for the host. A source that the index stored before it recorded the scopes covers
    ///         nothing until the next enumeration finds its repository again.
    ///     </para>
    /// </remarks>
    private async Task<PullRequestCoverage?> FindIndexedRepositoryAsync(
        PullRequestCoverageRequest request,
        ScmProvider? provider,
        CancellationToken ct)
    {
        if (indexStore is null || connectionRepository is null || scopeRepository is null)
        {
            return null;
        }

        var sources = await indexStore.FindSourcesAsync(request.ClientId, request.RepositoryId, ct).ConfigureAwait(false);
        var matching = sources
            .Where(source => source.ClientId == request.ClientId
                             && (provider is null || source.Provider == provider)
                             && Matches(source.ProviderScopePath, request.ProviderScopePath)
                             && Matches(source.ProviderProjectKey, request.ProviderProjectKey)
                             && string.Equals(source.RepositoryId, request.RepositoryId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matching.Count == 0)
        {
            return null;
        }

        matching = matching.Where(source => source.ScopeIds is { Count: > 0 }).ToList();
        if (matching.Count == 0)
        {
            return null;
        }

        var connections = await connectionRepository.GetByClientIdAsync(request.ClientId, ct).ConfigureAwait(false);
        var active = connections
            .Where(connection => connection.IsActive && connection.ClientId == request.ClientId)
            .Select(connection => connection.Id)
            .ToList();
        var enabledScopes = new HashSet<Guid>();
        foreach (var connectionId in active)
        {
            var scopes = await scopeRepository.GetByConnectionIdAsync(request.ClientId, connectionId, ct).ConfigureAwait(false);
            enabledScopes.UnionWith(
                scopes.Where(scope => scope.IsEnabled && scope.ClientId == request.ClientId && scope.ConnectionId == connectionId)
                    .Select(scope => scope.Id));
        }

        var indexed = matching.FirstOrDefault(source => source.ScopeIds!.Any(enabledScopes.Contains));
        return indexed is null ? null : PullRequestCoverage.FromIndexSource(indexed);
    }

    private int CanonicalTargetPriority(PullRequestCoverage coverage, string requestedId, RepositoryRef? repository)
    {
        if (!coverage.IsCanonicalRepositoryTarget)
        {
            return 0;
        }

        if (repository is not null && string.Equals(
                coverage.CoveredRepositories[0].ExternalRepositoryId, repository.ExternalRepositoryId, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (repository is not null && this.MatchesCanonicalRepository(coverage, repository))
        {
            return 2;
        }

        return FindNamedRepository(coverage, requestedId) is not null ? 1 : 0;
    }

    /// <summary>
    ///     Decides whether a configuration that matches the scope covers this particular repository.
    /// </summary>
    /// <remarks>
    ///     A configuration that names repositories and recorded their provider identities can answer the question
    ///     exactly, and is held to it: accepting an unnamed repository there would let one covered repository's
    ///     coordinates carry a request aimed at any other repository in the scope. A configuration that names nothing
    ///     covers its whole scope by definition, and a configuration whose named repositories carry no identity cannot be
    ///     checked at all, because webhook filters record names where the caller only has an identity. Refusing those
    ///     two would reject requests that are legitimate, so the check applies where it can decide.
    /// </remarks>
    private static bool CoversRepository(PullRequestCoverage coverage, string repositoryId)
    {
        if (coverage.CoveredRepositories.Count == 0)
        {
            return true;
        }

        var identified = coverage.CoveredRepositories
            .Where(repository => !string.IsNullOrWhiteSpace(repository.ExternalRepositoryId))
            .ToList();

        return identified.Count == 0
               || identified.Any(repository =>
                   string.Equals(repository.ExternalRepositoryId, repositoryId, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Matches(string? configured, string? requested)
    {
        return string.Equals(configured?.Trim(), requested?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
