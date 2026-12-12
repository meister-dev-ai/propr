// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>
///     Reads the latest review job per client, provider, host, repository and pull request from the review jobs. A job
///     records the host of its pull request in <c>host_base_url</c>; jobs that ProPR created before that column existed
///     have no host and are grouped by the remaining keys.
/// </summary>
public sealed class PullRequestReviewLookup(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestReviewLookup
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestLatestReview>> GetLatestAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<string> repositoryIds,
        CancellationToken ct)
    {
        if (clientIds.Count == 0 || repositoryIds.Count == 0)
        {
            return [];
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var clients = clientIds.ToList();
        var repositories = repositoryIds.ToList();
        return await db.ReviewJobs.AsNoTracking()
            .Where(job => clients.Contains(job.ClientId) && repositories.Contains(job.RepositoryId))
            .GroupBy(job => new { job.ClientId, job.Provider, job.HostBaseUrl, job.RepositoryId, job.PullRequestId })
            .Select(group => group
                .OrderByDescending(job => job.SubmittedAt)
                .Select(job => new PullRequestLatestReview(
                    job.ClientId, job.Provider, job.HostBaseUrl, job.RepositoryId, job.PullRequestId, job.Id, job.Status, job.SubmittedAt,
                    job.RevisionHeadSha))
                .First())
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestLatestReview>> GetActiveAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<string> repositoryIds,
        CancellationToken ct)
    {
        if (clientIds.Count == 0 || repositoryIds.Count == 0)
        {
            return [];
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var clients = clientIds.ToList();
        // The repositories compare as PullRequestReviewMatch compares them, which decides which of the jobs belong to a
        // pull request: trimmed of spaces and in lower case. The scope coordinate locates a job that recorded no host, and
        // the scope and project coordinates tell repositories of the same name apart.
        var repositories = repositoryIds.Select(PullRequestReviewMatch.RepositoryKey).Distinct().ToList();
        var active = PullRequestReviewActivity.ActiveStatuses.ToList();
        return await db.ReviewJobs.AsNoTracking()
            .Where(job => clients.Contains(job.ClientId) && repositories.Contains(job.RepositoryId.Trim(' ').ToLower()) && active.Contains(job.Status))
            .Select(job => new PullRequestLatestReview(
                job.ClientId, job.Provider, job.HostBaseUrl, job.RepositoryId, job.PullRequestId, job.Id, job.Status, job.SubmittedAt,
                job.RevisionHeadSha, job.OrganizationUrl, job.ProjectId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestLatestReview>> GetJobsAsync(
        Guid clientId,
        string repositoryId,
        int pullRequestNumber,
        IReadOnlyCollection<JobStatus> statuses,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        ArgumentNullException.ThrowIfNull(statuses);
        if (statuses.Count == 0)
        {
            return [];
        }

        var repository = PullRequestReviewMatch.RepositoryKey(repositoryId);
        var wanted = statuses.ToList();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.ReviewJobs.AsNoTracking()
            .Where(job => job.ClientId == clientId && job.PullRequestId == pullRequestNumber && job.RepositoryId.Trim(' ').ToLower() == repository &&
                          wanted.Contains(job.Status))
            .Select(job => new PullRequestLatestReview(
                job.ClientId, job.Provider, job.HostBaseUrl, job.RepositoryId, job.PullRequestId, job.Id, job.Status, job.SubmittedAt,
                job.RevisionHeadSha, job.OrganizationUrl, job.ProjectId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
