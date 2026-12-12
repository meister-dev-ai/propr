// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Serves the PR view: the clients that reach a pull request, the identity behind legacy coordinates, the overview of
///     the pull request in one client, and its review jobs in every client the caller may read.
/// </summary>
/// <remarks>
///     A client reaches a pull request when its pull request index lists the pull request or when it has a review job of
///     the pull request. The coordinates of the pull request in the client come from the index source, which records the
///     coordinates that review jobs of the client use, and otherwise from the newest review job. The stores of blocks,
///     watermarks and memory records compare coordinates exactly, so ProPR reads them under the coordinates of the index
///     source and under the coordinates of every review job of the pull request in the client. The overview reads only
///     stored data: the index and the review jobs. It reads nothing from the provider.
/// </remarks>
public sealed class PullRequestViewService(
    IPullRequestIndexStore indexStore,
    IPullRequestViewReviewReader reviewReader,
    IClientAdminService clientAdminService,
    PullRequestCoverageResolver coverageResolver,
    IThreadMemoryRepository memoryRepository,
    IPullRequestReviewSuppressionStore? suppressionStore = null,
    IBlockedPullRequestStore? blockedStore = null)
{
    /// <summary>The most review jobs one page of the Reviews tab returns.</summary>
    public const int MaxPageSize = 100;

    private const int ThreadPassLimit = 50;

    // The contributing memory records of the Reviews tab come from the protocols of the newest jobs of the shown client.
    // Each job adds a read of its protocol events, so the read stops at this number of jobs, and the answer states it
    // when the client has more.
    private const int ContributionJobLimit = 20;

    /// <summary>
    ///     Lists the clients that the caller reaches and that reach the pull request, ordered by name, and selects the
    ///     client the PR view opens when the link names none.
    /// </summary>
    /// <remarks>
    ///     A user reaches the clients of their roles, viewers included. A platform administrator reaches every active
    ///     client, because the list holds metadata only, and the list marks the clients whose content the administrator
    ///     may read. The view opens the first client whose content the caller may read.
    /// </remarks>
    /// <param name="caller">The roles of the user, or the clients whose content a platform administrator may read.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewClientList> ListClientsAsync(
        PullRequestHubCaller caller,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        var names = await this.ActiveClientsAsync(clientId => caller.Roles is not { } roles || roles.ContainsKey(clientId), ct)
            .ConfigureAwait(false);
        var locations = await this.LocateAsync(names, identity, ct).ConfigureAwait(false);

        var clients = new List<PullRequestViewClient>(locations.Count);
        foreach (var location in locations)
        {
            var covered = await coverageResolver.CoversAsync(
                    location.ClientId, identity.Provider, location.ProviderScopePath, location.ProviderProjectKey, location.RepositoryId, ct)
                .ConfigureAwait(false);
            ClientRole? role = caller.Roles is { } roles && roles.TryGetValue(location.ClientId, out var held) ? held : null;
            clients.Add(
                new PullRequestViewClient(
                    location.ClientId,
                    location.ClientName,
                    role,
                    location.ProviderScopePath,
                    location.ProviderProjectKey,
                    location.RepositoryId,
                    location.Entry is not null,
                    covered,
                    caller.Roles is not null || caller.ContentClients?.Contains(location.ClientId) == true));
        }

        var ordered = clients.OrderBy(client => client.ClientName, StringComparer.OrdinalIgnoreCase).ThenBy(client => client.ClientId).ToList();
        return new PullRequestViewClientList(ordered, SelectDefaultClient(ordered));
    }

    /// <summary>
    ///     Selects the client the PR view opens when the link names none: the first client whose content the caller may
    ///     read, or the first client when the caller may read none, so the view can ask a platform administrator for an
    ///     elevation.
    /// </summary>
    /// <param name="clients">The clients that reach the pull request, ordered by name.</param>
    public static Guid? SelectDefaultClient(IReadOnlyList<PullRequestViewClient> clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        return (clients.FirstOrDefault(client => client.ContentReadable) ?? clients.FirstOrDefault())?.ClientId;
    }

    /// <summary>
    ///     Maps the legacy coordinates of a pull request in one client (scope, project, repository and number) to its
    ///     identity.
    /// </summary>
    /// <remarks>
    ///     The newest review job of the client at the coordinates gives the host: the host it recorded, or the host of its
    ///     scope coordinate when it recorded none. Without such a job, the pull request index of the client gives the
    ///     host when exactly one host lists the repository with a pull request of that number. The repository identifier
    ///     alone can name repositories on several hosts, so ProPR returns no identity when more than one host matches.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="providerScopePath">The scope coordinate, or null to match any scope.</param>
    /// <param name="providerProjectKey">The project coordinate, or null to match any project.</param>
    /// <param name="repositoryId">The repository coordinate.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The identity, or null when neither a review job nor the index of the client names one host.</returns>
    public async Task<PullRequestIdentity?> ResolveLegacyAsync(
        Guid clientId,
        string? providerScopePath,
        string? providerProjectKey,
        string repositoryId,
        int number,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        var job = await reviewReader.FindLegacyJobAsync(clientId, Blank(providerScopePath), Blank(providerProjectKey), repositoryId, number, ct)
            .ConfigureAwait(false);
        if (job is not null && HostOfRecord(job.Provider, job.HostBaseUrl, job.OrganizationUrl) is { } host)
        {
            return new PullRequestIdentity(job.Provider, host, job.RepositoryId, number);
        }

        var sources = (await indexStore.FindSourcesAsync(clientId, repositoryId, ct).ConfigureAwait(false))
            .Where(candidate => candidate.ClientId == clientId &&
                                MatchesOptional(candidate.ProviderScopePath, providerScopePath) &&
                                MatchesOptional(candidate.ProviderProjectKey, providerProjectKey) &&
                                string.Equals(candidate.RepositoryId.Trim(), repositoryId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        var listing = new List<PullRequestIndexSource>();
        foreach (var source in sources)
        {
            var entries = await indexStore.GetEntriesAsync(source.Id, [number], ct).ConfigureAwait(false);
            if (entries.ContainsKey(number))
            {
                listing.Add(source);
            }
        }

        var hosts = listing
            .GroupBy(source => (source.Provider, Host: source.HostBaseUrl.Trim().TrimEnd('/').ToLowerInvariant()))
            .ToList();
        if (hosts.Count != 1)
        {
            return null;
        }

        var chosen = hosts[0].First();
        return new PullRequestIdentity(chosen.Provider, chosen.HostBaseUrl, chosen.RepositoryId, number);
    }

    /// <summary>
    ///     Finds the pull request in one client: its coordinates in the client, the connection of the index source that
    ///     lists its repository, and every coordinate set under which the stores of the client can hold its data.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The location, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewLocation?> LocateAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var names = await this.ActiveClientsAsync(candidate => candidate == clientId, ct).ConfigureAwait(false);
        var location = (await this.LocateAsync(names, identity, ct).ConfigureAwait(false)).SingleOrDefault();
        if (location is null)
        {
            return null;
        }

        var stored = await this.StoredCoordinatesAsync(location, identity, ct).ConfigureAwait(false);
        return new PullRequestViewLocation(
            location.ClientId,
            location.ClientName,
            location.ProviderScopePath,
            location.ProviderProjectKey,
            location.RepositoryId,
            RepositoryPathOf(location),
            location.Source?.ConnectionId,
            stored);
    }

    /// <summary>
    ///     Reads the head commits that the completed review jobs of the pull request in one client reviewed, in lower case,
    ///     newest job first and each commit once.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<string>> ReadReviewedHeadsAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return reviewReader.ReadReviewedHeadsAsync(clientId, identity, ct);
    }

    /// <summary>Reads the overview of the pull request in one client from the pull request index and the review jobs.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The overview, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewOverview?> GetOverviewAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var names = await this.ActiveClientsAsync(candidate => candidate == clientId, ct).ConfigureAwait(false);
        var location = (await this.LocateAsync(names, identity, ct).ConfigureAwait(false)).SingleOrDefault();
        if (location is null)
        {
            return null;
        }

        var coordinates = new PullRequestViewCoordinates(
            location.ClientId, location.ClientName, location.ProviderScopePath, location.ProviderProjectKey, location.RepositoryId);
        var job = location.LatestJob;
        var latestReview = job is null ? null : new PullRequestHubReview(job.JobId, job.ClientId, job.Status, job.SubmittedAt, job.HeadSha);
        var stored = await this.StoredCoordinatesAsync(location, identity, ct).ConfigureAwait(false);
        var blocked = await this.BlockedCoordinatesAsync(clientId, stored, identity.Number, ct).ConfigureAwait(false);
        var suppressed = await this.IsSuppressedAsync(location, stored, identity.Number, ct).ConfigureAwait(false);
        var watermark = await reviewReader.ReadWatermarkAsync(clientId, stored, identity.Number, ct).ConfigureAwait(false);
        var pendingReview = PrReviewRollup.ResolvePendingReview(watermark);
        // The stop of the PR view sends the coordinates of the client, and the activity selects the jobs by the same rule as
        // the stop. Without an index source, the repository identifier comes from a review job and can be a bare name.
        var scope = PullRequestReviewMatch.ScopeToCompare(
            location.Source is not null, location.ProviderScopePath, location.ProviderProjectKey, location.RepositoryId);
        var activity = job is null
            ? PullRequestReviewActivity.None
            : await reviewReader.ReadReviewActivityAsync(clientId, identity, scope, ct).ConfigureAwait(false);
        var reviewCoordinates = job is null
            ? null
            : new PullRequestViewCoordinates(location.ClientId, location.ClientName, job.ProviderScopePath, job.ProviderProjectKey, job.RepositoryId);

        if (location.Source is { } source && location.Entry is { } entry)
        {
            var item = entry.Item;
            return new PullRequestViewOverview(
                identity,
                coordinates,
                PullRequestViewSource.Index,
                source.OwnerDisplayName,
                source.DisplayPath,
                source.RepositoryName,
                item.Title,
                item.State,
                item.Author,
                item.CreatedAt,
                item.UpdatedAt,
                item.ClosedAt,
                item.SourceBranch,
                item.TargetBranch,
                item.HeadSha,
                item.WebUrl,
                entry.BuildStatus,
                entry.Reviewers,
                PullRequestHubService.Summarize(entry.Reviewers),
                latestReview,
                blocked,
                suppressed,
                pendingReview,
                reviewCoordinates,
                activity);
        }

        // The index of the client does not list the pull request, so the newest review job describes it. A job records
        // no state, no votes and no build status.
        var repositoryName = job?.RepositoryName ?? location.Source?.RepositoryName;
        return new PullRequestViewOverview(
            identity,
            coordinates,
            PullRequestViewSource.ReviewJob,
            location.Source?.OwnerDisplayName,
            location.Source?.DisplayPath ?? repositoryName ?? location.RepositoryId,
            repositoryName,
            job?.Title,
            null,
            job?.AuthorLogin is { } login ? new PullRequestIndexPerson(login, job.AuthorDisplayName ?? login) : null,
            null,
            null,
            null,
            job?.SourceBranch,
            job?.TargetBranch,
            job?.HeadSha,
            null,
            PullRequestBuildStatus.None,
            [],
            PullRequestVoteSummary.None,
            latestReview,
            blocked,
            suppressed,
            pendingReview,
            reviewCoordinates,
            activity);
    }

    /// <summary>
    ///     Lists the review jobs and thread passes of the pull request in every client the caller reaches, and the memory
    ///     records of the requested client.
    /// </summary>
    /// <param name="caller">The roles of the user, or the clients whose content a platform administrator may read.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="clientId">The client whose memory records the answer holds, or null for none.</param>
    /// <param name="page">The page of review jobs, from 1.</param>
    /// <param name="pageSize">The size of a page, from 1 to <see cref="MaxPageSize" />.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewReviews> ListReviewsAsync(
        PullRequestHubCaller caller,
        PullRequestIdentity identity,
        Guid? clientId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        var names = await this.ActiveClientsAsync(caller.Reaches, ct).ConfigureAwait(false);
        var size = Math.Clamp(pageSize, 1, MaxPageSize);

        // The offset is computed in 64 bits, so a page number near the maximum of an integer reads an empty page and
        // does not wrap around to the first one.
        var skip = (int)Math.Min(((long)Math.Max(1, page) - 1) * size, int.MaxValue);
        var clientIds = names.Keys.ToList();

        var jobs = await reviewReader.ReadJobsAsync(clientIds, identity, skip, size, ct).ConfigureAwait(false);
        var passes = await reviewReader.ReadThreadPassesAsync(clientIds, identity, ThreadPassLimit, ct).ConfigureAwait(false);
        var totals = jobs.Totals;
        var cost = PrReviewRollup.AggregateCost(totals.Breakdown, totals.UsageMissingFromBreakdown);
        var listed = totals.ClientIds
            .Concat(passes.ClientIds)
            .Distinct()
            .Where(names.ContainsKey)
            .Select(id => new PullRequestViewClientName(id, names[id]))
            .OrderBy(client => client.ClientName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(client => client.ClientId)
            .ToList();

        PullRequestViewMemories? memories = null;
        if (clientId is { } requested && names.ContainsKey(requested))
        {
            memories = await this.ReadMemoriesAsync(requested, names, identity, ct).ConfigureAwait(false);
        }

        return new PullRequestViewReviews(
            listed,
            totals.Count,
            totals.TotalInputTokens,
            totals.TotalOutputTokens,
            totals.Breakdown,
            totals.BreakdownConsistent,
            cost.TotalEstimatedCostUsd,
            cost.CostIsApproximate,
            jobs.Page,
            passes.Newest,
            passes.Total,
            passes.TotalEstimatedCostUsd,
            passes.CostIsApproximate,
            memories);
    }

    private static bool MatchesOptional(string stored, string? requested) =>
        string.IsNullOrWhiteSpace(requested) ||
        string.Equals(stored.Trim().TrimEnd('/'), requested.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<PullRequestViewMemories?> ReadMemoriesAsync(
        Guid clientId,
        IReadOnlyDictionary<Guid, string> names,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        var location = (await this.LocateAsync(new Dictionary<Guid, string> { [clientId] = names[clientId] }, identity, ct)
            .ConfigureAwait(false)).SingleOrDefault();
        if (location is null)
        {
            return null;
        }

        var samples = await reviewReader.ReadContributionPayloadsAsync(clientId, identity, ContributionJobLimit, ct).ConfigureAwait(false);
        var stored = await this.StoredCoordinatesAsync(location, identity, ct).ConfigureAwait(false);
        var rollup = await PrReviewRollup.ReadMemoriesAsync(memoryRepository, clientId, stored, identity.Number, samples.Payloads, ct)
            .ConfigureAwait(false);
        return new PullRequestViewMemories(clientId, rollup, samples.JobsLeftOut ? ContributionJobLimit : null);
    }

    private async Task<Dictionary<Guid, string>> ActiveClientsAsync(Func<Guid, bool> reaches, CancellationToken ct)
    {
        var clients = await clientAdminService.GetAllAsync(ct).ConfigureAwait(false);
        return clients
            .Where(client => client.IsActive && reaches(client.Id))
            .ToDictionary(client => client.Id, client => client.DisplayName);
    }

    // The clients among the given ones whose index lists the pull request or that have a review job of it. The review
    // actions send the coordinates of the location, and the coverage check compares them with those of the index source.
    // An Azure DevOps job can name the project by its identifier where the source names it by its name, so the index
    // source gives the coordinates whenever the client has one for the repository, also when it has no entry for this
    // pull request. The newest job gives them only to a client without such a source. The coordinates of every review
    // job stay in StoredCoordinatesAsync for the lookups of stored data.
    private async Task<List<ClientLocation>> LocateAsync(
        IReadOnlyDictionary<Guid, string> names,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        if (names.Count == 0)
        {
            return [];
        }

        var clientIds = names.Keys.ToList();
        var matches = await indexStore.FindPullRequestAsync(clientIds, identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number, ct)
            .ConfigureAwait(false);
        var jobs = (await reviewReader.GetLatestJobsAsync(clientIds, identity, ct).ConfigureAwait(false))
            .GroupBy(job => job.ClientId)
            .ToDictionary(group => group.Key, group => group.MaxBy(job => job.SubmittedAt)!);

        var locations = new List<ClientLocation>();
        foreach (var clientId in clientIds)
        {
            var indexed = matches
                .Where(match => match.Source.ClientId == clientId && match.Entry is not null)
                .OrderByDescending(match => match.Entry!.Item.UpdatedAt)
                .ThenByDescending(match => match.Entry!.DetailsAt)
                .FirstOrDefault();
            jobs.TryGetValue(clientId, out var job);
            if (indexed is null && job is null)
            {
                continue;
            }

            var source = indexed?.Source ?? matches.FirstOrDefault(match => match.Source.ClientId == clientId)?.Source;
            locations.Add(
                source is not null
                    ? new ClientLocation(
                        clientId, names[clientId], source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId, source, indexed?.Entry, job)
                    : new ClientLocation(clientId, names[clientId], job!.ProviderScopePath, job.ProviderProjectKey, job.RepositoryId, null, null, job));
        }

        return locations;
    }

    // A stop records the coordinates of its request, which can be those of a review job: for an Azure DevOps repository
    // the job can name the project by its identifier where the index names it by its name. The suppression store
    // compares the normalized key exactly, so the suppression is looked up under the same coordinate sets as the block
    // and the watermark, and every suppression found must still hold for the head that the index last saw.
    private async Task<bool> IsSuppressedAsync(ClientLocation location, IReadOnlyList<PrCoordinates> coordinates, int number, CancellationToken ct)
    {
        if (suppressionStore is null)
        {
            return false;
        }

        var keys = coordinates
            .Select(coordinate => new PullRequestReviewSuppressionKey(
                    location.ClientId, coordinate.ProviderScopePath, coordinate.ProviderProjectKey, coordinate.RepositoryId, number)
                .Normalize())
            .Distinct();
        foreach (var key in keys)
        {
            var suppression = await suppressionStore.GetAsync(key, ct).ConfigureAwait(false);
            if (suppression is not null && (location.Entry is null || PullRequestHubService.SuppressionHolds(suppression, location.Entry)))
            {
                return true;
            }
        }

        return false;
    }

    // A record that ProPR wrote before it recorded the host has only its scope coordinate. Every provider family stores
    // an absolute address there: the organization address for Azure DevOps and the address of the host for GitHub,
    // GitLab and Forgejo. The authority of that address is the host, as ReviewJob.ProviderHost derives it.
    private static string? HostOfRecord(ScmProvider provider, string? hostBaseUrl, string providerScopePath)
    {
        if (!string.IsNullOrWhiteSpace(hostBaseUrl))
        {
            return hostBaseUrl;
        }

        return Uri.TryCreate(providerScopePath.Trim(), UriKind.Absolute, out _) ? new ProviderHostRef(provider, providerScopePath).HostBaseUrl : null;
    }

    // The coordinates under which the stores of the client can hold data of the pull request: those of the index source
    // or of the newest job, and those of every review job of the pull request in the client.
    private async Task<IReadOnlyList<PrCoordinates>> StoredCoordinatesAsync(ClientLocation location, PullRequestIdentity identity, CancellationToken ct)
    {
        var jobCoordinates = await reviewReader.ReadJobCoordinatesAsync(location.ClientId, identity, ct).ConfigureAwait(false);
        return jobCoordinates
            .Prepend(new PrCoordinates(location.ProviderScopePath, location.ProviderProjectKey, location.RepositoryId))
            .Distinct()
            .ToList();
    }

    // The coordinate sets under which the pull request is blocked. The block store compares coordinates exactly, so the
    // view lifts a block with the coordinates returned here.
    private async Task<IReadOnlyList<PrCoordinates>> BlockedCoordinatesAsync(
        Guid clientId,
        IReadOnlyList<PrCoordinates> coordinates,
        int number,
        CancellationToken ct)
    {
        if (blockedStore is null)
        {
            return [];
        }

        var blocked = new List<PrCoordinates>();
        foreach (var coordinate in coordinates)
        {
            if (await blockedStore.IsBlockedAsync(clientId, coordinate.ProviderScopePath, coordinate.ProviderProjectKey, coordinate.RepositoryId, number, ct)
                    .ConfigureAwait(false))
            {
                blocked.Add(coordinate);
            }
        }

        return blocked;
    }

    private static string RepositoryPathOf(ClientLocation location) =>
        new[] { location.Source?.DisplayPath, location.LatestJob?.RepositoryName, location.RepositoryId }
            .First(candidate => !string.IsNullOrWhiteSpace(candidate))!
            .Trim();

    private sealed record ClientLocation(
        Guid ClientId,
        string ClientName,
        string ProviderScopePath,
        string ProviderProjectKey,
        string RepositoryId,
        PullRequestIndexSource? Source,
        PullRequestIndexEntry? Entry,
        PullRequestViewJobReference? LatestJob);
}
