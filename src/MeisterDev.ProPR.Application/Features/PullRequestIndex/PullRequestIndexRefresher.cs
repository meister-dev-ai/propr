// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     Runs one refresh of the pull request index: the enumeration of a client's repositories, or the incremental read
///     of the pull requests of one repository.
/// </summary>
public sealed partial class PullRequestIndexRefresher(
    IPullRequestIndexStore store,
    IPullRequestIndexRepositoryEnumerator enumerator,
    IEnumerable<IPullRequestIndexProvider> providers,
    PullRequestIndexRefreshQueue queue,
    IOptions<PullRequestIndexOptions> options,
    TimeProvider clock,
    ILogger<PullRequestIndexRefresher> logger,
    IEnumerable<IPullRequestClassificationProvider>? classifiers = null,
    PullRequestTeamAreaCache? teamAreas = null)
{
    // A detail read that fails this many times in a row ends the detail reads of the refresh, because the
    // remaining reads of the same repository would most likely fail for the same reason. The reads of linked work
    // items follow the same rule.
    private const int MaxConsecutiveDetailFailures = 3;

    private readonly PullRequestTeamAreaCache _teamAreas = teamAreas ?? new PullRequestTeamAreaCache(clock);

    private readonly PullRequestIndexOptions _options = options.Value;

    /// <summary>Runs a queued refresh.</summary>
    /// <returns>True when a user forced a refresh while this one ran, so the same refresh has to run again.</returns>
    public Task<bool> RunAsync(PullRequestIndexRefresh refresh, CancellationToken ct) =>
        refresh.Kind == PullRequestIndexRefreshKind.Client
            ? this.RefreshClientAsync(refresh.Id, ct)
            : this.RefreshSourceAsync(refresh.Id, ct);

    /// <summary>
    ///     Enumerates the repositories of a client when the enumeration is due, stores them as sources, and queues the
    ///     refresh of every source that is due.
    /// </summary>
    /// <returns>True when a user forced a refresh while this one ran, so the enumeration has to run again.</returns>
    public async Task<bool> RefreshClientAsync(Guid clientId, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        var leasedAt = clock.GetUtcNow();
        if (!await store.TryLeaseClientAsync(clientId, owner, leasedAt, leasedAt + this._options.LeaseDuration, ct).ConfigureAwait(false))
        {
            return false;
        }

        PullRequestIndexEnumeration enumeration;
        try
        {
            enumeration = await enumerator.ListAsync(clientId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            LogClientFailed(logger, clientId, ex);
            enumeration = new PullRequestIndexEnumeration([], $"The repositories could not be listed: {Describe(ex)}");
        }

        var completedAt = clock.GetUtcNow();
        var completion = await store.CompleteClientAsync(
                clientId, owner, enumeration, leasedAt, completedAt, completedAt + this._options.RepositoryRefreshInterval, ct)
            .ConfigureAwait(false);

        foreach (var source in await store.ListSourcesAsync([clientId], ct).ConfigureAwait(false))
        {
            if (source.NextRefreshAt <= completedAt)
            {
                queue.Enqueue(new PullRequestIndexRefresh(PullRequestIndexRefreshKind.Source, source.Id));
            }
        }

        return completion == PullRequestIndexCompletion.StoredAndForced;
    }

    /// <summary>
    ///     Reads the pull requests of a repository that changed since the last refresh, reads the build status and the
    ///     votes of the open pull requests that need them, and stores the result.
    /// </summary>
    /// <returns>True when a user forced a refresh while this one ran, so the source has to be refreshed again.</returns>
    public async Task<bool> RefreshSourceAsync(Guid sourceId, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        var leasedAt = clock.GetUtcNow();
        var source = await store.TryLeaseSourceAsync(sourceId, owner, leasedAt, leasedAt + this._options.LeaseDuration, ct).ConfigureAwait(false);
        if (source is null)
        {
            return false;
        }

        var provider = providers.FirstOrDefault(candidate => candidate.Provider == source.Provider);
        var history = leasedAt - this._options.History;
        if (provider is null)
        {
            var refused = await store.CompleteSourceAsync(
                sourceId, owner, [], source.Watermark, $"{source.Provider} pull requests cannot be listed.", null, leasedAt, leasedAt,
                leasedAt + this._options.RefreshInterval, history, ct).ConfigureAwait(false);
            return refused == PullRequestIndexCompletion.StoredAndForced;
        }

        var repository = new RepositoryRef(
            new ProviderHostRef(source.Provider, source.HostBaseUrl), source.RepositoryId, source.RepositoryOwner, source.RepositoryPath,
            source.RepositoryName,
            string.Equals(source.OwnerDisplayName, source.RepositoryOwner, StringComparison.Ordinal) ? null : source.OwnerDisplayName);
        var context = new ReviewDiscoveryContext(source.ConnectionId, source.ProviderScopePath);

        var read = new Dictionary<int, PullRequestIndexItem>();
        var throttle = new RefreshThrottle();
        string? failure = null;
        try
        {
            if (source.Watermark is null)
            {
                await this.ReadAsync(provider, source, repository, context, new PullRequestIndexQuery(history, null, OpenOnly: true), history, read, ct)
                    .ConfigureAwait(false);
            }

            var since = source.Watermark ?? history;
            await this.ReadAsync(provider, source, repository, context, new PullRequestIndexQuery(since, null), history, read, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            LogSourceFailed(logger, source.ClientId, source.RepositoryPath, ex);
            failure = Describe(ex);
            this.NoteThrottle(ex, throttle);
        }

        var (merged, written, detailsFailure) = await this.MergeAsync(provider, source, repository, context, read, history, throttle, ct)
            .ConfigureAwait(false);

        // After the provider limited the rate of requests, the refresh makes no further request; the pull requests that
        // still need a read stay due for the next refresh.
        if (throttle.Until is null && classifiers?.FirstOrDefault(candidate => candidate.Provider == source.Provider) is { } classifier)
        {
            // After a failed read, a stored merged or closed pull request may have been reopened without the refresh
            // seeing it, so only a complete read adds the stored merged and closed pull requests that were never
            // classified.
            var classificationFailure = await this.ClassifyAsync(classifier, source, repository, context, merged, written, failure is null, throttle, ct)
                .ConfigureAwait(false);
            string?[] notes = [detailsFailure, classificationFailure];
            detailsFailure = notes.Any(note => note is not null) ? string.Join(' ', notes.OfType<string>()) : null;
        }

        // Stored open pull requests that the refresh neither read nor requested details or work items for are written
        // back unchanged, so only what changed is passed on.
        var entries = merged.Values.Where(entry => written.Contains(entry.Item.Number)).ToList();

        // A refresh that failed part way has not read every change since the watermark, so the watermark stays
        // and the next refresh reads the same range again. A failed read of build status and votes does not hold the
        // watermark back, because the entry stays due for that read on its own.
        var watermark = failure is null && read.Count > 0
            ? Max(source.Watermark, read.Values.Max(item => item.UpdatedAt))
            : source.Watermark;
        if (failure is null && watermark is null)
        {
            // A repository without pull requests in the history window still counts as read, so the next refresh
            // does not repeat the first fill.
            watermark = history;
        }

        // A provider can report an update time after the start of the refresh, for example the committer date of an
        // Azure DevOps commit made on a clock that runs ahead. The watermark stops at the start of the refresh, so the
        // next refresh still reads the pull requests that change or close before that update time.
        if (watermark > leasedAt)
        {
            watermark = leasedAt;
        }

        var completedAt = clock.GetUtcNow();
        var nextRefreshAt = completedAt + this._options.RefreshInterval;
        if (throttle.Until is { } until)
        {
            // Every repository of the connection waits, because the provider counts the requests of the account of the
            // connection and not of one repository.
            var note = string.Create(
                CultureInfo.InvariantCulture,
                $"The provider limited the rate of requests. ProPR reads the repositories of this connection again after {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
            if (failure is not null)
            {
                failure = note;
            }
            else
            {
                detailsFailure = detailsFailure is null ? note : $"{detailsFailure} {note}";
            }

            nextRefreshAt = until > nextRefreshAt ? until : nextRefreshAt;
            LogThrottled(logger, source.ClientId, source.ConnectionId, until);
        }

        var completion = await store.CompleteSourceAsync(
            sourceId, owner, entries, watermark, failure, detailsFailure, leasedAt, completedAt,
            nextRefreshAt, completedAt - this._options.History, ct).ConfigureAwait(false);
        if (throttle.Until is { } throttledUntil)
        {
            await store.ThrottleConnectionAsync(source.ConnectionId, throttledUntil, ct).ConfigureAwait(false);
        }

        return completion == PullRequestIndexCompletion.StoredAndForced;
    }

    private async Task ReadAsync(
        IPullRequestIndexProvider provider,
        PullRequestIndexSource source,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexQuery query,
        DateTimeOffset history,
        Dictionary<int, PullRequestIndexItem> read,
        CancellationToken ct)
    {
        var continuation = query.Continuation;
        do
        {
            var pageQuery = query with { Continuation = continuation };
            var page = await this.CallAsync(callCt => provider.ListPullRequestsAsync(source.ClientId, repository, context, pageQuery, callCt), ct)
                .ConfigureAwait(false);
            // A pull request that last changed before the history window is not kept in any state. Azure DevOps lists
            // every active pull request regardless of its age, so this also filters its active list. An open pull request
            // within the window is kept even when it is older than the watermark, because it carries the current head and
            // votes, and Azure DevOps lists every active pull request without an update time. A merged or closed pull
            // request older than the watermark has not changed since the last refresh.
            foreach (var item in page.Items)
            {
                if (item.UpdatedAt >= history &&
                    (query.OpenOnly || item.State is CodeReviewState.Open or CodeReviewState.Draft || item.UpdatedAt >= query.UpdatedSince))
                {
                    read[item.Number] = item;
                }
            }

            continuation = page.Continuation;
        } while (continuation is not null && read.Count < this._options.MaxPullRequestsPerRefresh);
    }

    // Combines what the refresh read with what the index stored, and reads the details of the open pull requests that
    // the detail schedule selects. An entry keeps the time of its last successful read and the head and update time that
    // read was for, so a pull request whose read failed or did not fit into this refresh stays due. Returns the combined
    // entries, the numbers of the entries to store and a note on the reads that failed, or null when none failed.
    private async Task<(Dictionary<int, PullRequestIndexEntry> Merged, HashSet<int> Written, string? DetailsFailure)> MergeAsync(
        IPullRequestIndexProvider provider,
        PullRequestIndexSource source,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        Dictionary<int, PullRequestIndexItem> read,
        DateTimeOffset history,
        RefreshThrottle throttle,
        CancellationToken ct)
    {
        var stored = await store.GetEntriesAsync(source.Id, read.Keys.ToList(), ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var merged = new Dictionary<int, PullRequestIndexEntry>();
        foreach (var item in read.Values)
        {
            stored.TryGetValue(item.Number, out var previous);

            // A build status belongs to the head that its read was for. When the head moved, the entry shows no build
            // until a read for the new head succeeds.
            var buildStatus = previous is not null && string.Equals(previous.DetailsHeadSha, item.HeadSha, StringComparison.Ordinal)
                ? previous.BuildStatus
                : PullRequestBuildStatus.None;
            merged[item.Number] = new PullRequestIndexEntry(
                source.Id,
                item,
                buildStatus,
                item.Reviewers ?? previous?.Reviewers ?? [],
                previous?.DetailsAt,
                previous?.DetailsHeadSha,
                previous?.DetailsUpdatedAt,
                previous?.DetailsAttemptedAt,
                PullRequestIndexDetailSchedule.HeadSeenAt(previous, item, now),
                previous?.Classification,
                previous?.ClassificationAttemptedAt);
        }

        // A stored open pull request that last changed before the history window gets no detail or work item read; the
        // completion of the refresh and the prune remove it.
        foreach (var open in await store.GetOpenEntriesAsync(source.Id, history, ct).ConfigureAwait(false))
        {
            merged.TryAdd(open.Item.Number, open);
        }

        var due = PullRequestIndexDetailSchedule.SelectDue(merged.Values, now, this._options);
        var attempted = new HashSet<int>();
        var failures = 0;
        var failed = 0;
        string? firstFailure = null;
        foreach (var entry in due.TakeWhile(_ => throttle.Until is null))
        {
            attempted.Add(entry.Item.Number);
            try
            {
                var details = await this.CallAsync(callCt => provider.GetDetailsAsync(source.ClientId, repository, context, entry.Item, callCt), ct)
                    .ConfigureAwait(false);
                var readAt = clock.GetUtcNow();
                merged[entry.Item.Number] = entry with
                {
                    BuildStatus = details.BuildStatus,
                    Reviewers = entry.Item.Reviewers ?? details.Reviewers,
                    DetailsAt = readAt,
                    DetailsHeadSha = entry.Item.HeadSha,
                    DetailsUpdatedAt = entry.Item.UpdatedAt,
                    DetailsAttemptedAt = readAt,
                };
                failures = 0;
            }
            catch (Exception ex) when (IsFailure(ex, ct))
            {
                LogDetailsFailed(logger, source.ClientId, source.RepositoryPath, entry.Item.Number, ex);
                merged[entry.Item.Number] = entry with { DetailsAttemptedAt = clock.GetUtcNow() };
                failed++;
                firstFailure ??= Describe(ex);
                if (this.NoteThrottle(ex, throttle) || ++failures >= MaxConsecutiveDetailFailures)
                {
                    break;
                }
            }
        }

        attempted.UnionWith(read.Keys);
        var detailsFailure = failed == 0
            ? null
            : $"Build status and votes of {PullRequests(failed)} could not be read: {firstFailure}";
        return (merged, attempted, detailsFailure);
    }

    // Reads the area paths and teams of the pull requests that the classification schedule selects: the linked work
    // items of each pull request, the area paths of these work items in batches, and the team field values of each
    // project, which the cache keeps. A pull request whose read failed keeps its stored area paths and teams and waits for
    // the interval. Returns a note on the pull requests whose read failed, or null when none failed.
    private async Task<string?> ClassifyAsync(
        IPullRequestClassificationProvider classifier,
        PullRequestIndexSource source,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        Dictionary<int, PullRequestIndexEntry> merged,
        HashSet<int> written,
        bool includeStoredClosed,
        RefreshThrottle throttle,
        CancellationToken ct)
    {
        if (includeStoredClosed)
        {
            foreach (var closed in await store.GetUnclassifiedClosedEntriesAsync(source.Id, this._options.MaxClassificationsPerRefresh, ct)
                         .ConfigureAwait(false))
            {
                merged.TryAdd(closed.Item.Number, closed);
            }
        }

        var now = clock.GetUtcNow();
        var due = PullRequestIndexClassificationSchedule.SelectDue(merged.Values, now, this._options);
        var failedNumbers = new HashSet<int>();
        string? firstFailure = null;
        var links = new Dictionary<int, IReadOnlyList<int>>();
        var consecutive = 0;
        foreach (var entry in due)
        {
            var number = entry.Item.Number;
            written.Add(number);
            try
            {
                links[number] = await this.CallAsync(callCt => classifier.ReadLinkedWorkItemsAsync(source.ClientId, repository, context, number, callCt), ct)
                    .ConfigureAwait(false);
                consecutive = 0;
            }
            catch (Exception ex) when (IsFailure(ex, ct))
            {
                LogClassificationFailed(logger, source.ClientId, source.RepositoryPath, ex);
                failedNumbers.Add(number);
                firstFailure ??= Describe(ex);
                if (this.NoteThrottle(ex, throttle) || ++consecutive >= MaxConsecutiveDetailFailures)
                {
                    break;
                }
            }
        }

        var areas = new Dictionary<int, PullRequestWorkItemArea>();
        var unreadItems = new HashSet<int>();
        foreach (var batch in links.Values.SelectMany(ids => ids).Distinct().Chunk(PullRequestIndexAreaPaths.MaxWorkItemsPerRead))
        {
            if (throttle.Until is not null)
            {
                unreadItems.UnionWith(batch);
                continue;
            }

            try
            {
                var read = await this.CallAsync(callCt => classifier.ReadWorkItemAreasAsync(source.ClientId, repository, context, batch, callCt), ct)
                    .ConfigureAwait(false);
                foreach (var area in read)
                {
                    areas[area.Id] = area;
                }
            }
            catch (Exception ex) when (IsFailure(ex, ct))
            {
                LogClassificationFailed(logger, source.ClientId, source.RepositoryPath, ex);
                unreadItems.UnionWith(batch);
                firstFailure ??= Describe(ex);
                this.NoteThrottle(ex, throttle);
            }
        }

        var teamAreas = new Dictionary<string, IReadOnlyList<PullRequestTeamArea>>(StringComparer.OrdinalIgnoreCase);
        var unreadProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in areas.Values.Select(area => area.Project).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (throttle.Until is not null)
            {
                unreadProjects.Add(project);
                continue;
            }

            try
            {
                teamAreas[project] = await this._teamAreas.GetAsync(
                        source.ConnectionId,
                        source.ProviderScopePath,
                        project,
                        this._options.TeamAreaCacheDuration,
                        () => this.ReadTeamAreasAsync(classifier, source.ClientId, repository, context, project, ct))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFailure(ex, ct))
            {
                LogClassificationFailed(logger, source.ClientId, source.RepositoryPath, ex);
                unreadProjects.Add(project);
                firstFailure ??= Describe(ex);
                this.NoteThrottle(ex, throttle);
            }
        }

        foreach (var (number, ids) in links)
        {
            var entry = merged[number];
            var itemAreas = ids.Select(areas.GetValueOrDefault).OfType<PullRequestWorkItemArea>().ToList();
            if (ids.Any(unreadItems.Contains) || itemAreas.Any(area => unreadProjects.Contains(area.Project)))
            {
                failedNumbers.Add(number);
                continue;
            }

            merged[number] = entry with
            {
                Classification = PullRequestIndexAreaPaths.Classify(itemAreas, teamAreas, entry.Item, now),
                ClassificationAttemptedAt = now,
            };
        }

        foreach (var number in failedNumbers)
        {
            merged[number] = merged[number] with { ClassificationAttemptedAt = now };
        }

        return failedNumbers.Count == 0
            ? null
            : $"Area paths and teams of {PullRequests(failedNumbers.Count)} could not be read: {firstFailure}";
    }

    private static string PullRequests(int count) =>
        count == 1 ? "1 pull request" : $"{count.ToString(CultureInfo.InvariantCulture)} pull requests";

    // Bounds one call of a provider, including the read of the response body, which the timeout of an HTTP client does
    // not cover once the headers have arrived.
    // Each request gets its own provider timeout, so a project with many teams can be read in full. The team field is the
    // same for every team of a project, so the first team tells whether the project derives teams from area paths.
    private async Task<IReadOnlyList<PullRequestTeamArea>> ReadTeamAreasAsync(
        IPullRequestClassificationProvider classifier,
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        string project,
        CancellationToken ct)
    {
        var teams = await this.CallAsync(callCt => classifier.ReadTeamsAsync(clientId, repository, context, project, callCt), ct).ConfigureAwait(false);
        var areas = new List<PullRequestTeamArea>();
        foreach (var team in teams)
        {
            var values = await this.CallAsync(callCt => classifier.ReadTeamFieldValuesAsync(clientId, repository, context, team, callCt), ct)
                .ConfigureAwait(false);
            if (!values.IsAreaPathField)
            {
                return [];
            }

            areas.AddRange(values.Areas);
        }

        return areas;
    }

    private async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(this._options.ProviderCallTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        return await call(linked.Token).ConfigureAwait(false);
    }

    // A provider that does not answer in time cancels its request without the caller's token being cancelled. That is
    // a failure of the refresh, which records it and releases the lease; a cancellation of the caller ends the refresh.
    private static bool IsFailure(Exception exception, CancellationToken ct) =>
        exception is not OperationCanceledException || !ct.IsCancellationRequested;

    private static string Describe(Exception exception) =>
        exception is OperationCanceledException ? "The provider did not answer in time." : exception.Message;

    // A provider that limits the rate of requests answers HTTP 429, or a 403 or 503 with a Retry-After header; the
    // providers turn these answers into ScmRequestsThrottledException with the wait time of the header. The refresh then
    // makes no further request, and the connection waits for that time, for ThrottleDelay when the provider named none,
    // and at most for MaxThrottleDelay. Returns true when the failure is such a refusal.
    private bool NoteThrottle(Exception exception, RefreshThrottle throttle)
    {
        TimeSpan? wait = null;
        var throttled = false;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ScmRequestsThrottledException refusal)
            {
                throttled = true;
                wait = refusal.RetryAfter;
                break;
            }

            if (current is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
            {
                throttled = true;
                break;
            }
        }

        if (!throttled)
        {
            return false;
        }

        var delay = wait is { } named && named > TimeSpan.Zero ? named : this._options.ThrottleDelay;
        if (delay > this._options.MaxThrottleDelay)
        {
            delay = this._options.MaxThrottleDelay;
        }

        var until = clock.GetUtcNow() + delay;
        throttle.Until = throttle.Until is { } earlier && earlier > until ? earlier : until;
        return true;
    }

    private static DateTimeOffset Max(DateTimeOffset? left, DateTimeOffset right) => left is { } value && value > right ? value : right;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The provider limited the rate of requests of connection {ConnectionId} of client {ClientId}; the pull request index waits until {Until}.")]
    private static partial void LogThrottled(ILogger logger, Guid clientId, Guid connectionId, DateTimeOffset until);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pull request index could not list the repositories of client {ClientId}.")]
    private static partial void LogClientFailed(ILogger logger, Guid clientId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pull request index could not read the pull requests of {Repository} for client {ClientId}.")]
    private static partial void LogSourceFailed(ILogger logger, Guid clientId, string repository, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The pull request index could not read the build status and votes of pull request {Number} of {Repository} for client {ClientId}.")]
    private static partial void LogDetailsFailed(ILogger logger, Guid clientId, string repository, int number, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The pull request index could not read the linked work items, area paths or teams of {Repository} for client {ClientId}.")]
    private static partial void LogClassificationFailed(ILogger logger, Guid clientId, string repository, Exception ex);

    // The earliest time at which the refresh may address the provider of its connection again, or null while the provider
    // did not limit the rate of requests.
    private sealed class RefreshThrottle
    {
        public DateTimeOffset? Until { get; set; }
    }
}
