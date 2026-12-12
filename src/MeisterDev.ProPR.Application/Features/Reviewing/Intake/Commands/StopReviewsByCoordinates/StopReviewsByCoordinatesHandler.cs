// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Runtime.ExceptionServices;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewJob;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;

/// <summary>
///     Stops the running, queued and held review jobs of one pull request in one client and pauses the automatic
///     reviews of the pull request until its head commit changes or a user starts a review.
/// </summary>
/// <remarks>
///     <para>
///         Without the pause, the next crawl or webhook pass would queue the stopped revision again, because a stopped
///         job counts neither as a completed review nor as a failed one. The pause is recorded before the jobs are
///         stopped, so an automatic pass that runs between the two steps already sees it. A crawl or webhook pass checks
///         the pause under the coordinates of its own configuration, so the pause is recorded for the coordinates of the
///         request and for every other coordinate set that a found job recorded.
///     </para>
///     <para>
///         A job held for budget or admission counts as active. Without the stop it would run once the budget allows it
///         or the admission hold expires.
///     </para>
///     <para>
///         The jobs are found by the coordinates of the request, and by <see cref="PullRequestReviewMatch" /> for the
///         provider and the host of the pull request, the rule by which the pull request list and the PR view decide to
///         offer the stop. That rule also finds jobs whose scope, project or repository coordinate a crawl or webhook
///         configuration wrote in another spelling. The provider and the host come from each repository of the pull
///         request index that the coordinates name, and from the review jobs of the client that recorded the scope
///         coordinate of the request together with a host. The second source covers a pull request that the index does
///         not list, which the PR view describes by its newest review job. Its repository identifier can then be a bare
///         repository name, so a job found on such a host also has to share the scope and the project coordinate of the
///         request, unless the identifier is a GUID. A pull request whose jobs all predate the recording of the host and
///         that the index does not list is stopped by the coordinates of the request alone.
///     </para>
///     <para>
///         Every job that the reads found gets a stop, also when the stop of another job fails. The request then fails
///         with the first failure, or with all of them when several stops failed, so the user can repeat the stop.
///     </para>
///     <para>
///         The active jobs are read a second time after the pause is written, and the jobs of both reads are stopped.
///         An automatic pass that read no pause before it was written can queue a job between the first read and the
///         write; the second read finds that job. A pass that queues later reads the pause again right before it queues
///         and queues nothing. When the second read fails, the jobs of the first read are stopped and the failure then
///         reaches the caller, because a job that the second read would have found can still run.
///     </para>
///     <para>
///         The head commit of the pause is the newest head that ProPR knows from the first read. That is the head of the
///         newest active job, unless the pull request index recorded another head and first saw it after that job was
///         submitted: then the pull request moved on after the job started, and the index head is the newer one. Without
///         an active job, ProPR takes the head that the pull request index recorded.
///     </para>
/// </remarks>
public sealed partial class StopReviewsByCoordinatesHandler(
    IJobRepository jobs,
    StopReviewJobHandler stopReviewJobHandler,
    IPullRequestReviewSuppressionStore suppressionStore,
    ILogger<StopReviewsByCoordinatesHandler> logger,
    IPullRequestIndexStore? indexStore = null,
    IPullRequestReviewLookup? reviewLookup = null,
    TimeProvider? clock = null)
{
    // The pull request list and the PR view offer the stop while a job of the pull request has one of these statuses.
    private static readonly IReadOnlyList<JobStatus> ActiveStatuses = PullRequestReviewActivity.ActiveStatuses;

    /// <summary>Records the pause and stops the active review jobs of the pull request.</summary>
    /// <param name="command">The pull request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<StopReviewsByCoordinatesResult> HandleAsync(
        StopReviewsByCoordinatesCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var sources = await this.ReadIndexedSourcesAsync(command, cancellationToken).ConfigureAwait(false);
        var hosts = await this.ReadHostsAsync(command, sources, cancellationToken).ConfigureAwait(false);
        var active = await this.ReadActiveJobsAsync(command, hosts, cancellationToken).ConfigureAwait(false);
        var indexed = await this.ReadIndexedHeadAsync(command, sources, cancellationToken).ConfigureAwait(false);
        var head = ChooseHead(active, indexed);

        // The writes ignore the request's cancellation, the same way the stop of a single job does: once a user asked for
        // the stop, an aborted connection must not leave the pull request paused with its jobs still running.
        var pausedAt = (clock ?? TimeProvider.System).GetUtcNow();
        var paused = new HashSet<PullRequestReviewSuppressionKey>();
        var requestKey = new PullRequestReviewSuppressionKey(
            command.ClientId, command.ProviderScopePath, command.ProviderProjectKey, command.RepositoryId, command.PullRequestId);
        await this.PauseAsync(command, [requestKey, .. active.Select(job => job.Key)], head, pausedAt, paused).ConfigureAwait(false);

        var (admittedLater, secondReadFailure) = await this.ReadActiveJobsAgainAsync(command, hosts).ConfigureAwait(false);
        foreach (var admitted in admittedLater)
        {
            if (active.All(job => job.Id != admitted.Id))
            {
                active.Add(admitted);
            }
        }

        // A job of the second read can have recorded coordinates that no job of the first read had.
        await this.PauseAsync(command, active.Select(job => job.Key), head, pausedAt, paused).ConfigureAwait(false);

        var stopped = new List<Guid>();
        var failures = new List<ExceptionDispatchInfo>();
        if (secondReadFailure is not null)
        {
            failures.Add(secondReadFailure);
        }

        foreach (var job in active.OrderByDescending(job => job.SubmittedAt))
        {
            // The existing stop marks the job stopped for every instance and interrupts it on this one. A job that
            // finished in the meantime is left as it is. A failed stop does not keep the other jobs running.
            try
            {
                var result = await stopReviewJobHandler.HandleAsync(new StopReviewJobCommand(job.Id), CancellationToken.None).ConfigureAwait(false);
                if (result.Outcome == StopReviewJobOutcome.Stopped)
                {
                    stopped.Add(job.Id);
                }
            }
            catch (Exception ex)
            {
                LogJobStopFailed(logger, job.Id, command.PullRequestId, ex);
                failures.Add(ExceptionDispatchInfo.Capture(ex));
            }
        }

        // A job that an automatic pass queued between the first read and the pause can be missing when the second read
        // failed, and a job whose stop failed can still run, so the request ends with the failure after every job that
        // was found got its stop. The pause is stored, and the caller can repeat the stop without harm.
        switch (failures.Count)
        {
            case 1:
                failures[0].Throw();
                break;
            case > 1:
                throw new AggregateException(
                    $"The stop of pull request {command.PullRequestId} failed {failures.Count} times.",
                    failures.Select(failure => failure.SourceException));
        }

        LogStopped(logger, command.ClientId, command.PullRequestId, stopped.Count, head);
        return new StopReviewsByCoordinatesResult(stopped, head);
    }

    // Records the pause for each coordinate set that is not paused yet. The store compares the coordinates in their
    // normalized form, so spellings that differ only in case, surrounding spaces or a trailing slash share one pause.
    private async Task PauseAsync(
        StopReviewsByCoordinatesCommand command,
        IEnumerable<PullRequestReviewSuppressionKey> keys,
        string? head,
        DateTimeOffset pausedAt,
        HashSet<PullRequestReviewSuppressionKey> paused)
    {
        foreach (var key in keys)
        {
            if (paused.Add(key.Normalize()))
            {
                await suppressionStore.SuppressAsync(new PullRequestReviewSuppression(key, head, command.RequestedByUserId, pausedAt), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    // The head of the newest active job that names one, unless the index recorded another head that it first saw after
    // that job was submitted.
    private static string? ChooseHead(IReadOnlyList<ActiveJob> active, IndexedHead? indexed)
    {
        var newest = active.OrderByDescending(job => job.SubmittedAt).FirstOrDefault(job => !string.IsNullOrWhiteSpace(job.HeadSha));
        if (newest is null)
        {
            return indexed?.HeadSha;
        }

        return indexed is { HeadSeenAt: { } seenAt } &&
               !string.Equals(indexed.HeadSha, newest.HeadSha, StringComparison.OrdinalIgnoreCase) &&
               seenAt > newest.SubmittedAt
            ? indexed.HeadSha
            : newest.HeadSha;
    }

    // The second read runs after the pause is written and ignores the request's cancellation like the writes. When it
    // fails, the failure is kept so that the jobs of the first read are stopped before it reaches the caller.
    private async Task<(IReadOnlyList<ActiveJob> Jobs, ExceptionDispatchInfo? Failure)> ReadActiveJobsAgainAsync(
        StopReviewsByCoordinatesCommand command,
        IReadOnlyList<PullRequestHost> hosts)
    {
        try
        {
            return (await this.ReadActiveJobsAsync(command, hosts, CancellationToken.None).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSecondReadFailed(logger, command.ClientId, command.PullRequestId, ex);
            return ([], ExceptionDispatchInfo.Capture(ex));
        }
    }

    private async Task<List<ActiveJob>> ReadActiveJobsAsync(
        StopReviewsByCoordinatesCommand command,
        IReadOnlyList<PullRequestHost> hosts,
        CancellationToken cancellationToken)
    {
        var active = (await jobs.GetActiveJobsForConfigAsync(command.ClientId, command.ProviderScopePath, command.ProviderProjectKey, cancellationToken)
                .ConfigureAwait(false))
            .Where(job => job.ClientId == command.ClientId
                          && job.PullRequestId == command.PullRequestId
                          && string.Equals(job.RepositoryId, command.RepositoryId, StringComparison.OrdinalIgnoreCase))
            .Select(job => new ActiveJob(
                job.Id, job.SubmittedAt, job.RevisionHeadSha,
                new PullRequestReviewSuppressionKey(command.ClientId, job.OrganizationUrl, job.ProjectId, job.RepositoryId, command.PullRequestId)))
            .ToList();
        foreach (var job in await this.ReadActiveJobsOnHostsAsync(command, hosts, cancellationToken).ConfigureAwait(false))
        {
            if (active.All(candidate => candidate.Id != job.Id))
            {
                active.Add(job);
            }
        }

        return active;
    }

    // Every active job of the pull request on each of the hosts. On a host that the index lists the repository for, the
    // scope and project coordinates of the job are not compared; on a host taken from the jobs alone, they are, unless the
    // repository identifier is a GUID.
    private async Task<IReadOnlyList<ActiveJob>> ReadActiveJobsOnHostsAsync(
        StopReviewsByCoordinatesCommand command,
        IReadOnlyList<PullRequestHost> hosts,
        CancellationToken cancellationToken)
    {
        if (reviewLookup is null || hosts.Count == 0)
        {
            return [];
        }

        var found = await reviewLookup.GetJobsAsync(command.ClientId, command.RepositoryId, command.PullRequestId, ActiveStatuses, cancellationToken)
            .ConfigureAwait(false);
        return found
            .Where(job => ActiveStatuses.Contains(job.Status)
                          && hosts.Any(host => PullRequestReviewMatch.IsJobOf(
                              job, command.ClientId, host.Provider, host.HostBaseUrl, command.RepositoryId, command.PullRequestId, host.Scope)))
            .Select(job => new ActiveJob(
                job.JobId, job.SubmittedAt, job.HeadSha,
                new PullRequestReviewSuppressionKey(
                    command.ClientId, job.ProviderScopePath ?? command.ProviderScopePath, job.ProviderProjectKey ?? command.ProviderProjectKey,
                    job.RepositoryId, command.PullRequestId)))
            .ToList();
    }

    // The provider and the host of the pull request: those of each indexed repository that the coordinates name, and those
    // of the review jobs of the client that recorded the scope coordinate of the request and a host. A job of another
    // scope coordinate can belong to another host, so only the scope coordinate of the request names the host.
    private async Task<IReadOnlyList<PullRequestHost>> ReadHostsAsync(
        StopReviewsByCoordinatesCommand command,
        IReadOnlyList<PullRequestIndexSource> sources,
        CancellationToken cancellationToken)
    {
        // A host that the index lists comes first, so it keeps the comparison without the scope and project coordinates.
        var hosts = sources.Select(source => new PullRequestHost(source.Provider, source.HostBaseUrl, null)).ToList();
        if (reviewLookup is not null)
        {
            var scope = PullRequestReviewMatch.ScopeToCompare(false, command.ProviderScopePath, command.ProviderProjectKey, command.RepositoryId);
            var jobsOfPullRequest = await reviewLookup.GetJobsAsync(
                    command.ClientId, command.RepositoryId, command.PullRequestId, Enum.GetValues<JobStatus>(), cancellationToken)
                .ConfigureAwait(false);
            hosts.AddRange(
                jobsOfPullRequest
                    .Where(job => job.HostBaseUrl is not null && job.ProviderScopePath is not null &&
                                  PullRequestReviewMatch.SameScope(job.ProviderScopePath, command.ProviderScopePath))
                    .Select(job => new PullRequestHost(job.Provider, job.HostBaseUrl!, scope)));
        }

        return hosts.DistinctBy(host => (host.Provider, PullRequestReviewMatch.HostKey(host.HostBaseUrl))).ToList();
    }

    private async Task<IReadOnlyList<PullRequestIndexSource>> ReadIndexedSourcesAsync(
        StopReviewsByCoordinatesCommand command,
        CancellationToken cancellationToken)
    {
        if (indexStore is null)
        {
            return [];
        }

        try
        {
            var sources = await indexStore.FindSourcesAsync(command.ClientId, command.RepositoryId, cancellationToken).ConfigureAwait(false);
            return sources.Where(source => source.ClientId == command.ClientId && Matches(source, command)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the index the stop still reaches the jobs of the exact coordinates, and the next automatic pass
            // records the head that it reads when the pause has none.
            LogIndexReadFailed(logger, command.ClientId, command.PullRequestId, ex);
            return [];
        }
    }

    // The head that the index recorded for the pull request, with the time at which the index first saw it. With several
    // sources, the head that the index saw last wins.
    private async Task<IndexedHead?> ReadIndexedHeadAsync(
        StopReviewsByCoordinatesCommand command,
        IReadOnlyList<PullRequestIndexSource> sources,
        CancellationToken cancellationToken)
    {
        if (indexStore is null || sources.Count == 0)
        {
            return null;
        }

        IndexedHead? newest = null;
        try
        {
            foreach (var source in sources)
            {
                var entries = await indexStore.GetEntriesAsync(source.Id, [command.PullRequestId], cancellationToken).ConfigureAwait(false);
                if (entries.TryGetValue(command.PullRequestId, out var entry) && !string.IsNullOrWhiteSpace(entry.Item.HeadSha) &&
                    (newest is null || (entry.HeadSeenAt ?? DateTimeOffset.MinValue) > (newest.HeadSeenAt ?? DateTimeOffset.MinValue)))
                {
                    newest = new IndexedHead(entry.Item.HeadSha, entry.HeadSeenAt);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogIndexReadFailed(logger, command.ClientId, command.PullRequestId, ex);
        }

        return newest;
    }

    private static bool Matches(PullRequestIndexSource source, StopReviewsByCoordinatesCommand command) =>
        PullRequestReviewMatch.SameScope(source.ProviderScopePath, command.ProviderScopePath) &&
        PullRequestReviewMatch.SameProject(source.ProviderProjectKey, command.ProviderProjectKey);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Stopped {StoppedCount} review job(s) of PR #{PullRequestId} for client {ClientId} and paused its automatic reviews at head {HeadSha}.")]
    private static partial void LogStopped(ILogger logger, Guid clientId, int pullRequestId, int stoppedCount, string? headSha);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Could not read PR #{PullRequestId} of client {ClientId} from the pull request index; the stop uses the review jobs of the exact coordinates.")]
    private static partial void LogIndexReadFailed(ILogger logger, Guid clientId, int pullRequestId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Could not read the review jobs of PR #{PullRequestId} of client {ClientId} again after the pause was recorded; the jobs of the first read are stopped and the request fails, so the user can repeat the stop.")]
    private static partial void LogSecondReadFailed(ILogger logger, Guid clientId, int pullRequestId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not stop review job {JobId} of PR #{PullRequestId}; the other jobs of the pull request still get their stop, and the request fails.")]
    private static partial void LogJobStopFailed(ILogger logger, Guid jobId, int pullRequestId, Exception exception);

    // An active job with the coordinates under which a crawl or webhook pass would queue it again.
    private sealed record ActiveJob(Guid Id, DateTimeOffset SubmittedAt, string? HeadSha, PullRequestReviewSuppressionKey Key);

    // A host of the pull request, with the scope and project coordinates that a job on it has to share, or null.
    private sealed record PullRequestHost(ScmProvider Provider, string HostBaseUrl, PullRequestRepositoryScope? Scope);

    private sealed record IndexedHead(string HeadSha, DateTimeOffset? HeadSeenAt);
}
