// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Linq.Expressions;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>Implementation of <see cref="IJobRepository" /> using EF Core.</summary>
public sealed partial class JobRepository(
    MeisterProPRDbContext dbContext,
    IDbContextFactory<MeisterProPRDbContext> contextFactory,
    ILogger<JobRepository> logger,
    IAuthorActivityRecorder? authorActivityRecorder = null,
    IEnumerable<IReviewSourcePolicy>? sourcePolicies = null) : IJobRepository
{
    private readonly IReadOnlyDictionary<ScmProvider, IReviewSourcePolicy> _sourcePolicies =
        (sourcePolicies ?? ScmLocalPolicyFactory.CreateSourcePolicies()).ToDictionary(policy => policy.Provider);

    /// <summary>How much of a review summary the history list carries per row.</summary>
    private const int ResultSummaryExcerptLength = 200;

    /// <summary>
    ///     Projects a job onto the row the history surfaces render. Selects scalar columns only — the summary
    ///     as a bounded excerpt from <c>result_summary</c>, never <c>result_json</c> — and is untracked by
    ///     construction. Shared by the flat list and the pull-request-grouped page so both agree on how token
    ///     totals and the reviewed-file count fall back when their stored values are absent.
    /// </summary>
    private static readonly Expression<Func<ReviewJob, JobListPageItemDto>> ListItemProjection =
        j => new JobListPageItemDto(
            j.Id,
            j.ClientId,
            j.OrganizationUrl,
            j.ProjectId,
            j.RepositoryId,
            j.PullRequestId,
            j.IterationId,
            j.Status,
            j.SubmittedAt,
            j.ProcessingStartedAt,
            j.CompletedAt,
            // Bounded server-side. The list cell shows an opening excerpt; carrying the whole summary
            // made it the overwhelming majority of the response, and a reader who wants the rest opens
            // the row, which fetches it from the job detail endpoint.
            j.ResultSummary == null || j.ResultSummary.Length <= ResultSummaryExcerptLength
                ? j.ResultSummary
                : j.ResultSummary.Substring(0, ResultSummaryExcerptLength),
            j.ResultSummary != null && j.ResultSummary != "",
            j.ErrorMessage,
            j.TotalInputTokensAggregated ?? j.Protocols.Sum(p => p.TotalInputTokens) ?? 0L,
            j.TotalOutputTokensAggregated ?? j.Protocols.Sum(p => p.TotalOutputTokens) ?? 0L,
            j.PrTitle,
            j.PrSourceBranch,
            j.PrTargetBranch,
            j.PrRepositoryName,
            j.AiModel,
            // Live numerator: files whose review reached a terminal successful state. Read from the
            // stored count, which each file write keeps current. The correlated Count remains as the
            // fallback for jobs last written before the column existed, mirroring how the aggregated
            // token totals fall back to summing their protocols.
            j.ReviewedFileCount ??
            j.FileReviewResults.Count(r => r.IsComplete && !r.IsFailed && !r.IsExcluded && !r.IsCarriedForward),
            j.InScopeChangedFileCount,
            j.TotalEstimatedCostUsd,
            j.CostIsApproximate,
            // A completed job carries a budget block only when the per-increment soft cap stopped it early.
            j.Status == JobStatus.Completed && j.BudgetBlockCapKind == BudgetCapKind.Soft,
            j.Provider,
            j.HostBaseUrl,
            j.RepositoryProjectPath,
            // Whether the job recorded protocol rows of its own. WithInheritedProtocolsAsync adds the jobs whose job page
            // shows the protocol of files that they took over from an earlier attempt.
            j.Protocols.Any());

    // Jobs still live for a pull request — not yet terminal — so a newer push supersedes them, a closed PR
    // cancels them, and intake treats them as an existing job rather than creating a duplicate. Budget-held and
    // budget-exceeded jobs are waiting on a manual restart, so they remain live for these purposes.
    private static readonly JobStatus[] ActiveJobStatuses =
        [JobStatus.Pending, JobStatus.Processing, JobStatus.BudgetHeld, JobStatus.BudgetExceeded, JobStatus.AdmissionHeld];

    // The status of a job no worker or runner has claimed yet.
    private static readonly JobStatus[] QueuedJobStatuses = [JobStatus.Pending];

    // The columns each conditional statement below decides. A tracked copy takes these from the row the
    // statement wrote even when its caller has edited them, because an edit left in place is saved back
    // afterwards and undoes the transition.
    private static readonly string[] StatusStatementProperties = [nameof(ReviewJob.Status)];

    private static readonly string[] ClaimStatementProperties =
        [nameof(ReviewJob.Status), nameof(ReviewJob.ProcessingStartedAt)];

    private static readonly string[] RequeueStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    private static readonly string[] AdmissionHoldStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.HeldUntil),
        nameof(ReviewJob.AdmissionRefusalReason),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    private static readonly string[] AdmissionRefusalStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.AdmissionRefusalReason),
        nameof(ReviewJob.AdmissionPolicyFingerprint),
        nameof(ReviewJob.HeldUntil),
        nameof(ReviewJob.CompletedAt),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    private static readonly string[] HoldReleaseStatementProperties =
        [nameof(ReviewJob.Status), nameof(ReviewJob.HeldUntil)];

    private static readonly string[] StopStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.CompletedAt),
        nameof(ReviewJob.ErrorMessage),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    // An execution ends its job with a failure, a completion or the deletion of a skipped job. None of these replaces a
    // stop, a cancellation, a supersede or a refused admission: another request or another host can store one of these
    // decisions while the execution still runs, and the execution learns of it only at its next status read.
    private static readonly JobStatus[] ExecutionEndKeepsStatuses =
        [JobStatus.Cancelled, JobStatus.Superseded, JobStatus.Stopped, JobStatus.AdmissionRefused];

    // A failure also keeps a completed job. The completion stores the result after the provider posted the comments, so
    // an error in a step that follows it, such as a protocol write, must not turn the review into a failed one.
    private static readonly JobStatus[] FailureKeepsStatuses = [.. ExecutionEndKeepsStatuses, JobStatus.Completed];

    private static readonly string[] CompletionStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.CompletedAt),
        nameof(ReviewJob.Result),
        nameof(ReviewJob.ResultSummary),
        nameof(ReviewJob.CompletionReason),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    private static readonly string[] SoftCappedCompletionStatementProperties =
    [
        .. CompletionStatementProperties,
        nameof(ReviewJob.BudgetBlockScope),
        nameof(ReviewJob.BudgetBlockCapKind),
        nameof(ReviewJob.BudgetBlockThresholdUsd),
        nameof(ReviewJob.BudgetBlockSpentUsd),
    ];

    private static readonly string[] SupersedeStatementProperties =
    [
        nameof(ReviewJob.Status),
        nameof(ReviewJob.CompletedAt),
        nameof(ReviewJob.LeaseOwner),
        nameof(ReviewJob.LeaseExpiresAt),
        nameof(ReviewJob.LastHeartbeatAt),
    ];

    /// <inheritdoc />
    public async Task<bool> TryTransitionAsync(Guid id, JobStatus from, JobStatus to, CancellationToken ct = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            return await this.TryTransitionInMemoryAsync(id, from, to, ct).ConfigureAwait(false);
        }

        // One conditional statement, carrying the expected status in its predicate, so the database picks the
        // winner. Loading the row, comparing its status in memory, and saving it back let two hosts both
        // be told they had won: there is no concurrency token on this model for the save to catch.
        var candidates = dbContext.ReviewJobs.Where(j => j.Id == id && j.Status == from);
        if (from == JobStatus.Processing && to == JobStatus.Pending)
        {
            // Never while comments are going out: requeuing a publishing job is how the same review gets
            // posted twice, whoever asks.
            candidates = candidates.Where(j => j.PublishingStartedAt == null);
        }

        int affected;
        string[] statementProperties;
        if (to == JobStatus.Processing)
        {
            affected = await candidates.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, to)
                    .SetProperty(j => j.ProcessingStartedAt, DateTimeOffset.UtcNow),
                ct);
            statementProperties = ClaimStatementProperties;
        }
        else if (from == JobStatus.Processing && to == JobStatus.Pending)
        {
            // A requeued job goes back to the pool clean. Left stamped, the lease columns make a
            // Pending job read as held, and the next claim inherits state from an attempt that is over.
            affected = await candidates.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, to)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct);
            statementProperties = RequeueStatementProperties;
        }
        else
        {
            affected = await candidates.ExecuteUpdateAsync(setters => setters.SetProperty(j => j.Status, to), ct);
            statementProperties = StatusStatementProperties;
        }

        if (affected == 0)
        {
            return false;
        }

        // That statement went straight to the database, so a copy this context happens to be tracking still
        // holds the old status, and callers hand exactly that instance on to execution.
        await this.ReloadTrackedAsync(id, statementProperties, ct).ConfigureAwait(false);

        if (from == JobStatus.Processing && to == JobStatus.Pending)
        {
            // Recovery reset: the job is leaving Processing, so any still-open protocol
            // rows are abandoned in-flight passes that will never be finalized.
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    public IReadOnlyList<ReviewJob> GetAllForClient(Guid clientId)
    {
        var jobs = dbContext.ReviewJobs
            .Where(j => j.ClientId == clientId)
            .OrderByDescending(j => j.SubmittedAt)
            .ToList();

        this.HydrateSourceScopes(jobs);
        return jobs;
    }

    /// <inheritdoc />
    public IReadOnlyList<ReviewJob> GetPendingJobs()
    {
        var jobs = dbContext.ReviewJobs
            .Where(j => j.Status == JobStatus.Pending)
            .OrderBy(j => j.SubmittedAt)
            .ToList();

        this.HydrateSourceScopes(jobs);
        return jobs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReviewJob>> GetClaimCandidatesAsync(
        int limit,
        DateTimeOffset? submittedAfter = null,
        CancellationToken ct = default)
    {
        if (limit < 1)
        {
            return [];
        }

        var inactiveClients = dbContext.InactiveClientIds();
        var clientsAtTenantCap = dbContext.ClientIdsAtTenantReviewCap();
        var pending = dbContext.ReviewJobs.Where(j => j.Status == JobStatus.Pending
                                                      && !inactiveClients.Contains(j.ClientId)
                                                      && !clientsAtTenantCap.Contains(j.ClientId));
        if (submittedAfter is { } cursor)
        {
            pending = pending.Where(j => j.SubmittedAt > cursor);
        }

        var jobs = await pending
            .OrderBy(j => j.SubmittedAt)
            .Take(limit)
            .ToListAsync(ct);

        await this.HydrateSourceScopesAsync(jobs, ct);
        return jobs;
    }

    /// <inheritdoc />
    public ReviewJob? FindActiveJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
    {
        return dbContext.ReviewJobs
            .Where(j => j.ClientId == clientId)
            .AsEnumerable()
            .FirstOrDefault(j => string.Equals(j.OrganizationUrl, organizationUrl, StringComparison.Ordinal)
                                 && string.Equals(j.ProjectId, projectId, StringComparison.Ordinal)
                                 && RepositoryMatches(j, repositoryId, projectId)
                                 && j.PullRequestId == pullRequestId
                                 && j.IterationId == iterationId
                                 && ActiveJobStatuses.Contains(j.Status));
    }

    /// <inheritdoc />
    public ReviewJob? FindCompletedJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
    {
        return dbContext.ReviewJobs
            .Where(j => j.ClientId == clientId)
            .AsEnumerable()
            .Where(j => string.Equals(j.OrganizationUrl, organizationUrl, StringComparison.Ordinal)
                        && string.Equals(j.ProjectId, projectId, StringComparison.Ordinal)
                        && RepositoryMatches(j, repositoryId, projectId)
                        && j.PullRequestId == pullRequestId
                        && j.IterationId == iterationId
                        && j.Status == JobStatus.Completed)
            .OrderByDescending(j => j.CompletedAt)
            .FirstOrDefault();
    }

    /// <inheritdoc />
    public ReviewJob? FindFailedJob(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId)
    {
        return dbContext.ReviewJobs
            .Where(j => j.ClientId == clientId)
            .AsEnumerable()
            .Where(j => string.Equals(j.OrganizationUrl, organizationUrl, StringComparison.Ordinal)
                        && string.Equals(j.ProjectId, projectId, StringComparison.Ordinal)
                        && RepositoryMatches(j, repositoryId, projectId)
                        && j.PullRequestId == pullRequestId
                        && j.IterationId == iterationId
                        && j.Status == JobStatus.Failed)
            .OrderByDescending(j => j.CompletedAt)
            .FirstOrDefault();
    }

    /// <inheritdoc />
    public ReviewJob? GetById(Guid id)
    {
        var job = dbContext.ReviewJobs.Find(id);
        if (job is not null)
        {
            this.HydrateSourceScope(job);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task<JobStatus?> GetStatusAsync(Guid id, CancellationToken ct = default)
    {
        return await dbContext.ReviewJobs.AsNoTracking()
            .Where(job => job.Id == id)
            .Select(job => (JobStatus?)job.Status)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<(int total, IReadOnlyList<ReviewJob> items)> GetAllJobsAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        int? pullRequestId = null,
        CancellationToken ct = default)
    {
        var query = dbContext.ReviewJobs.AsQueryable();
        if (status.HasValue)
        {
            query = query.Where(j => j.Status == status.Value);
        }

        if (clientId.HasValue)
        {
            query = query.Where(j => j.ClientId == clientId.Value);
        }

        if (pullRequestId.HasValue)
        {
            query = query.Where(j => j.PullRequestId == pullRequestId.Value);
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .Include(j => j.Protocols)
            .OrderByDescending(j => j.SubmittedAt)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);

        await this.HydrateSourceScopesAsync(items, ct);

        return (total, items);
    }

    /// <inheritdoc />
    public Task<(int total, IReadOnlyList<JobListPageItemDto> items)> GetJobListPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        int? pullRequestId = null,
        CancellationToken ct = default)
    {
        return this.GetJobListPageAsync(
            limit,
            offset,
            status,
            clientId.HasValue ? [clientId.Value] : null,
            pullRequestId,
            ct);
    }

    /// <inheritdoc />
    public async Task<(int total, IReadOnlyList<JobListPageItemDto> items)> GetJobListPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        IEnumerable<Guid>? clientIds,
        int? pullRequestId = null,
        CancellationToken ct = default)
    {
        var query = dbContext.ReviewJobs.AsNoTracking();
        if (status.HasValue)
        {
            query = query.Where(j => j.Status == status.Value);
        }

        if (clientIds is not null)
        {
            var idList = clientIds as IList<Guid> ?? clientIds.ToList();
            query = idList.Count == 0
                ? query.Where(j => false)
                : query.Where(j => idList.Contains(j.ClientId));
        }

        if (pullRequestId.HasValue)
        {
            query = query.Where(j => j.PullRequestId == pullRequestId.Value);
        }

        var total = await query.CountAsync(ct).ConfigureAwait(false);

        var items = await query
            .OrderByDescending(j => j.SubmittedAt)
            .Skip(offset)
            .Take(limit)
            .Select(ListItemProjection)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (total, await this.WithInheritedProtocolsAsync(items, ct).ConfigureAwait(false));
    }

    // The job page shows the protocol rows of a job and the protocol that it selects for the files that the job took over
    // from an earlier attempt, as EfReviewDiagnosticsReader.GetJobProtocolAsync reads them. The projection reads the
    // first part, and InheritedReviewProtocol decides the second one for the jobs without protocol rows of their own.
    private async Task<List<JobListPageItemDto>> WithInheritedProtocolsAsync(List<JobListPageItemDto> items, CancellationToken ct)
    {
        var withoutOwnProtocol = items.Where(item => !item.HasProtocol).Select(item => item.Id).ToArray();
        if (withoutOwnProtocol.Length == 0)
        {
            return items;
        }

        var inherited = await InheritedReviewProtocol.FindJobsWithInheritedProtocolAsync(dbContext, withoutOwnProtocol, ct).ConfigureAwait(false);
        return items.Select(item => inherited.Contains(item.Id) ? item with { HasProtocol = true } : item).ToList();
    }

    /// <inheritdoc />
    public Task<(int total, IReadOnlyList<PullRequestHistoryGroupDto> items)> GetPullRequestHistoryPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        Guid? clientId = null,
        CancellationToken ct = default)
    {
        return this.GetPullRequestHistoryPageAsync(
            limit,
            offset,
            status,
            clientId.HasValue ? [clientId.Value] : null,
            ct);
    }

    /// <inheritdoc />
    public async Task<(int total, IReadOnlyList<PullRequestHistoryGroupDto> items)> GetPullRequestHistoryPageAsync(
        int limit,
        int offset,
        JobStatus? status,
        IEnumerable<Guid>? clientIds,
        CancellationToken ct = default)
    {
        var query = dbContext.ReviewJobs.AsNoTracking();
        if (status.HasValue)
        {
            query = query.Where(j => j.Status == status.Value);
        }

        if (clientIds is not null)
        {
            var idList = clientIds as IList<Guid> ?? clientIds.ToList();
            query = idList.Count == 0
                ? query.Where(j => false)
                : query.Where(j => idList.Contains(j.ClientId));
        }

        // Which pull requests belong on this page, and how many exist in total. Aggregating over scalar
        // columns and taking the count from the same pass keeps this one scan rather than two.
        var page = await query
            .GroupBy(j => new { j.OrganizationUrl, j.ProjectId, j.RepositoryId, j.PullRequestId })
            .Select(g => new
            {
                g.Key,
                LatestActivityAt = g.Max(j => j.CompletedAt ?? j.ProcessingStartedAt ?? j.SubmittedAt),
            })
            .OrderByDescending(g => g.LatestActivityAt)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var totalGroups = await CountPullRequestGroupsAsync(query, ct).ConfigureAwait(false);
        if (page.Count == 0)
        {
            return (totalGroups, []);
        }

        // Every run for the pull requests on this page. Matching each key in full lets the pull-request
        // identity index serve the lookup; a page holds a handful of pull requests, so this stays small.
        var keyFilter = BuildPullRequestKeyFilter(page.Select(p => (p.Key.OrganizationUrl, p.Key.ProjectId, p.Key.RepositoryId, p.Key.PullRequestId)).ToList());

        var jobs = await this.WithInheritedProtocolsAsync(
                await query
                    .Where(keyFilter)
                    .Select(ListItemProjection)
                    .ToListAsync(ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);

        var jobsByKey = jobs
            .GroupBy(j => (j.OrganizationUrl, j.ProjectId, j.RepositoryId, j.PullRequestId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var groups = new List<PullRequestHistoryGroupDto>(page.Count);
        foreach (var entry in page)
        {
            var key = (entry.Key.OrganizationUrl, entry.Key.ProjectId, entry.Key.RepositoryId, entry.Key.PullRequestId);
            if (!jobsByKey.TryGetValue(key, out var groupJobs) || groupJobs.Count == 0)
            {
                // A run finishing between the two reads can move a pull request off this page. Skipping it
                // is better than emitting a group with no runs in it.
                continue;
            }

            // Running work first, then most recent, so a pull request being reviewed right now leads.
            groupJobs.Sort(CompareJobsForDisplay);

            var newest = groupJobs[0];
            var anyPriced = groupJobs.Exists(j => j.TotalEstimatedCostUsd is not null);
            var anyUnpriced = groupJobs.Exists(j => j.TotalEstimatedCostUsd is null);

            groups.Add(
                new PullRequestHistoryGroupDto(
                    entry.Key.OrganizationUrl,
                    entry.Key.ProjectId,
                    entry.Key.RepositoryId,
                    entry.Key.PullRequestId,
                    newest.ClientId,
                    newest.PrTitle,
                    newest.PrRepositoryName,
                    newest.PrSourceBranch,
                    newest.PrTargetBranch,
                    entry.LatestActivityAt,
                    groupJobs.Sum(j => j.TotalInputTokens),
                    groupJobs.Sum(j => j.TotalOutputTokens),
                    anyPriced ? groupJobs.Sum(j => j.TotalEstimatedCostUsd ?? 0m) : null,
                    groupJobs.Exists(j => j.CostIsApproximate) || (anyPriced && anyUnpriced),
                    groupJobs,
                    newest.Provider,
                    newest.HostBaseUrl,
                    newest.RepositoryProjectPath));
        }

        return (totalGroups, groups);
    }

    private static Task<int> CountPullRequestGroupsAsync(IQueryable<ReviewJob> query, CancellationToken ct)
    {
        return query
            .GroupBy(j => new { j.OrganizationUrl, j.ProjectId, j.RepositoryId, j.PullRequestId })
            .CountAsync(ct);
    }

    /// <summary>Orders a pull request's runs for display: running work first, then most recent first.</summary>
    private static int CompareJobsForDisplay(JobListPageItemDto left, JobListPageItemDto right)
    {
        var leftActive = left.Status is JobStatus.Processing or JobStatus.Pending;
        var rightActive = right.Status is JobStatus.Processing or JobStatus.Pending;
        if (leftActive != rightActive)
        {
            return leftActive ? -1 : 1;
        }

        var leftAt = left.CompletedAt ?? left.ProcessingStartedAt ?? left.SubmittedAt;
        var rightAt = right.CompletedAt ?? right.ProcessingStartedAt ?? right.SubmittedAt;
        return rightAt.CompareTo(leftAt);
    }

    /// <summary>
    ///     Builds <c>key = a OR key = b OR …</c> over the four columns that identify a pull request, so each
    ///     disjunct can be served by the pull-request identity index.
    /// </summary>
    private static Expression<Func<ReviewJob, bool>> BuildPullRequestKeyFilter(
        IReadOnlyList<(string OrganizationUrl, string ProjectId, string RepositoryId, int PullRequestId)> keys)
    {
        var job = Expression.Parameter(typeof(ReviewJob), "j");
        Expression? any = null;

        foreach (var key in keys)
        {
            var matches = Expression.AndAlso(
                Expression.AndAlso(
                    Expression.Equal(
                        Expression.Property(job, nameof(ReviewJob.OrganizationUrl)),
                        Expression.Constant(key.OrganizationUrl)),
                    Expression.Equal(
                        Expression.Property(job, nameof(ReviewJob.ProjectId)),
                        Expression.Constant(key.ProjectId))),
                Expression.AndAlso(
                    Expression.Equal(
                        Expression.Property(job, nameof(ReviewJob.RepositoryId)),
                        Expression.Constant(key.RepositoryId)),
                    Expression.Equal(
                        Expression.Property(job, nameof(ReviewJob.PullRequestId)),
                        Expression.Constant(key.PullRequestId))));

            any = any is null ? matches : Expression.OrElse(any, matches);
        }

        return Expression.Lambda<Func<ReviewJob, bool>>(any ?? Expression.Constant(false), job);
    }

    /// <inheritdoc />
    public async Task UpdateInScopeChangedFileCountAsync(Guid id, int count, CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        job.SetInScopeChangedFileCount(count);
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<int> CountReviewedFilesAsync(Guid jobId, CancellationToken ct = default)
    {
        // Index-backed COUNT over review_file_results boolean columns (ix_review_file_results_job_id):
        // projection-only, loads no file-result text. Same "reviewed" predicate as the list projection.
        return dbContext.ReviewFileResults
            .Where(r => r.JobId == jobId && r.IsComplete && !r.IsFailed && !r.IsExcluded && !r.IsCarriedForward)
            .CountAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReviewJob>> GetProcessingJobsAsync(CancellationToken ct = default)
    {
        var jobs = await dbContext.ReviewJobs
            .Where(j => j.Status == JobStatus.Processing)
            .ToListAsync(ct);

        await this.HydrateSourceScopesAsync(jobs, ct);
        return jobs;
    }

    /// <inheritdoc />
    public Task<int> CountProcessingJobsAsync(CancellationToken ct = default)
    {
        return dbContext.ReviewJobs.CountAsync(j => j.Status == JobStatus.Processing, ct);
    }

    /// <inheritdoc />
    public async Task AddAsync(ReviewJob job, CancellationToken ct = default)
    {
        dbContext.ReviewJobs.Add(job);
        await this.PersistJobSourceScopeAsync(job, ct);
        await dbContext.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<TryAddReviewJobResult> TryAddIfNoActiveDuplicateAsync(ReviewJob job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        await this.AcquireReviewJobLockAsync(job, ct);

        var activeJobs = await dbContext.ReviewJobs
            .Where(candidate => candidate.ClientId == job.ClientId
                                && candidate.OrganizationUrl == job.OrganizationUrl
                                && candidate.ProjectId == job.ProjectId
                                && candidate.PullRequestId == job.PullRequestId
                                && ActiveJobStatuses.Contains(candidate.Status))
            .ToListAsync(ct);
        activeJobs = activeJobs
            .Where(candidate => RepositoryMatches(candidate, job.RepositoryId, job.ProjectId))
            .ToList();

        var currentRevisionKey = ReviewRevisionKeys.TryGetStoredKey(job.ReviewRevisionReference);
        if (!string.IsNullOrWhiteSpace(currentRevisionKey))
        {
            var duplicateJob = activeJobs.FirstOrDefault(candidate => string.Equals(
                ReviewRevisionKeys.GetStoredKey(candidate.ReviewRevisionReference, candidate.IterationId),
                currentRevisionKey,
                StringComparison.Ordinal));
            if (duplicateJob is not null)
            {
                await transaction.CommitAsync(ct);
                return new TryAddReviewJobResult(false, duplicateJob, 0);
            }

            var cancelledSupersededJobCount = 0;
            foreach (var activeJob in activeJobs.Where(candidate => !string.Equals(
                         ReviewRevisionKeys.GetStoredKey(candidate.ReviewRevisionReference, candidate.IterationId),
                         currentRevisionKey,
                         StringComparison.Ordinal)))
            {
                if (activeJob.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled or JobStatus.Superseded)
                {
                    continue;
                }

                activeJob.Status = JobStatus.Superseded;
                activeJob.CompletedAt = DateTimeOffset.UtcNow;
                cancelledSupersededJobCount++;
            }

            dbContext.ReviewJobs.Add(job);
            await this.PersistJobSourceScopeAsync(job, ct);
            await dbContext.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new TryAddReviewJobResult(true, null, cancelledSupersededJobCount);
        }

        var duplicateIterationJob = activeJobs.FirstOrDefault(candidate => candidate.IterationId == job.IterationId);
        if (duplicateIterationJob is not null)
        {
            await transaction.CommitAsync(ct);
            return new TryAddReviewJobResult(false, duplicateIterationJob, 0);
        }

        dbContext.ReviewJobs.Add(job);
        await this.PersistJobSourceScopeAsync(job, ct);
        await dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new TryAddReviewJobResult(true, null, 0);
    }

    /// <inheritdoc />
    public async Task UpdateRetryCountAsync(Guid id, int retryCount, CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null)
        {
            return;
        }

        job.RetryCount = retryCount;
        await dbContext.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task SetFailedAsync(Guid id, string errorMessage, CancellationToken ct = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            // The in-memory provider of the controller tests has no statement form and no second writer.
            var tracked = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (tracked is null || FailureKeepsStatuses.Contains(tracked.Status))
            {
                return;
            }

            tracked.ErrorMessage = errorMessage;
            tracked.Status = JobStatus.Failed;
            tracked.CompletedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            await this.ClearLeaseAsync(tracked, ct).ConfigureAwait(false);
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
            return;
        }

        // The statement compares the stored status. A tracked instance of this scope can still show the status of an
        // earlier load while another scope has stopped or completed the job since, and a failure written from that
        // instance would replace the stop or the completion.
        var completedAt = DateTimeOffset.UtcNow;
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && !FailureKeepsStatuses.Contains(j.Status))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.Failed)
                    .SetProperty(j => j.ErrorMessage, errorMessage)
                    .SetProperty(j => j.CompletedAt, completedAt)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (affected != 1)
        {
            return;
        }

        await this.CompleteStatementTransitionAsync(id, StopStatementProperties, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            // The in-memory provider of the controller tests has no statement form and no second writer.
            var tracked = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (tracked is null || ExecutionEndKeepsStatuses.Contains(tracked.Status))
            {
                return false;
            }

            dbContext.ReviewJobs.Remove(tracked);
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }

        // The statement compares the stored status. A job that a user stopped through another request or on another
        // host after this execution read it is kept, so the stop stays in the job's history.
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && !ExecutionEndKeepsStatuses.Contains(j.Status))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        if (affected == 0)
        {
            return false;
        }

        // The database removed the protocols and the file results of the job through their cascading foreign keys. The
        // entries this context tracks for the job and for those rows describe rows that no longer exist, and a later
        // save on this context would try to update them.
        foreach (var entry in dbContext.ChangeTracker.Entries().ToList())
        {
            if (entry.Entity is ReviewJob job && job.Id == id
                || entry.Entity is ReviewFileResult fileResult && fileResult.JobId == id
                || entry.Entity is ReviewJobProtocol protocol && protocol.JobId == id)
            {
                entry.State = EntityState.Detached;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> SetResultAsync(Guid id, ReviewResult result, CancellationToken ct = default)
    {
        var (completed, job) = dbContext.Database.IsRelational()
            ? await this.CompleteWithStatementAsync(id, result, ct).ConfigureAwait(false)
            : await this.CompleteTrackedAsync(id, result, ct).ConfigureAwait(false);
        if (!completed)
        {
            return false;
        }

        try
        {
            // An in-process review and a runner's submission both reach this method through the same publication
            // step, so one hook covers either. A job that could not be read after the completion is left out of the
            // rollup, as a failed rollup write leaves it out.
            if (job is not null)
            {
                await this.RecordAuthorActivityAsync(job, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // The completion is durable at this point, and its lease and its protocols are already closed. Metering is
            // optional, so a cancellation while it is being recorded still finalizes the usage.
            try
            {
                if (!await dbContext.ReviewJobProtocols.AnyAsync(p => p.JobId == id && p.CompletedAt == null, CancellationToken.None)
                        .ConfigureAwait(false))
                {
                    if (dbContext.Database.IsRelational())
                    {
                        await dbContext.ReviewJobs.Where(j => j.Id == id && j.Status == JobStatus.Completed)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.UsageFinalizedAt, DateTimeOffset.UtcNow), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    else if (job is not null)
                    {
                        job.UsageFinalizedAt = DateTimeOffset.UtcNow;
                        await dbContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to finalize usage for completed review job {JobId}; reconciliation will retry.", id);
            }
        }

        return true;
    }

    /// <summary>
    ///     Completes the job with one conditional statement. Returns whether the statement completed the job, and the
    ///     completed job when it could be read afterwards.
    /// </summary>
    /// <remarks>
    ///     The statement compares the stored status. A tracked instance of this scope can still show the status of an
    ///     earlier load while another scope has stopped the job since, and a completion saved from that instance would
    ///     replace the stop with Completed. The statement writes the status, the result and the cleared lease together.
    ///     <para>
    ///         The statement, the refresh of the tracked job and the save of edits that a caller sharing this context made
    ///         to the tracked job run in one transaction, as the tracked completion saved those edits with the completion.
    ///         A failure in any of them rolls the completion back. The job is then still executing with its lease expiry
    ///         recorded, so the expiry sweep can take it back, and the error reaches the caller. After the commit, the
    ///         steps that follow do not throw: closing the open protocols logs its own failure, and a failed read of the
    ///         completed job is logged and skips only the rollup of its author.
    ///     </para>
    /// </remarks>
    private async Task<(bool Completed, ReviewJob? Job)> CompleteWithStatementAsync(Guid id, ReviewResult result, CancellationToken ct)
    {
        var completedAt = DateTimeOffset.UtcNow;
        var completionReason = result.TimeLimitReached
            ? ReviewJobCompletionReason.TimeLimitReached
            : ReviewJobCompletionReason.None;
        var softCap = SoftCapBlock(result);

        // A transaction that the caller opened decides the commit itself.
        await using (var transaction = dbContext.Database.CurrentTransaction is null
                         ? await dbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
                         : null)
        {
            var affected = await dbContext.ReviewJobs
                .Where(j => j.Id == id && !ExecutionEndKeepsStatuses.Contains(j.Status))
                .ExecuteUpdateAsync(
                    setters =>
                    {
                        setters
                            .SetProperty(j => j.Status, JobStatus.Completed)
                            .SetProperty(j => j.CompletedAt, completedAt)
                            .SetProperty(j => j.Result, result)
                            .SetProperty(j => j.ResultSummary, result.Summary)
                            .SetProperty(j => j.CompletionReason, completionReason)
                            .SetProperty(j => j.LeaseOwner, (string?)null)
                            .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null);
                        if (softCap is { } block)
                        {
                            setters
                                .SetProperty(j => j.BudgetBlockScope, BudgetScopeKind.Increment)
                                .SetProperty(j => j.BudgetBlockCapKind, BudgetCapKind.Soft)
                                .SetProperty(j => j.BudgetBlockThresholdUsd, block.ThresholdUsd)
                                .SetProperty(j => j.BudgetBlockSpentUsd, block.SpentUsd);
                        }
                    },
                    ct)
                .ConfigureAwait(false);
            if (affected != 1)
            {
                return (false, null);
            }

            // Once the statement matched the job, the transaction is finished without the caller's token: a cancellation
            // at this point would roll back a completion whose comments the provider already posted.
            await this.ReloadTrackedAsync(
                    id,
                    softCap is null ? CompletionStatementProperties : SoftCappedCompletionStatementProperties,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (dbContext.ChangeTracker.HasChanges())
            {
                await dbContext.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (transaction is not null)
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        try
        {
            return (true, await dbContext.ReviewJobs.FindAsync([id], CancellationToken.None).ConfigureAwait(false));
        }
        catch (Exception exception)
        {
            this.LogCompletedJobUnreadable(exception, id);
            return (true, null);
        }
    }

    /// <summary>
    ///     The completion through the change tracker, for the in-memory provider of the controller tests, which has no
    ///     statement form and no second writer.
    /// </summary>
    private async Task<(bool Completed, ReviewJob? Job)> CompleteTrackedAsync(Guid id, ReviewResult result, CancellationToken ct)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || ExecutionEndKeepsStatuses.Contains(job.Status))
        {
            return (false, null);
        }

        job.ApplyResult(result);
        job.Status = JobStatus.Completed;
        job.CompletedAt = DateTimeOffset.UtcNow;
        if (SoftCapBlock(result) is { } block)
        {
            job.SetBudgetBlock(BudgetScopeKind.Increment, BudgetCapKind.Soft, block.ThresholdUsd, block.SpentUsd);
        }

        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await this.ClearLeaseAsync(job, CancellationToken.None).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        return (true, job);
    }

    /// <summary>
    ///     The budget block a completed job records when a per-increment soft cap stopped it from scanning further files.
    ///     Such a job finishes with a synthesis and completes normally. The block lets the UI mark the review soft-capped,
    ///     and the Completed status tells it apart from a hard budget cut, which ends as BudgetExceeded.
    /// </summary>
    private static (decimal ThresholdUsd, decimal SpentUsd)? SoftCapBlock(ReviewResult result)
    {
        return result.BudgetSoftCapped
               && result.BudgetSoftCapThresholdUsd is { } threshold
               && result.BudgetSoftCapSpentUsd is { } spent
            ? (threshold, spent)
            : null;
    }

    /// <summary>
    ///     Puts the reviewed pull request's author into the current month's rollup.
    /// </summary>
    /// <remarks>
    ///     A job whose columns name no author contributes nothing. The author is only known from a fetch, so a
    ///     job that never had one recorded is left out of the count rather than counted as an unknown person.
    ///     <para>
    ///         Fail-soft. Nothing in the review reads the rollup, so a write that fails is logged and the job
    ///         still completes. What a lost write costs is one author missing from one month, which undercounts
    ///         that month unless the same author has other work complete within it; it never blocks the review
    ///         or leaves the job in a state that has to be repaired.
    ///     </para>
    ///     <para>
    ///         Rebuilding the author reference happens inside the guarded block, because it parses the stored
    ///         host URL and a row carrying one this repository cannot parse would otherwise throw past the
    ///         guard and fail the completion.
    ///     </para>
    ///     <para>
    ///         The signals the row carries about the account travel with it, because whether the author counts
    ///         is decided where they are recorded. The bot flag is the provider's own, and it is stated by
    ///         GitHub alone; the login and the display name are what the name-based rules read.
    ///     </para>
    /// </remarks>
    private async Task RecordAuthorActivityAsync(ReviewJob job, CancellationToken ct)
    {
        if (authorActivityRecorder is null || string.IsNullOrWhiteSpace(job.PrAuthorExternalUserId))
        {
            return;
        }

        try
        {
            var author = job.PullRequestAuthorReference!;
            await authorActivityRecorder
                .RecordAsync(
                    new AuthorActivityObservation(
                        author.Host,
                        author.ExternalUserId,
                        AuthorActivitySource.Review,
                        author.Login,
                        author.DisplayName,
                        author.IsBot),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            this.LogAuthorActivityNotRecorded(exception, job.Id);
        }
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetByIdWithFileResultsAsync(Guid id, CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs
            .Include(j => j.FileReviewResults)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Uses a short-lived <see cref="MeisterProPRDbContext" /> from the factory so concurrent
    ///     calls from parallel file-review tasks cannot share the same context instance.
    /// </remarks>
    public async Task AddFileResultAsync(ReviewFileResult result, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = result.ModelEvidence is not null && db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (result.ModelEvidence is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM review_jobs WHERE id={result.JobId} FOR UPDATE", ct);
        }

        await this.FenceModelEvidenceAsync(db, result, ct);
        db.ReviewFileResults.Add(result);
        await db.SaveChangesAsync(ct);
        await RefreshReviewedFileCountAsync(db, result.JobId, ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Uses a short-lived <see cref="MeisterProPRDbContext" /> from the factory so concurrent
    ///     calls from parallel file-review tasks cannot share the same context instance.
    /// </remarks>
    public async Task UpdateFileResultAsync(ReviewFileResult result, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = result.ModelEvidence is not null && db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (result.ModelEvidence is not null && db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM review_jobs WHERE id={result.JobId} FOR UPDATE", ct);
        }

        await this.FenceModelEvidenceAsync(db, result, ct);
        db.ReviewFileResults.Update(result);
        await db.SaveChangesAsync(ct);
        await RefreshReviewedFileCountAsync(db, result.JobId, ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
    }

    /// <summary>
    ///     Recomputes the job's reviewed-file count from its file results and stores it on the job row.
    /// </summary>
    /// <remarks>
    ///     Recomputed rather than incremented: a file result is written once when review starts on it and
    ///     again when it finishes, and parallel file tasks interleave, so an increment would drift. A single
    ///     statement that assigns the count from a subquery is correct whatever order the writers arrive in.
    ///     The count is index-backed and paid once per file, off the read path.
    /// </remarks>
    private static Task RefreshReviewedFileCountAsync(
        MeisterProPRDbContext db,
        Guid jobId,
        CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return Task.CompletedTask;
        }

        return db.ReviewJobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        j => j.ReviewedFileCount,
                        j => db.ReviewFileResults.Count(r =>
                            r.JobId == jobId
                            && r.IsComplete
                            && !r.IsFailed
                            && !r.IsExcluded
                            && !r.IsCarriedForward))
                    // Completing files is the progress that clears a job's run of interruptions. Without
                    // this, a job interrupted by three unrelated deploys would exhaust its reclaim budget
                    // even though every attempt had got further than the one before.
                    .SetProperty(j => j.ConsecutiveReclaimCount, 0),
                ct);
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetByIdWithProtocolsAsync(Guid id, CancellationToken ct = default)
    {
        // Read-only path: every caller (the full per-pass trace reader and its inherited-source
        // fallbacks) only projects the loaded graph into DTOs and never persists it. Skipping change
        // tracking roughly halves the managed-heap footprint of a heavy trace (which carries the full
        // event bodies and phase_timings jsonb).
        var job = await dbContext.ReviewJobs
            .AsNoTracking()
            .AsSplitQuery()
            .Include(j => j.Protocols.OrderByDescending(p => p.AttemptNumber))
            .ThenInclude(p => p.Events.OrderBy(e => e.OccurredAt))
            .Include(j => j.FileReviewResults)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetByIdWithProtocolsForOverviewAsync(Guid id, CancellationToken ct = default)
    {
        // Query 1: job + protocols (ordered) + file results, WITHOUT events. Loading events here would
        // pull every column including the heavy phase_timings jsonb; events are attached separately below
        // via a projection that excludes that column.
        var job = await dbContext.ReviewJobs
            .AsNoTracking()
            .AsSplitQuery()
            .Include(j => j.Protocols.OrderByDescending(p => p.AttemptNumber))
            .Include(j => j.FileReviewResults)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

        if (job is null)
        {
            return null;
        }

        // Query 2: load every event column EXCEPT phase_timings, and the text columns (InputTextSample,
        // SystemPrompt, OutputSummary) only for the events whose bodies the overview parses. Every other body is
        // replaced by a placeholder on the overview, so for those events the load only records whether an output
        // exists, as an empty string. The output of a failed event is loaded, because the overview shows it next
        // to the error.
        var protocolIds = job.Protocols.Select(p => p.Id).ToList();
        var parsedEventNames = EfReviewDiagnosticsReader.OverviewParsedEventNames;
        var events = await dbContext.ProtocolEvents
            .AsNoTracking()
            .Where(e => protocolIds.Contains(e.ProtocolId))
            .OrderBy(e => e.OccurredAt)
            .Select(e => new ProtocolEvent
            {
                Id = e.Id,
                ProtocolId = e.ProtocolId,
                Kind = e.Kind,
                Name = e.Name,
                OccurredAt = e.OccurredAt,
                InputTokens = e.InputTokens,
                OutputTokens = e.OutputTokens,
                CachedInputTokens = e.CachedInputTokens,
                CacheWriteTokens = e.CacheWriteTokens,
                ReasoningTokens = e.ReasoningTokens,
                CacheStatus = e.CacheStatus,
                CacheMissCategory = e.CacheMissCategory,
                PrefixEligibility = e.PrefixEligibility,
                ToolEvidenceAction = e.ToolEvidenceAction,
                ToolEvidenceSourceToolName = e.ToolEvidenceSourceToolName,
                ToolEvidenceOriginalPayloadTokens = e.ToolEvidenceOriginalPayloadTokens,
                ToolEvidenceBoundedPayloadTokens = e.ToolEvidenceBoundedPayloadTokens,
                ToolEvidenceRefreshable = e.ToolEvidenceRefreshable,
                FinalizationAttemptKind = e.FinalizationAttemptKind,
                FinalizationReason = e.FinalizationReason,
                FinalizationOutcome = e.FinalizationOutcome,
                InputTextSample = parsedEventNames.Contains(e.Name) ? e.InputTextSample : null,
                StartedAt = e.StartedAt,
                CompletedAt = e.CompletedAt,
                DurationMs = e.DurationMs,
                WaitDurationMs = e.WaitDurationMs,
                ActiveDurationMs = e.ActiveDurationMs,
                TimingAvailability = e.TimingAvailability,
                ToolOutcome = e.ToolOutcome,
                SystemPrompt = parsedEventNames.Contains(e.Name) ? e.SystemPrompt : null,
                OutputSummary = parsedEventNames.Contains(e.Name) || e.Error != null
                    ? e.OutputSummary
                    : e.OutputSummary != null
                        ? string.Empty
                        : null,
                EventCategory = e.EventCategory,
                Error = e.Error,

                // PhaseTimings intentionally NOT selected: it is neither serialized nor read on the overview
                // path and dominates the load on heavy traces.
            })
            .ToListAsync(ct);

        var eventsByProtocol = events.GroupBy(e => e.ProtocolId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var protocol in job.Protocols.Where(protocol => eventsByProtocol.ContainsKey(protocol.Id)))
        {
            foreach (var evt in eventsByProtocol[protocol.Id])
            {
                protocol.Events.Add(evt);
            }
        }

        await this.HydrateSourceScopeAsync(job, ct);

        return job;
    }

    /// <inheritdoc />
    [Obsolete("Use GetByIdWithProtocolsAsync instead.")]
    public async Task<ReviewJob?> GetByIdWithProtocolAsync(Guid id, CancellationToken ct = default)
    {
        return await this.GetByIdWithProtocolsAsync(id, ct);
    }

    /// <inheritdoc />
    public async Task SetCancelledAsync(Guid id, CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled or JobStatus.Superseded or JobStatus.Stopped
                or JobStatus.AdmissionRefused)
        {
            return;
        }

        job.Status = JobStatus.Cancelled;
        job.CompletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await this.ClearLeaseAsync(job, ct).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetSupersededAsync(Guid id, CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled or JobStatus.Superseded or JobStatus.Stopped
                or JobStatus.AdmissionRefused)
        {
            return;
        }

        job.Status = JobStatus.Superseded;
        job.CompletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await this.ClearLeaseAsync(job, ct).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SupersededReviewJobState?> TrySupersedeAsync(
        Guid id,
        JobStatus expectedStatus,
        CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status != expectedStatus)
        {
            return null;
        }

        // Read before the write: once the job is retired the row no longer says what it is to be put back to.
        var previous = new SupersededReviewJobState(
            job.Status,
            job.CompletedAt,
            job.LeaseOwner,
            job.LeaseExpiresAt,
            job.LastHeartbeatAt);

        if (!dbContext.Database.IsRelational())
        {
            job.Status = JobStatus.Superseded;
            job.CompletedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            await this.ClearLeaseAsync(job, ct).ConfigureAwait(false);
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
            return previous;
        }

        // The status the retirement depends on is carried in the statement's predicate, so of two callers that
        // both read the same job exactly one is told it retired it, and the other leaves it alone.
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && j.Status == expectedStatus)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.Superseded)
                    .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (affected == 0)
        {
            return null;
        }

        await this.ReloadTrackedAsync(id, SupersedeStatementProperties, ct).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        return previous;
    }

    /// <inheritdoc />
    public async Task<bool> TryRestoreSupersededAsync(
        Guid id,
        SupersededReviewJobState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!dbContext.Database.IsRelational())
        {
            var job = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (job is null || job.Status != JobStatus.Superseded)
            {
                return false;
            }

            job.Status = state.Status;
            job.CompletedAt = state.CompletedAt;
            RestoreLease(job, state);
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }

        // Conditional on the job still being superseded: a webhook that cancelled it in the meantime decided a
        // status of its own, and putting the old one back would bring the job to life again.
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && j.Status == JobStatus.Superseded)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, state.Status)
                    .SetProperty(j => j.CompletedAt, state.CompletedAt)
                    .SetProperty(j => j.LeaseOwner, state.LeaseOwner)
                    .SetProperty(j => j.LeaseExpiresAt, state.LeaseExpiresAt)
                    .SetProperty(j => j.LastHeartbeatAt, state.LastHeartbeatAt),
                ct)
            .ConfigureAwait(false);
        if (affected == 0)
        {
            return false;
        }

        await this.ReloadTrackedAsync(id, SupersedeStatementProperties, ct).ConfigureAwait(false);
        return true;
    }

    private static void RestoreLease(ReviewJob job, SupersededReviewJobState state)
    {
        if (state.LeaseOwner is { } owner
            && state.LeaseExpiresAt is { } expiresAt
            && state.LastHeartbeatAt is { } lastHeartbeatAt)
        {
            job.ApplyLease(owner, Math.Max(job.LeaseGeneration, 1), expiresAt, lastHeartbeatAt);
            return;
        }

        job.ClearLease();
    }

    /// <inheritdoc />
    public Task<bool> SetStoppedAsync(Guid id, CancellationToken ct = default)
    {
        return this.StopAsync(id, null, ct);
    }

    /// <inheritdoc />
    public Task<bool> SetStoppedAsync(Guid id, string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return this.StopAsync(id, reason, ct);
    }

    private async Task<bool> StopAsync(Guid id, string? reason, CancellationToken ct)
    {
        if (!dbContext.Database.IsRelational())
        {
            // The in-memory provider of the controller tests has no statement form and no second writer.
            var tracked = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (tracked is null || !ActiveJobStatuses.Contains(tracked.Status))
            {
                return false;
            }

            tracked.Status = JobStatus.Stopped;
            tracked.CompletedAt = DateTimeOffset.UtcNow;
            if (reason is not null)
            {
                tracked.ErrorMessage = reason;
            }

            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            await this.ClearLeaseAsync(tracked, ct).ConfigureAwait(false);
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
            return true;
        }

        // Only a job whose stored status is still active stops. A stop that read the job as active before another
        // worker completed or failed it leaves that outcome in place, because the statement compares the stored status
        // and not the status of a tracked instance.
        var completedAt = DateTimeOffset.UtcNow;
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && ActiveJobStatuses.Contains(j.Status))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.Stopped)
                    .SetProperty(j => j.CompletedAt, completedAt)
                    .SetProperty(j => j.ErrorMessage, j => reason ?? j.ErrorMessage)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (affected != 1)
        {
            return false;
        }

        await this.CompleteStatementTransitionAsync(id, StopStatementProperties, ct).ConfigureAwait(false);
        return true;
    }

    // After a terminal statement: the tracked instance takes the columns the statement decided, other edits pending on
    // the context are saved as the tracked write of these transitions saved them before, and the protocols that the job
    // still has open are closed.
    private async Task CompleteStatementTransitionAsync(Guid id, IReadOnlyCollection<string> statementProperties, CancellationToken ct)
    {
        await this.ReloadTrackedAsync(id, statementProperties, ct).ConfigureAwait(false);
        if (dbContext.ChangeTracker.HasChanges())
        {
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetBudgetExceededAsync(
        Guid id,
        BudgetScopeKind? scope,
        BudgetCapKind capKind,
        decimal? thresholdUsd,
        decimal? spentUsd,
        CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled or JobStatus.Superseded or JobStatus.Stopped
                or JobStatus.AdmissionRefused)
        {
            // Never overwrite a deliberate terminal decision with a late budget cut.
            return;
        }

        job.SetBudgetBlock(scope, capKind, thresholdUsd, spentUsd);
        job.Status = JobStatus.BudgetExceeded;
        job.CompletedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await this.ClearLeaseAsync(job, ct).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetBudgetHeldAsync(
        Guid id,
        BudgetScopeKind scope,
        BudgetCapKind capKind,
        decimal thresholdUsd,
        decimal spentUsd,
        CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status != JobStatus.Pending)
        {
            // A job is held only from the queued state, before it is claimed for processing.
            return;
        }

        job.SetBudgetBlock(scope, capKind, thresholdUsd, spentUsd);
        job.Status = JobStatus.BudgetHeld;
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await this.ClearLeaseAsync(job, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetAdmissionHeldAsync(Guid id, DateTimeOffset heldUntil, CancellationToken ct = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            // The in-memory provider, which nothing but the controller tests are composed with: the
            // application is configured with PostgreSQL. It has no statement form and no second writer to
            // race, so reading the job, checking its status and saving it back stands in for the conditional
            // statement below. The refusal and the hold release further down take the same path for the same
            // reason.
            var tracked = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (tracked is null || tracked.Status != JobStatus.Pending)
            {
                return;
            }

            tracked.SetAdmissionHold(heldUntil);
            tracked.Status = JobStatus.AdmissionHeld;
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            await this.ClearLeaseAsync(tracked, ct).ConfigureAwait(false);
            return;
        }

        // A job is held only from the queued state, before it is claimed for processing, and the status the
        // hold depends on is carried in the statement's predicate. Reading the row, comparing its status here
        // and saving it back would let this write land on a job another worker had already claimed, and the
        // lease clear below would then take that worker's lease away.
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && j.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.AdmissionHeld)
                    .SetProperty(j => j.HeldUntil, heldUntil)
                    .SetProperty(j => j.AdmissionRefusalReason, (string?)null)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (affected == 1)
        {
            await this.ReloadTrackedAsync(id, AdmissionHoldStatementProperties, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<bool> SetAdmissionRefusedAsync(Guid id, string reason, string? policyFingerprint, CancellationToken ct = default)
    {
        return this.RefuseAdmissionAsync(id, reason, policyFingerprint, ActiveJobStatuses, ct);
    }

    /// <inheritdoc />
    public Task<bool> SetQueuedAdmissionRefusedAsync(Guid id, string reason, CancellationToken ct = default)
    {
        return this.RefuseAdmissionAsync(id, reason, null, QueuedJobStatuses, ct);
    }

    private async Task<bool> RefuseAdmissionAsync(
        Guid id,
        string reason,
        string? policyFingerprint,
        JobStatus[] refusableStatuses,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (!dbContext.Database.IsRelational())
        {
            var tracked = await dbContext.ReviewJobs.FindAsync([id], ct);
            if (tracked is null || !refusableStatuses.Contains(tracked.Status))
            {
                return false;
            }

            tracked.SetAdmissionRefusal(reason, policyFingerprint);
            tracked.Status = JobStatus.AdmissionRefused;
            tracked.CompletedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            await this.ClearLeaseAsync(tracked, ct).ConfigureAwait(false);

            // A refusal is a terminal transition, and every terminal transition closes the protocols the job
            // still has open, so no pass is left recorded as running.
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
            return true;
        }

        // A job that already reached a terminal status keeps the outcome it reached, and the statement decides
        // that: exactly one caller sees a row change, so a re-dispatch of the same revision posts no second
        // notice.
        var affected = await dbContext.ReviewJobs
            .Where(j => j.Id == id && refusableStatuses.Contains(j.Status))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.AdmissionRefused)
                    .SetProperty(j => j.AdmissionRefusalReason, reason)
                    .SetProperty(j => j.AdmissionPolicyFingerprint, policyFingerprint)
                    .SetProperty(j => j.HeldUntil, (DateTimeOffset?)null)
                    .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow)
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (affected != 1)
        {
            return false;
        }

        await this.ReloadTrackedAsync(id, AdmissionRefusalStatementProperties, ct).ConfigureAwait(false);
        await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> ReleaseDueAdmissionHoldsAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            var due = await dbContext.ReviewJobs
                .Where(j => j.Status == JobStatus.AdmissionHeld && j.HeldUntil != null && j.HeldUntil <= now)
                .ToListAsync(ct);
            if (due.Count == 0)
            {
                return 0;
            }

            foreach (var job in due)
            {
                job.ClearAdmissionHold();
                job.Status = JobStatus.Pending;
            }

            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            return due.Count;
        }

        // The jobs this context tracks that the statement below is about to change. Read first, because once
        // the statement has run their stored status no longer says which ones it covered.
        var held = dbContext.ChangeTracker.Entries<ReviewJob>()
            .Where(entry => entry.Entity.Status == JobStatus.AdmissionHeld
                            && entry.Entity.HeldUntil is { } heldUntil
                            && heldUntil <= now)
            .ToList();

        // One conditional statement, so a job a webhook cancelled or superseded between the read and the write
        // is no longer AdmissionHeld and stays out of the update. Materialising the due jobs and saving them
        // back would write Pending over that terminal status and bring the job back to life.
        var released = await dbContext.ReviewJobs
            .Where(j => j.Status == JobStatus.AdmissionHeld && j.HeldUntil != null && j.HeldUntil <= now)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.Status, JobStatus.Pending)
                    .SetProperty(j => j.HeldUntil, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
        if (released > 0)
        {
            // Those statements went straight to the database, so the released jobs this context tracks still
            // read the status they had before. Only they are brought up to date: clearing the whole tracker
            // would drop every other entity in this context, including unsaved changes a caller sharing it
            // is holding.
            foreach (var entry in held)
            {
                await RefreshTrackedAsync(entry, HoldReleaseStatementProperties, ct).ConfigureAwait(false);
            }
        }

        return released;
    }

    /// <inheritdoc />
    public async Task<ReviewSubmissionWindow> GetSubmissionWindowAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        DateTimeOffset since,
        Guid excludeJobId,
        CancellationToken ct = default)
    {
        // Count and oldest submission in one aggregate, so the hold the caller derives from them describes the
        // same set of rows. The bound is on reviews an AI performed, so a job counts once a model call was
        // made for it: while it is processing, and afterwards whatever status it reached, because its token
        // aggregates then record the calls. A job still queued, a job refused, a job still held and a job that
        // ended before its first model call cost nothing, so none of them takes a place in the hour.
        var window = await dbContext.ReviewJobs
            .AsNoTracking()
            .Where(j => j.ClientId == clientId
                        && j.OrganizationUrl == organizationUrl
                        && j.ProjectId == projectId
                        && j.RepositoryId == repositoryId
                        && j.PullRequestId == pullRequestId
                        && j.SubmittedAt >= since
                        && j.Id != excludeJobId
                        && (j.Status == JobStatus.Processing
                            || j.TotalInputTokensAggregated > 0
                            || j.TotalOutputTokensAggregated > 0))
            .GroupBy(_ => 1)
            .Select(grouped => new ReviewSubmissionWindow(grouped.Count(), grouped.Min(j => (DateTimeOffset?)j.SubmittedAt)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return window ?? ReviewSubmissionWindow.Empty;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReviewJob>> FindActiveByProviderCoordinatesAsync(
        Guid clientId, ScmProvider provider, string scope,
        string project, string repository, int pullRequestId, CancellationToken ct = default)
    {
        if (provider != ScmProvider.AzureDevOps)
        {
            return [];
        }

        var candidates = await dbContext.ReviewJobs.AsNoTracking().Where(job => job.ClientId == clientId && job.Provider == provider &&
                                                                                job.PullRequestId == pullRequestId && ActiveJobStatuses.Contains(job.Status))
            .ToListAsync(ct);
        var matches = candidates.Where(job => string.Equals(job.OrganizationUrl.TrimEnd('/'), scope.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
                                              string.Equals(job.ProjectId, project, StringComparison.OrdinalIgnoreCase) &&
                                              string.Equals(job.RepositoryId, repository, StringComparison.OrdinalIgnoreCase)).ToList();
        await this.HydrateSourceScopesAsync(matches, ct);
        return matches;
    }

    public async Task<IReadOnlyList<ReviewJob>> GetActiveJobsForConfigAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        CancellationToken ct = default)
    {
        var jobs = await dbContext.ReviewJobs
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        ActiveJobStatuses.Contains(j.Status))
            .ToListAsync(ct);

        await this.HydrateSourceScopesAsync(jobs, ct);
        return jobs;
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetCompletedJobWithFileResultsAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs
            .Include(j => j.FileReviewResults)
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        j.IterationId == iterationId &&
                        j.Status == JobStatus.Completed)
            .OrderByDescending(j => j.CompletedAt)
            .FirstOrDefaultAsync(ct);

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetCompletedJobWithFileResultsByStoredRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string storedRevisionKey,
        CancellationToken ct = default)
    {
        var matchingJobs = await dbContext.ReviewJobs
            .Include(j => j.FileReviewResults)
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        j.Status == JobStatus.Completed)
            .OrderByDescending(j => j.CompletedAt)
            .ToListAsync(ct);

        var job = matchingJobs.FirstOrDefault(j => string.Equals(
            ReviewRevisionKeys.GetStoredKey(j.ReviewRevisionReference, j.IterationId),
            storedRevisionKey,
            StringComparison.Ordinal));

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetLatestReusableTerminalJobAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid excludeJobId,
        string currentRevisionKey,
        CancellationToken ct = default)
    {
        var candidateJobs = await dbContext.ReviewJobs
            .Include(j => j.FileReviewResults)
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        j.Id != excludeJobId &&
                        (j.Status == JobStatus.Completed ||
                         j.Status == JobStatus.Failed ||
                         j.Status == JobStatus.Cancelled ||
                         j.Status == JobStatus.Superseded))
            .ToListAsync(ct);

        var job = ReviewBaselineSelection.SelectReusableBaseline(candidateJobs, currentRevisionKey);

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task<EngagedReviewRevision?> GetLatestEngagedRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct = default)
    {
        // Only the revision columns are read. This runs on the crawl hot path for every pull request of every
        // client that reviews only the first increment, and materializing the entity would deserialize each past
        // review's whole finding payload from the jsonb result column to compare one string.
        var latest = await dbContext.ReviewJobs
            .AsNoTracking()
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        j.Status != JobStatus.BudgetHeld &&
                        j.Status != JobStatus.BudgetExceeded &&
                        j.Status != JobStatus.Stopped)
            .OrderByDescending(j => j.SubmittedAt)
            .ThenByDescending(j => j.IterationId)
            .Select(j => new
            {
                j.RevisionHeadSha,
                j.RevisionBaseSha,
                j.RevisionStartSha,
                j.ProviderRevisionId,
                j.ReviewPatchIdentity,
                j.IterationId,
            })
            .FirstOrDefaultAsync(ct);

        if (latest is null)
        {
            return null;
        }

        // Mirrors ReviewJob.ReviewRevisionReference: a revision without both shas was never recorded, and the
        // iteration id carries the whole identity.
        var revision = string.IsNullOrWhiteSpace(latest.RevisionHeadSha)
                       || string.IsNullOrWhiteSpace(latest.RevisionBaseSha)
            ? null
            : new ReviewRevision(
                latest.RevisionHeadSha,
                latest.RevisionBaseSha,
                latest.RevisionStartSha,
                latest.ProviderRevisionId,
                latest.ReviewPatchIdentity);

        return new EngagedReviewRevision(
            ReviewRevisionKeys.GetStoredKey(revision, latest.IterationId),
            revision,
            latest.IterationId);
    }

    /// <inheritdoc />
    public async Task<RefusedReviewAdmission?> GetLatestRefusedAdmissionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct = default)
    {
        // Only the revision columns and the recorded bounds are read, for the same reason the engaged-revision
        // query reads only those: this runs on the crawl hot path, and materializing the entity would
        // deserialize each past review's whole finding payload to compare two strings.
        var latest = await dbContext.ReviewJobs
            .AsNoTracking()
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        j.Status == JobStatus.AdmissionRefused)
            .OrderByDescending(j => j.SubmittedAt)
            .ThenByDescending(j => j.IterationId)
            .Select(j => new
            {
                j.RevisionHeadSha,
                j.RevisionBaseSha,
                j.RevisionStartSha,
                j.ProviderRevisionId,
                j.ReviewPatchIdentity,
                j.IterationId,
                j.AdmissionPolicyFingerprint,
            })
            .FirstOrDefaultAsync(ct);

        if (latest is null)
        {
            return null;
        }

        // Mirrors ReviewJob.ReviewRevisionReference: a revision without both shas was never recorded, and the
        // iteration id carries the whole identity.
        var revision = string.IsNullOrWhiteSpace(latest.RevisionHeadSha)
                       || string.IsNullOrWhiteSpace(latest.RevisionBaseSha)
            ? null
            : new ReviewRevision(
                latest.RevisionHeadSha,
                latest.RevisionBaseSha,
                latest.RevisionStartSha,
                latest.ProviderRevisionId,
                latest.ReviewPatchIdentity);

        return new RefusedReviewAdmission(
            ReviewRevisionKeys.GetStoredKey(revision, latest.IterationId),
            latest.AdmissionPolicyFingerprint);
    }

    /// <inheritdoc />
    public async Task<ReviewJob?> GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string storedRevisionKey,
        CancellationToken ct = default)
    {
        var matchingJobs = await dbContext.ReviewJobs
            .Include(j => j.FileReviewResults)
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId &&
                        (j.Status == JobStatus.Completed ||
                         j.Status == JobStatus.Failed ||
                         j.Status == JobStatus.Cancelled ||
                         j.Status == JobStatus.Superseded ||
                         // A stopped job's finished files are paid for and still valid for this revision.
                         // Excluding it stranded that work: restart refuses a stopped job, so the only way
                         // back was a fresh push, which re-reviews everything from the beginning.
                         j.Status == JobStatus.Stopped))
            .ToListAsync(ct);

        var job = matchingJobs
            .Where(j => string.Equals(
                ReviewRevisionKeys.GetStoredKey(j.ReviewRevisionReference, j.IterationId),
                storedRevisionKey,
                StringComparison.Ordinal))
            .OrderByDescending(ReviewBaselineSelection.CountUsableReviewedResults)
            .ThenByDescending(j => j.CompletedAt)
            .FirstOrDefault();

        if (job is not null)
        {
            await this.HydrateSourceScopeAsync(job, ct);
        }

        return job;
    }

    /// <inheritdoc />
    public async Task UpdateAiConfigAsync(
        Guid id,
        Guid? connectionId,
        string? model,
        CancellationToken ct = default,
        float? reviewTemperature = null)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null)
        {
            return;
        }

        job.SetAiConfig(connectionId, model, reviewTemperature);
        await dbContext.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task UpdatePrContextAsync(
        Guid id,
        string? prTitle,
        string? prRepositoryName,
        string? prSourceBranch,
        string? prTargetBranch,
        CancellationToken ct = default)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null)
        {
            return;
        }

        job.SetPrContext(prTitle, prRepositoryName, prSourceBranch, prTargetBranch);
        await dbContext.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task UpdatePullRequestAuthorAsync(
        Guid id,
        PullRequestAuthor author,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(author);

        var job = await dbContext.ReviewJobs.FindAsync([id], ct).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        job.SetPullRequestAuthor(author);
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FindRecordedRepositoryIdAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryName,
        int pullRequestId,
        CancellationToken ct = default)
    {
        var candidates = await dbContext.ReviewJobs
            .AsNoTracking()
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.PullRequestId == pullRequestId)
            .Select(j => new { j.RepositoryId, j.PrRepositoryName })
            .Distinct()
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return null;
        }

        // A pull request number is unique per repository on GitLab and Forgejo, so two repositories in
        // one project can both have a number 2. The name recorded with the job settles which is meant.
        var named = candidates
            .Where(candidate => string.Equals(
                candidate.PrRepositoryName,
                repositoryName,
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        var pool = named.Count > 0 ? named : candidates;
        var identities = pool
            .Select(candidate => candidate.RepositoryId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Older jobs carry no repository name. Where those are all that is left and they disagree, the
        // question cannot be answered from history, and saying nothing lets discovery try instead.
        return identities.Count == 1 ? identities[0] : null;
    }

    public async Task<IReadOnlyList<ReviewJob>> GetByPrAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var jobs = await dbContext.ReviewJobs
            .Include(j => j.Protocols.OrderByDescending(p => p.AttemptNumber))
            .ThenInclude(p => p.Events.OrderBy(e => e.OccurredAt))
            .Where(j => j.ClientId == clientId &&
                        j.OrganizationUrl == organizationUrl &&
                        j.ProjectId == projectId &&
                        j.RepositoryId == repositoryId &&
                        j.PullRequestId == pullRequestId)
            .OrderByDescending(j => j.SubmittedAt)
            .Skip(skip)
            .Take(pageSize)
            .ToListAsync(ct);

        await this.HydrateSourceScopesAsync(jobs, ct);
        return jobs;
    }

    private void HydrateSourceScope(ReviewJob job)
    {
        this.HydrateSourceScopes([job]);
    }

    private async Task PersistJobSourceScopeAsync(ReviewJob job, CancellationToken ct)
    {
        if (job.ProCursorSourceScopeMode != ProCursorSourceScopeMode.SelectedSources)
        {
            return;
        }

        foreach (var sourceId in job.ProCursorSourceIds)
        {
            await dbContext.ReviewJobProCursorSourceScopes.AddAsync(
                new ReviewJobProCursorSourceScopeRecord
                {
                    ReviewJobId = job.Id,
                    ProCursorSourceId = sourceId,
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                ct);
        }
    }

    /// <summary>
    ///     Clears the lease columns of a job that has reached a terminal state, leaving the generation so a
    ///     holder that comes back stays recognisably stale. Written as a statement rather than through the
    ///     change tracker: the claim stamps these columns with a statement of its own, so a context that
    ///     loaded the job beforehand holds a snapshot in which they are still empty, and clearing them in
    ///     memory would look like no change at all.
    /// </summary>
    // A conditional statement writes straight to the database, so a copy this context happens to be tracking
    // still holds the status the row had before it ran, and callers hand exactly that instance on.
    private async Task ReloadTrackedAsync(Guid id, IReadOnlyCollection<string> statementProperties, CancellationToken ct)
    {
        var tracked = dbContext.ChangeTracker.Entries<ReviewJob>()
            .FirstOrDefault(entry => entry.Entity.Id == id);
        if (tracked is not null)
        {
            await RefreshTrackedAsync(tracked, statementProperties, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Brings one tracked job up to date with the row a conditional statement has just changed.
    /// </summary>
    /// <remarks>
    ///     A plain reload overwrites every property with the stored value, including edits a caller sharing
    ///     this context has made and not saved yet, and those edits are then lost without an error. So an
    ///     entry carrying edits keeps its own pending values, except for the columns the statement decided:
    ///     those are taken from the row whatever the entry holds for them, because an edit left in place is
    ///     written back by the next save and undoes the transition.
    /// </remarks>
    private static async Task RefreshTrackedAsync(
        EntityEntry<ReviewJob> entry,
        IReadOnlyCollection<string> statementProperties,
        CancellationToken ct)
    {
        if (entry.State == EntityState.Unchanged)
        {
            await entry.ReloadAsync(ct).ConfigureAwait(false);
            return;
        }

        if (entry.State != EntityState.Modified)
        {
            // An added or deleted entry has no stored row this statement could have changed.
            return;
        }

        var stored = await entry.GetDatabaseValuesAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            // The row is gone, so nothing this entry holds describes it any more.
            entry.State = EntityState.Detached;
            return;
        }

        var refreshed = entry.Properties
            .Where(property => !property.Metadata.IsPrimaryKey()
                               && (!property.IsModified || statementProperties.Contains(property.Metadata.Name)))
            .ToList();
        foreach (var property in refreshed)
        {
            property.CurrentValue = stored[property.Metadata];
        }

        entry.OriginalValues.SetValues(stored);
    }

    private async Task ClearLeaseAsync(ReviewJob job, CancellationToken ct)
    {
        job.ClearLease();

        if (!dbContext.Database.IsRelational())
        {
            // The in-memory provider has no statement form. It also has no second writer to race, so the
            // tracked write above already says everything there is to say.
            await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        await dbContext.ReviewJobs
            .Where(j => j.Id == job.Id)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(j => j.LeaseOwner, (string?)null)
                    .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(j => j.LastHeartbeatAt, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     The status transition without a conditional statement, for the in-memory provider the controller
    ///     tests run on. Nothing in production takes this path: PostgreSQL is the only provider the
    ///     application is configured with, and only the statement form above makes the claim atomic.
    /// </summary>
    private async Task<bool> TryTransitionInMemoryAsync(Guid id, JobStatus from, JobStatus to, CancellationToken ct)
    {
        var job = await dbContext.ReviewJobs.FindAsync([id], ct);
        if (job is null || job.Status != from)
        {
            return false;
        }

        if (from == JobStatus.Processing && to == JobStatus.Pending)
        {
            if (job.PublishingStartedAt is not null)
            {
                // Never while comments are going out, exactly as the relational statement refuses.
                return false;
            }

            job.ClearLease();
        }

        job.Status = to;
        if (to == JobStatus.Processing)
        {
            job.ProcessingStartedAt = DateTimeOffset.UtcNow;
        }

        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);

        if (from == JobStatus.Processing && to == JobStatus.Pending)
        {
            await this.CloseOpenProtocolsAsync(id).ConfigureAwait(false);
        }

        return true;
    }

    private async Task AcquireReviewJobLockAsync(ReviewJob job, CancellationToken ct)
    {
        var lockRepositoryId = GetRepositoryIdentityKey(job, job.RepositoryId, job.ProjectId);
        var lockKey = $"{job.ClientId:D}\n{job.OrganizationUrl}\n{job.ProjectId}\n{lockRepositoryId}\n{job.PullRequestId}";
        await PostgresAdvisoryLocks.AcquireHashTextTransactionAsync(dbContext, lockKey, ct);
    }

    private bool RepositoryMatches(ReviewJob job, string repositoryId, string projectId)
    {
        return string.Equals(
            GetRepositoryIdentityKey(job, job.RepositoryId, projectId),
            GetRepositoryIdentityKey(job, repositoryId, projectId),
            StringComparison.OrdinalIgnoreCase);
    }

    private string GetRepositoryIdentityKey(ReviewJob job, string repositoryId, string projectId) =>
        (this._sourcePolicies.TryGetValue(job.Provider, out var policy) ? policy : new UnregisteredReviewSourcePolicy(job.Provider)).GetRepositoryIdentityKey(
            repositoryId, job.RepositoryId, projectId, job.RepositoryProjectPath, job.RepositoryOwnerOrNamespace);

    private async Task HydrateSourceScopeAsync(ReviewJob job, CancellationToken ct)
    {
        await this.HydrateSourceScopesAsync([job], ct);
    }

    private void HydrateSourceScopes(IReadOnlyList<ReviewJob> jobs)
    {
        if (jobs.Count == 0)
        {
            return;
        }

        var sourceIdsByJob = dbContext.ReviewJobProCursorSourceScopes
            .Where(scope => jobs.Select(job => job.Id).Contains(scope.ReviewJobId))
            .OrderBy(scope => scope.CreatedAt)
            .AsNoTracking()
            .AsEnumerable()
            .GroupBy(scope => scope.ReviewJobId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<Guid>)group.Select(scope => scope.ProCursorSourceId).ToList().AsReadOnly());

        foreach (var job in jobs)
        {
            job.SetProCursorSourceScope(
                job.ProCursorSourceScopeMode,
                sourceIdsByJob.TryGetValue(job.Id, out var sourceIds) ? sourceIds : []);
        }
    }

    private async Task HydrateSourceScopesAsync(IReadOnlyList<ReviewJob> jobs, CancellationToken ct)
    {
        if (jobs.Count == 0)
        {
            return;
        }

        var jobIds = jobs.Select(job => job.Id).ToArray();
        var sourceIdsByJob = await dbContext.ReviewJobProCursorSourceScopes
            .Where(scope => jobIds.Contains(scope.ReviewJobId))
            .OrderBy(scope => scope.CreatedAt)
            .AsNoTracking()
            .ToListAsync(ct);

        var groupedSourceIds = sourceIdsByJob
            .GroupBy(scope => scope.ReviewJobId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<Guid>)group.Select(scope => scope.ProCursorSourceId).ToList().AsReadOnly());

        foreach (var job in jobs)
        {
            job.SetProCursorSourceScope(
                job.ProCursorSourceScopeMode,
                groupedSourceIds.TryGetValue(job.Id, out var sourceIds) ? sourceIds : []);
        }
    }

    /// <summary>
    ///     Closes any still-open <see cref="ReviewJobProtocol" /> rows for the job (a maintenance/reconcile
    ///     operation), stamping <c>CompletedAt</c> and marking them <c>"Abandoned"</c>. Invoked whenever a job
    ///     leaves <see cref="JobStatus.Processing" /> — to <see cref="JobStatus.Pending" /> on recovery reset,
    ///     or to a terminal state — so abandoned in-flight passes never dangle. Queries
    ///     <see cref="MeisterProPRDbContext.ReviewJobProtocols" /> directly (rather than through the
    ///     <c>ReviewJob</c> aggregate) because this is a bulk set-based update over the aggregate child that must
    ///     bypass the change tracker to close rows committed by the factory-based recorder context.
    /// </summary>
    private async Task CloseOpenProtocolsAsync(Guid jobId)
    {
        // Best-effort cleanup: invoked after the job's own state change has already committed, from
        // cancel/shutdown and recovery paths. It must (a) run to completion even when the ambient
        // token is already cancelled — hence CancellationToken.None — and (b) never throw, so a
        // reconcile failure cannot abort the state transition or the startup-recovery loop. Any rows
        // missed here are closed by the next terminal or reset pass.
        try
        {
            var closed = await dbContext.ReviewJobProtocols
                .Where(p => p.JobId == jobId && p.CompletedAt == null)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(p => p.CompletedAt, DateTimeOffset.UtcNow)
                        .SetProperty(p => p.Outcome, "Abandoned"),
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (closed > 0)
            {
                this.LogClosedOrphanedProtocols(closed, jobId);
            }
        }
        catch (Exception exception)
        {
            this.LogCloseOrphanedProtocolsFailed(exception, jobId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closed {Count} orphaned protocol(s) for job {JobId}.")]
    private partial void LogClosedOrphanedProtocols(int count, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to close orphaned protocols for job {JobId}; the next terminal or reset pass will retry.")]
    private partial void LogCloseOrphanedProtocolsFailed(Exception exception, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Could not read review job {JobId} after its completion was committed; the job stays completed and its author is not added to the monthly rollup.")]
    private partial void LogCompletedJobUnreadable(Exception exception, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to record the author of job {JobId} in the monthly rollup; the job completed and the "
                  + "month may undercount this author.")]
    private partial void LogAuthorActivityNotRecorded(Exception exception, Guid jobId);
}
