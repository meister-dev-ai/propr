// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     Lists the pull requests of the clients a user can access from the index, merged across clients, and queues the
///     refreshes that are due. The list answers from what the index holds at once; a refresh that it queued shows in
///     a later list.
/// </summary>
public sealed class PullRequestHubService(
    IPullRequestIndexStore store,
    IPullRequestReviewLookup reviewLookup,
    IClientAdminService clientAdminService,
    PullRequestIndexRefreshQueue queue,
    IOptions<PullRequestIndexOptions> options,
    TimeProvider clock,
    IPullRequestListRepositoryStore selectionStore,
    IPullRequestReviewSuppressionStore? suppressionStore = null)
{
    private const int MaxFailuresPerClient = 5;

    private readonly PullRequestIndexOptions _options = options.Value;

    /// <summary>Lists the pull requests that match the filter.</summary>
    /// <param name="caller">The clients the caller reaches.</param>
    /// <param name="query">The filter.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestHubList> ListAsync(PullRequestHubCaller caller, PullRequestHubQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(query);
        var accessible = await this.ResolveClientsAsync(caller, ct).ConfigureAwait(false);
        List<Guid> clientIds = query.ClientId is { } requested
            ? accessible.ContainsKey(requested) ? [requested] : []
            : [.. accessible.Keys];
        if (clientIds.Count == 0)
        {
            return new PullRequestHubList([], 0, [], new PullRequestHubFacets([], [], []));
        }

        var now = clock.GetUtcNow();
        var states = (await store.GetClientStatesAsync(clientIds, ct).ConfigureAwait(false)).ToDictionary(state => state.ClientId);
        var sources = await store.ListSourcesAsync(clientIds, ct).ConfigureAwait(false);
        this.QueueDue(clientIds, states, sources, now);

        var page = await store.QueryAsync(
                new PullRequestIndexFilter(
                    clientIds,
                    query.States,
                    query.Providers,
                    Blank(query.Owner),
                    PullRequestFilterSets.Values(query.Repositories),
                    PullRequestFilterSets.Values(query.Authors),
                    query.Votes,
                    Blank(query.Search),
                    Math.Clamp(query.Limit, 1, 1000),
                    Blank(query.AreaPath),
                    Blank(query.Team),
                    query.SourceIds,
                    Math.Max(query.Offset, 0)),
                ct)
            .ConfigureAwait(false);
        var facets = await store.GetFacetsAsync(clientIds, query.States, query.Providers, ct).ConfigureAwait(false);
        var repositoryIds = page.PullRequests.SelectMany(copies => copies).Select(row => row.Source.RepositoryId).Distinct().ToList();
        var reviews = ReviewIndex.From(
            await reviewLookup.GetLatestAsync(clientIds, repositoryIds, ct).ConfigureAwait(false),
            await reviewLookup.GetActiveAsync(clientIds, repositoryIds, ct).ConfigureAwait(false));
        var suppressions = suppressionStore is null
            ? new Dictionary<PullRequestReviewSuppressionKey, PullRequestReviewSuppression>()
            : (await suppressionStore.ListAsync(clientIds, ct).ConfigureAwait(false))
            .GroupBy(suppression => suppression.Key.Normalize())
            .ToDictionary(group => group.Key, group => group.First());

        var items = page.PullRequests
            .Where(copies => copies.Count > 0)
            .Select(copies => Merge(copies, accessible, caller.Roles, reviews, suppressions))
            .ToList();
        var selected = await selectionStore.CountAsync(clientIds, ct).ConfigureAwait(false);
        var statuses = clientIds
            .Select(clientId => this.Status(clientId, accessible[clientId], states.GetValueOrDefault(clientId), sources, now) with
            {
                SelectedRepositories = selected.GetValueOrDefault(clientId),
            })
            .OrderBy(status => status.ClientName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PullRequestHubList(items, page.Total, statuses, facets);
    }

    /// <summary>
    ///     Makes the repositories and pull requests of the clients due now and queues their refresh, unless a refresh of
    ///     the same client was forced within the configured interval.
    /// </summary>
    /// <param name="caller">The clients the caller reaches.</param>
    /// <param name="clientId">The client to refresh, or null for every client the caller reaches.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<PullRequestHubForceResult>> ForceRefreshAsync(
        PullRequestHubCaller caller,
        Guid? clientId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var accessible = await this.ResolveClientsAsync(caller, ct).ConfigureAwait(false);
        List<Guid> clientIds = clientId is { } requested
            ? accessible.ContainsKey(requested) ? [requested] : []
            : [.. accessible.Keys];

        var results = new List<PullRequestHubForceResult>();
        foreach (var id in clientIds)
        {
            var now = clock.GetUtcNow();
            if (await store.TryForceAsync(id, now, this._options.ForcedRefreshInterval, ct).ConfigureAwait(false))
            {
                queue.Enqueue(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, id));
                results.Add(new PullRequestHubForceResult(id, true, null));
                continue;
            }

            var state = (await store.GetClientStatesAsync([id], ct).ConfigureAwait(false)).SingleOrDefault();
            results.Add(new PullRequestHubForceResult(id, false, state?.ForcedAt + this._options.ForcedRefreshInterval));
        }

        return results;
    }

    /// <summary>Builds the identity of a pull request: provider, host, repository and number.</summary>
    public static string IdentityKey(ScmProvider provider, string hostBaseUrl, string repositoryId, int number) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{provider.ToString().ToLowerInvariant()}|{hostBaseUrl.TrimEnd('/').ToLowerInvariant()}|{repositoryId}|{number}");

    /// <summary>Returns the active clients that the caller reaches, whose pull requests the list can show.</summary>
    public async Task<IReadOnlySet<Guid>> GetListedClientIdsAsync(PullRequestHubCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return (await this.ResolveClientsAsync(caller, ct).ConfigureAwait(false)).Keys.ToHashSet();
    }

    private async Task<Dictionary<Guid, string>> ResolveClientsAsync(PullRequestHubCaller caller, CancellationToken ct)
    {
        var clients = await clientAdminService.GetAllAsync(ct).ConfigureAwait(false);
        return clients
            .Where(client => client.IsActive && caller.Reaches(client.Id))
            .ToDictionary(client => client.Id, client => client.DisplayName);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void QueueDue(
        IReadOnlyList<Guid> clientIds,
        Dictionary<Guid, PullRequestIndexClientState> states,
        IReadOnlyList<PullRequestIndexSource> sources,
        DateTimeOffset now)
    {
        foreach (var clientId in clientIds)
        {
            if (!states.TryGetValue(clientId, out var state) || state.NextSourcesRefreshAt <= now)
            {
                // The enumeration of the client queues the refresh of its due sources when it completes.
                queue.Enqueue(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, clientId));
                continue;
            }

            foreach (var source in sources.Where(source => source.ClientId == clientId && source.NextRefreshAt <= now))
            {
                queue.Enqueue(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Source, source.Id));
            }
        }
    }

    // A refresh counts while this instance has it queued or running, and while any instance holds an unexpired lease
    // of the client or of one of its sources, because another instance can run the refresh that this one queued.
    private PullRequestHubClientStatus Status(
        Guid clientId,
        string clientName,
        PullRequestIndexClientState? state,
        IReadOnlyList<PullRequestIndexSource> sources,
        DateTimeOffset now)
    {
        var own = sources.Where(source => source.ClientId == clientId).ToList();
        var refreshing = queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Client, clientId)) ||
                         own.Any(source => queue.IsPending(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Source, source.Id))) ||
                         state?.LeaseUntil > now ||
                         own.Any(source => source.LeaseUntil > now);
        // The time of the oldest refresh counts the repositories that were read at least once. A repository whose
        // reads keep failing appears among the failures and does not hold the client at "not read".
        var read = own.Where(source => source.RefreshedAt is not null).ToList();
        DateTimeOffset? refreshedAt = state?.SourcesRefreshedAt is null
            ? null
            : own.Count == 0
                ? state.SourcesRefreshedAt
                : read.Count == 0
                    ? null
                    : read.Min(source => source.RefreshedAt);
        var failures = new[] { state?.LastFailure }
            .Concat(
                own.SelectMany(source => new[] { source.LastFailure, source.DetailsFailure }
                    .Select(failure => failure is null ? null : $"{source.DisplayPath}: {failure}")))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new PullRequestHubClientStatus(
            clientId, clientName, own.Count, refreshedAt, refreshing, failures.Take(MaxFailuresPerClient).ToList(), failures.Count);
    }

    // Several clients can reach the same pull request. The store returns the copy whose entry the provider changed
    // last, and among those the one with the newest details, first; it stands for the pull request, and every client
    // that reaches it is listed. The first copy of a client also gives the coordinates and the head commit that the
    // pause of its automatic reviews is compared with.
    private static PullRequestHubItem Merge(
        IReadOnlyList<PullRequestIndexRow> rows,
        Dictionary<Guid, string> clientNames,
        IReadOnlyDictionary<Guid, ClientRole>? roles,
        ReviewIndex reviews,
        Dictionary<PullRequestReviewSuppressionKey, PullRequestReviewSuppression> suppressions)
    {
        var primary = rows[0];
        var clients = rows
            .GroupBy(row => row.Source.ClientId)
            .Select(group => new PullRequestHubClient(
                group.Key,
                clientNames[group.Key],
                roles?.GetValueOrDefault(group.Key),
                group.First().Source.ProviderScopePath,
                group.First().Source.ProviderProjectKey,
                group.First().Source.RepositoryId,
                ToReview(Latest(group, reviews)),
                IsSuppressed(group.First(), suppressions),
                Activity(group, reviews)))
            .OrderBy(client => client.ClientName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var latest = Latest(rows, reviews);

        var source = primary.Source;
        var entry = primary.Entry;
        return new PullRequestHubItem(
            IdentityKey(source.Provider, source.HostBaseUrl, source.RepositoryId, entry.Item.Number),
            source.Provider,
            source.HostBaseUrl,
            source.OwnerDisplayName,
            source.DisplayPath,
            source.RepositoryName,
            entry.Item,
            entry.BuildStatus,
            entry.Reviewers,
            Summarize(entry.Reviewers),
            clients,
            ToReview(latest),
            rows.SelectMany(row => row.Entry.Classification?.AreaPaths ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            rows.SelectMany(row => row.Entry.Classification?.Teams ?? [])
                .DistinctBy(team => team.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(team => team.Name, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    private static PullRequestLatestReview? Latest(IEnumerable<PullRequestIndexRow> rows, ReviewIndex reviews) =>
        rows.Select(row => reviews.Find(row.Source, row.Entry.Item.Number))
            .OfType<PullRequestLatestReview>()
            .MaxBy(review => review.SubmittedAt);

    // The unfinished review jobs of the client in every copy of the pull request. Several copies of one client can lead to
    // the same job, so each job counts once.
    private static PullRequestReviewActivity Activity(IEnumerable<PullRequestIndexRow> rows, ReviewIndex reviews) =>
        PullRequestReviewActivity.From(
            rows.SelectMany(row => reviews.FindActive(row.Source, row.Entry.Item.Number))
                .DistinctBy(review => review.JobId)
                .Select(review => review.Status));

    private static PullRequestHubReview? ToReview(PullRequestLatestReview? review) =>
        review is null ? null : new PullRequestHubReview(review.JobId, review.ClientId, review.Status, review.SubmittedAt, review.HeadSha);

    // A suppression lasts while the head commit stays the one recorded at the stop. The index is refreshed on its own
    // schedule and can be older than the stop: a stop records the head of the newest job, which can be newer than the
    // head the index last listed. A head in the index that differs from the head of the stop therefore ends the
    // suppression only when the index first saw it after the stop; then the next automatic pass ends the suppression,
    // and the list no longer reports it.
    private static bool IsSuppressed(
        PullRequestIndexRow row,
        Dictionary<PullRequestReviewSuppressionKey, PullRequestReviewSuppression> suppressions)
    {
        var key = new PullRequestReviewSuppressionKey(
            row.Source.ClientId, row.Source.ProviderScopePath, row.Source.ProviderProjectKey, row.Source.RepositoryId, row.Entry.Item.Number).Normalize();
        return suppressions.TryGetValue(key, out var suppression) && SuppressionHolds(suppression, row.Entry);
    }

    /// <summary>
    ///     Returns whether a suppression still holds for the pull request as the index stores it: the index has seen no
    ///     head commit other than the one of the stop since the stop.
    /// </summary>
    internal static bool SuppressionHolds(PullRequestReviewSuppression suppression, PullRequestIndexEntry entry)
    {
        var head = entry.Item.HeadSha;
        return suppression.HeadSha is null ||
               head is null ||
               string.Equals(head, suppression.HeadSha, StringComparison.OrdinalIgnoreCase) ||
               entry.HeadSeenAt is not { } seenAt ||
               seenAt <= suppression.SuppressedAt;
    }

    /// <summary>Combines the votes of the reviewers: a change request outweighs waiting, waiting outweighs an approval.</summary>
    public static PullRequestVoteSummary Summarize(IReadOnlyList<PullRequestIndexReviewer> reviewers)
    {
        if (reviewers.Any(reviewer => reviewer.Vote == PullRequestVote.ChangesRequested))
        {
            return PullRequestVoteSummary.ChangesRequested;
        }

        if (reviewers.Any(reviewer => reviewer.Vote == PullRequestVote.WaitingForAuthor))
        {
            return PullRequestVoteSummary.WaitingForAuthor;
        }

        return reviewers.Any(reviewer => reviewer.Vote is PullRequestVote.Approved or PullRequestVote.ApprovedWithSuggestions)
            ? PullRequestVoteSummary.Approved
            : PullRequestVoteSummary.None;
    }

    // The latest review job and the unfinished review jobs per client and pull request. A review job records the provider
    // and the host of its pull request; a job that recorded no host matches on the provider, the repository and the
    // number.
    private sealed class ReviewIndex
    {
        private readonly Dictionary<(Guid, ScmProvider, string, string, int), PullRequestLatestReview> _byHost = [];

        private readonly Dictionary<(Guid, ScmProvider, string, int), PullRequestLatestReview> _withoutHost = [];

        // The unfinished jobs by client, provider, repository and number. PullRequestReviewMatch decides which of them
        // belong to a pull request, the same way the stop of its reviews selects them.
        private readonly ILookup<(Guid, ScmProvider, string, int), PullRequestLatestReview> _active;

        private ReviewIndex(IReadOnlyList<PullRequestLatestReview> active)
        {
            this._active = active.ToLookup(review =>
                (review.ClientId, review.Provider, PullRequestReviewMatch.RepositoryKey(review.RepositoryId), review.PullRequestNumber));
        }

        public static ReviewIndex From(IReadOnlyList<PullRequestLatestReview> latest, IReadOnlyList<PullRequestLatestReview> active)
        {
            var index = new ReviewIndex(active);
            foreach (var review in latest)
            {
                if (review.HostBaseUrl is null)
                {
                    Keep(index._withoutHost, (review.ClientId, review.Provider, review.RepositoryId, review.PullRequestNumber), review);
                }
                else
                {
                    Keep(
                        index._byHost,
                        (review.ClientId, review.Provider, HostKey(review.HostBaseUrl), review.RepositoryId, review.PullRequestNumber),
                        review);
                }
            }

            return index;
        }

        public IEnumerable<PullRequestLatestReview> FindActive(PullRequestIndexSource source, int number) =>
            this._active[(source.ClientId, source.Provider, PullRequestReviewMatch.RepositoryKey(source.RepositoryId), number)]
                .Where(review => PullRequestReviewMatch.IsJobOf(review, source.ClientId, source.Provider, source.HostBaseUrl, source.RepositoryId, number));

        public PullRequestLatestReview? Find(PullRequestIndexSource source, int number)
        {
            var withHost = this._byHost.GetValueOrDefault((source.ClientId, source.Provider, HostKey(source.HostBaseUrl), source.RepositoryId, number));
            var withoutHost = this._withoutHost.GetValueOrDefault((source.ClientId, source.Provider, source.RepositoryId, number));
            return withHost is null ? withoutHost
                : withoutHost is null || withHost.SubmittedAt >= withoutHost.SubmittedAt ? withHost
                : withoutHost;
        }

        private static void Keep<TKey>(Dictionary<TKey, PullRequestLatestReview> reviews, TKey key, PullRequestLatestReview review)
            where TKey : notnull
        {
            if (!reviews.TryGetValue(key, out var kept) || review.SubmittedAt > kept.SubmittedAt)
            {
                reviews[key] = review;
            }
        }

        private static string HostKey(string hostBaseUrl) => hostBaseUrl.TrimEnd('/').ToLowerInvariant();
    }
}
