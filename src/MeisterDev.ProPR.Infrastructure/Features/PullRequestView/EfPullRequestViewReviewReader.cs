// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Data;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>
///     Reads the review jobs and thread passes of a pull request by its identity from PostgreSQL. The totals over every
///     job and every pass are computed in the database, and only the jobs of the requested page are read with their
///     summaries. The summaries count the findings in the database, so the stored results are neither transferred nor
///     deserialized. Whether a job or a pass has a protocol is read in the same query as its summary.
/// </summary>
public sealed class EfPullRequestViewReviewReader(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestViewReviewReader, IReviewJobCoordinateReader
{
    // A comparison with an earlier review uses one of the newest reviews, so the read of the reviewed head commits stops
    // after this number of completed jobs.
    private const int ReviewedHeadLimit = 100;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestViewJobReference>> GetLatestJobsAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (clientIds.Count == 0)
        {
            return [];
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await Matching(db.ReviewJobs.AsNoTracking(), clientIds.ToList(), identity)
            .GroupBy(job => job.ClientId)
            .Select(group => group
                .OrderByDescending(job => job.SubmittedAt)
                .ThenBy(job => job.Id)
                .Select(job => new PullRequestViewJobReference(
                    job.ClientId,
                    job.Id,
                    job.Status,
                    job.SubmittedAt,
                    job.RevisionHeadSha,
                    job.OrganizationUrl,
                    job.ProjectId,
                    job.RepositoryId,
                    job.PrTitle,
                    job.PrSourceBranch,
                    job.PrTargetBranch,
                    job.PrRepositoryName,
                    job.PrAuthorLogin,
                    job.PrAuthorDisplayName))
                .First())
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PullRequestLegacyJob?> FindLegacyJobAsync(
        Guid clientId,
        string? providerScopePath,
        string? providerProjectKey,
        string repositoryId,
        int pullRequestNumber,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        var repository = repositoryId.Trim().ToLowerInvariant();
        var scope = providerScopePath?.Trim().TrimEnd('/').ToLowerInvariant();
        var project = providerProjectKey?.Trim().ToLowerInvariant();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.ReviewJobs.AsNoTracking()
            .Where(job => job.ClientId == clientId && job.PullRequestId == pullRequestNumber && job.RepositoryId.ToLower() == repository);
        if (scope is not null)
        {
            query = query.Where(job => job.OrganizationUrl.ToLower() == scope || job.OrganizationUrl.ToLower() == scope + "/");
        }

        if (project is not null)
        {
            query = query.Where(job => job.ProjectId.ToLower() == project);
        }

        return await query
            .OrderByDescending(job => job.SubmittedAt)
            .ThenBy(job => job.Id)
            .Select(job => new PullRequestLegacyJob(job.Provider, job.HostBaseUrl, job.OrganizationUrl, job.RepositoryId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PullRequestViewJobPage> ReadJobsAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        int skip,
        int take,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (clientIds.Count == 0)
        {
            return new PullRequestViewJobPage([], PullRequestViewJobTotals.None);
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        // A running review records its tokens and its breakdown while the reads run. The job list, the token totals, the
        // breakdown and the page are read in one repeatable-read transaction, so all of them see the same snapshot and
        // one answer does not combine the tokens of one moment with the breakdown of another.
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var ordered = await Matching(db.ReviewJobs.AsNoTracking(), clientIds.ToList(), identity)
            .OrderByDescending(job => job.SubmittedAt)
            .ThenBy(job => job.Id)
            .Select(job => job.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (ordered.Count == 0)
        {
            return new PullRequestViewJobPage([], PullRequestViewJobTotals.None);
        }

        var all = ordered.ToArray();
        var totals = await ReadTotalsAsync(db, all, ct).ConfigureAwait(false);
        var pageIds = ordered.Skip(Math.Max(0, skip)).Take(Math.Max(0, take)).ToArray();
        var page = pageIds.Length == 0 ? [] : await ReadSummariesAsync(db, pageIds, ct).ConfigureAwait(false);
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return new PullRequestViewJobPage(page, totals);
    }

    /// <inheritdoc />
    public async Task<PullRequestViewThreadPassPage> ReadThreadPassesAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (clientIds.Count == 0)
        {
            return PullRequestViewThreadPassPage.None;
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        // A thread pass records its tokens and its cost while the reads run, and a new pass can start. The count, the
        // cost and the newest passes are read in one repeatable-read transaction, so the totals cover the same passes
        // and the same spend as the list.
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var matching = MatchingPasses(db.ThreadPassJobs.AsNoTracking(), clientIds.ToList(), identity);
        var perClient = await matching
            .GroupBy(pass => pass.ClientId)
            .Select(group => new
            {
                ClientId = group.Key,
                Count = group.Count(),
                Cost = group.Sum(pass => pass.TotalEstimatedCostUsd),
                Priced = group.Count(pass => pass.TotalEstimatedCostUsd != null),
                Approximate = group.Count(pass => pass.CostIsApproximate),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (perClient.Count == 0)
        {
            return PullRequestViewThreadPassPage.None;
        }

        var newest = await matching
            .OrderByDescending(pass => pass.CreatedAt)
            .ThenBy(pass => pass.Id)
            .Take(Math.Max(1, limit))
            .Select(pass => new PullRequestViewThreadPass(
                pass.ClientId,
                new PrThreadPassSummaryDto(
                    pass.Id, pass.Status, pass.CreatedAt, pass.CompletedAt, pass.HandledThreads.Count,
                    pass.TotalInputTokens, pass.TotalOutputTokens, pass.TotalEstimatedCostUsd, pass.CostIsApproximate,
                    pass.ErrorMessage, pass.BudgetBlockScope, pass.BudgetBlockCapKind, pass.BudgetBlockThresholdUsd, pass.BudgetBlockSpentUsd),
                db.ReviewJobProtocols.Any(protocol => protocol.ThreadPassJobId == pass.Id)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        await snapshot.CommitAsync(ct).ConfigureAwait(false);

        // The cost is null when no pass recorded priced spend, as for the thread passes of the PR review summary.
        return new PullRequestViewThreadPassPage(
            newest,
            perClient.Sum(client => client.Count),
            perClient.Any(client => client.Priced > 0) ? perClient.Sum(client => client.Cost ?? 0m) : null,
            perClient.Any(client => client.Approximate > 0),
            perClient.Select(client => client.ClientId).ToList());
    }

    /// <inheritdoc />
    public async Task<PullRequestViewContributionSamples> ReadContributionPayloadsAsync(
        Guid clientId,
        PullRequestIdentity identity,
        int jobLimit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        // One job more than the limit tells whether the client has jobs that the samples leave out.
        var limit = Math.Max(1, jobLimit);
        var jobIds = await Matching(db.ReviewJobs.AsNoTracking(), [clientId], identity)
            .OrderByDescending(job => job.SubmittedAt)
            .ThenBy(job => job.Id)
            .Take(limit + 1)
            .Select(job => job.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (jobIds.Count == 0)
        {
            return PullRequestViewContributionSamples.None;
        }

        var jobsLeftOut = jobIds.Count > limit;
        if (jobsLeftOut)
        {
            jobIds.RemoveAt(jobIds.Count - 1);
        }

        var samples = await (
                from job in db.ReviewJobs.AsNoTracking()
                where jobIds.Contains(job.Id)
                from protocol in job.Protocols
                from ev in protocol.Events
                where ev.Name == ReviewProtocolEventNames.MemoryReconsiderationCompleted && ev.InputTextSample != null
                orderby protocol.AttemptNumber descending, protocol.Id, ev.OccurredAt
                select new { JobId = job.Id, Sample = ev.InputTextSample! })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var order = jobIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        return new PullRequestViewContributionSamples(samples.OrderBy(sample => order[sample.JobId]).Select(sample => sample.Sample).ToList(), jobsLeftOut);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ReadReviewedHeadsAsync(
        Guid clientId,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var heads = await Matching(db.ReviewJobs.AsNoTracking(), [clientId], identity)
            .Where(job => job.Status == JobStatus.Completed && job.RevisionHeadSha != null)
            .OrderByDescending(job => job.SubmittedAt)
            .ThenBy(job => job.Id)
            .Select(job => job.RevisionHeadSha!)
            .Take(ReviewedHeadLimit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return heads.Select(head => head.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc />
    public async Task<PullRequestReviewActivity> ReadReviewActivityAsync(
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestRepositoryScope? scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var active = PullRequestReviewActivity.ActiveStatuses.ToList();
        var repository = PullRequestReviewMatch.RepositoryKey(identity.RepositoryId);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        // The query reads the unfinished jobs of the repository and number in the client, and PullRequestReviewMatch
        // decides which of them belong to the pull request, the same way the stop of its reviews selects them.
        var candidates = await db.ReviewJobs.AsNoTracking()
            .Where(job => job.ClientId == clientId && job.Provider == identity.Provider && job.PullRequestId == identity.Number &&
                          job.RepositoryId.Trim(' ').ToLower() == repository && active.Contains(job.Status))
            .Select(job => new PullRequestLatestReview(
                job.ClientId, job.Provider, job.HostBaseUrl, job.RepositoryId, job.PullRequestId, job.Id, job.Status, job.SubmittedAt,
                job.RevisionHeadSha, job.OrganizationUrl, job.ProjectId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return PullRequestReviewActivity.From(
            candidates
                .Where(job => PullRequestReviewMatch.IsJobOf(
                    job, clientId, identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number, scope))
                .Select(job => job.Status));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PrCoordinates>> ReadJobCoordinatesAsync(
        Guid clientId,
        ScmProvider provider,
        string hostBaseUrl,
        string repositoryId,
        int pullRequestNumber,
        CancellationToken ct) =>
        this.ReadJobCoordinatesAsync(clientId, new PullRequestIdentity(provider, hostBaseUrl, repositoryId, pullRequestNumber), ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrCoordinates>> ReadJobCoordinatesAsync(
        Guid clientId,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await Matching(db.ReviewJobs.AsNoTracking(), [clientId], identity)
            .Select(job => new { job.OrganizationUrl, job.ProjectId, job.RepositoryId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.Select(row => new PrCoordinates(row.OrganizationUrl, row.ProjectId, row.RepositoryId)).ToList();
    }

    /// <inheritdoc />
    public async Task<PrReviewWatermark?> ReadWatermarkAsync(
        Guid clientId,
        IReadOnlyCollection<PrCoordinates> coordinates,
        int pullRequestNumber,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        if (coordinates.Count == 0)
        {
            return null;
        }

        // The scans of the client for the number and the repositories are few, so the exact comparison of the
        // coordinates runs on the rows read.
        var repositories = coordinates.Select(coordinate => coordinate.RepositoryId).Distinct().ToList();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var scans = await db.ReviewPrScans.AsNoTracking()
            .Where(scan => scan.ClientId == clientId && scan.PullRequestId == pullRequestNumber && repositories.Contains(scan.RepositoryId))
            .Select(scan => new
            {
                scan.OrganizationUrl,
                scan.ProjectId,
                scan.RepositoryId,
                scan.UpdatedAt,
                Watermark = new PrReviewWatermark(scan.PendingReviewRevisionKey, scan.LastProcessedCommitId, scan.PendingReviewDetectedAt),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return scans
            .Where(scan => coordinates.Contains(new PrCoordinates(scan.OrganizationUrl, scan.ProjectId, scan.RepositoryId)))
            .OrderByDescending(scan => scan.UpdatedAt)
            .Select(scan => scan.Watermark)
            .FirstOrDefault();
    }

    // A job matches when the provider family and the number agree and the repository agrees without case. A job with a
    // host matches when the host agrees without case and without a trailing slash. A job that ProPR created before it
    // recorded the host matches when its scope coordinate lies on the host: every provider family stores an absolute
    // address there, the organization address for Azure DevOps and the address of the host for the others.
    private static IQueryable<ReviewJob> Matching(IQueryable<ReviewJob> jobs, List<Guid> clientIds, PullRequestIdentity identity)
    {
        var host = identity.HostKey;
        var hostPath = host + "/";
        var repository = identity.RepositoryKey;
        return jobs.Where(job => clientIds.Contains(job.ClientId) && job.Provider == identity.Provider && job.PullRequestId == identity.Number &&
                                 job.RepositoryId.ToLower() == repository &&
                                 (job.HostBaseUrl != null
                                     ? job.HostBaseUrl.ToLower() == host || job.HostBaseUrl.ToLower() == hostPath
                                     : job.OrganizationUrl.ToLower() == host || job.OrganizationUrl.ToLower().StartsWith(hostPath)));
    }

    // The same rule as for review jobs.
    private static IQueryable<ThreadPassJob> MatchingPasses(IQueryable<ThreadPassJob> passes, List<Guid> clientIds, PullRequestIdentity identity)
    {
        var host = identity.HostKey;
        var hostPath = host + "/";
        var repository = identity.RepositoryKey;
        return passes.Where(pass => clientIds.Contains(pass.ClientId) && pass.Provider == identity.Provider && pass.PullRequestId == identity.Number &&
                                    pass.RepositoryId.ToLower() == repository &&
                                    (pass.HostBaseUrl != null
                                        ? pass.HostBaseUrl.ToLower() == host || pass.HostBaseUrl.ToLower() == hostPath
                                        : pass.OrganizationUrl.ToLower() == host || pass.OrganizationUrl.ToLower().StartsWith(hostPath)));
    }

    // The token totals of every job and the merged breakdown, computed in PostgreSQL. Entries merge by connection
    // category, model and logical model, so an entry of one logical model never carries the label of another, and usage
    // of a model without a logical model stays apart from usage through one. A breakdown entry of another shape than the
    // one ProPR writes is left out, and so is an entry with a number that its field cannot hold: a category that is not
    // an integer, a token count that is not an integer of the bigint range, or a cost outside the range of a .NET decimal.
    // A number field of another type counts as zero. A stored breakdown that does not deserialize fails neither the
    // totals nor the response. PostgreSQL does not evaluate the conditions of a WHERE clause in a fixed order, so each
    // cast of a number field sits in a CASE behind the check of its JSON type.
    private static async Task<PullRequestViewJobTotals> ReadTotalsAsync(MeisterProPRDbContext db, Guid[] jobIds, CancellationToken ct)
    {
        var clients = await db.Database.SqlQuery<ClientTotalsRow>(
            $"""
             SELECT j.client_id AS "ClientId", COUNT(*)::integer AS "Count",
                    COALESCE(SUM(COALESCE(j.total_input_tokens_aggregated,
                        (SELECT SUM(p.total_input_tokens)::bigint FROM review_job_protocols p WHERE p.job_id = j.id), 0)), 0)::bigint AS "TotalInputTokens",
                    COALESCE(SUM(COALESCE(j.total_output_tokens_aggregated,
                        (SELECT SUM(p.total_output_tokens)::bigint FROM review_job_protocols p WHERE p.job_id = j.id), 0)), 0)::bigint AS "TotalOutputTokens"
             FROM review_jobs j
             WHERE j.id = ANY({jobIds}::uuid[])
             GROUP BY j.client_id
             """).ToListAsync(ct).ConfigureAwait(false);

        // Every row carries the same two flags of the jobs whose usable entries cover other input or output tokens than
        // the job recorded. BreakdownInconsistent is set when any job differs, by the rule of
        // PrReviewRollup.BreakdownAddsUp, so the differences of two jobs do not cancel out. UsageMissingFromBreakdown is
        // set when a job that recorded tokens differs, by the rule of PrReviewRollup.MissesUsage: such a job has spend
        // outside the breakdown, so a cost computed from the breakdown is incomplete. A job without tokens counts as
        // complete. The covered tokens are summed once per job and then joined to the recorded tokens of each job.
        var entries = await db.Database.SqlQuery<BreakdownRow>(
            $"""
             WITH usable AS (
                 SELECT j.id AS job_id, e, category.value AS category
                 FROM review_jobs j
                 CROSS JOIN LATERAL jsonb_array_elements(
                     CASE WHEN jsonb_typeof(j.token_breakdown) = 'array' THEN j.token_breakdown ELSE '[]'::jsonb END) AS e
                 CROSS JOIN LATERAL (
                     SELECT CASE WHEN jsonb_typeof(e -> 'ConnectionCategory') = 'number'
                                 THEN (e ->> 'ConnectionCategory')::numeric END AS value) AS category
                 WHERE j.id = ANY({jobIds}::uuid[]) AND jsonb_typeof(e) = 'object' AND jsonb_typeof(e -> 'ModelId') = 'string'
                   AND category.value = trunc(category.value) AND category.value BETWEEN -2147483648 AND 2147483647
                   AND NOT EXISTS (
                       SELECT 1
                       FROM unnest(ARRAY['TotalInputTokens', 'TotalOutputTokens', 'TotalCachedInputTokens', 'TotalCacheWriteTokens',
                                         'TotalReasoningTokens']) AS field(name)
                       CROSS JOIN LATERAL (
                           SELECT CASE WHEN jsonb_typeof(e -> field.name) = 'number' THEN (e ->> field.name)::numeric END AS value) AS token
                       WHERE token.value <> trunc(token.value)
                          OR token.value NOT BETWEEN -9223372036854775808 AND 9223372036854775807)
                   AND CASE WHEN jsonb_typeof(e -> 'EstimatedCostUsd') = 'number'
                            THEN abs((e ->> 'EstimatedCostUsd')::numeric) < 1e28 ELSE TRUE END),
             covered AS (
                 SELECT c.job_id,
                        SUM(CASE WHEN jsonb_typeof(c.e -> 'TotalInputTokens') = 'number'
                                 THEN (c.e ->> 'TotalInputTokens')::numeric ELSE 0 END) AS input,
                        SUM(CASE WHEN jsonb_typeof(c.e -> 'TotalOutputTokens') = 'number'
                                 THEN (c.e ->> 'TotalOutputTokens')::numeric ELSE 0 END) AS output
                 FROM usable c
                 GROUP BY c.job_id),
             differing AS (
                 SELECT recorded.input > 0 OR recorded.output > 0 AS recorded_usage
                 FROM review_jobs j
                 CROSS JOIN LATERAL (
                     SELECT COALESCE(j.total_input_tokens_aggregated,
                                (SELECT SUM(p.total_input_tokens) FROM review_job_protocols p WHERE p.job_id = j.id), 0) AS input,
                            COALESCE(j.total_output_tokens_aggregated,
                                (SELECT SUM(p.total_output_tokens) FROM review_job_protocols p WHERE p.job_id = j.id), 0) AS output) AS recorded
                 LEFT JOIN covered ON covered.job_id = j.id
                 WHERE j.id = ANY({jobIds}::uuid[])
                   AND (COALESCE(covered.input, 0) <> recorded.input OR COALESCE(covered.output, 0) <> recorded.output))
             SELECT u.category AS "ConnectionCategory", u.e ->> 'ModelId' AS "ModelId",
                    u.e ->> 'LogicalModelName' AS "LogicalModelName",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'TotalInputTokens') = 'number' THEN (u.e ->> 'TotalInputTokens')::numeric ELSE 0 END)::bigint AS "TotalInputTokens",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'TotalOutputTokens') = 'number' THEN (u.e ->> 'TotalOutputTokens')::numeric ELSE 0 END)::bigint AS "TotalOutputTokens",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'TotalCachedInputTokens') = 'number' THEN (u.e ->> 'TotalCachedInputTokens')::numeric ELSE 0 END)::bigint AS "TotalCachedInputTokens",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'TotalCacheWriteTokens') = 'number' THEN (u.e ->> 'TotalCacheWriteTokens')::numeric ELSE 0 END)::bigint AS "TotalCacheWriteTokens",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'TotalReasoningTokens') = 'number' THEN (u.e ->> 'TotalReasoningTokens')::numeric ELSE 0 END)::bigint AS "TotalReasoningTokens",
                    SUM(CASE WHEN jsonb_typeof(u.e -> 'EstimatedCostUsd') = 'number' THEN (u.e ->> 'EstimatedCostUsd')::numeric END) AS "EstimatedCostUsd",
                    COUNT(CASE WHEN jsonb_typeof(u.e -> 'EstimatedCostUsd') = 'number' THEN 1 END)::integer AS "PricedEntries",
                    COUNT(*)::integer AS "Entries",
                    BOOL_OR(COALESCE(u.e -> 'CostIsApproximate' = 'true'::jsonb, FALSE)) AS "AnyApproximate",
                    EXISTS (SELECT 1 FROM differing WHERE differing.recorded_usage) AS "UsageMissingFromBreakdown",
                    EXISTS (SELECT 1 FROM differing) AS "BreakdownInconsistent"
             FROM usable u
             GROUP BY 1, 2, 3
             ORDER BY 1, 2, 3
             """).ToListAsync(ct).ConfigureAwait(false);

        // A merged entry is approximate when one of its entries is, or when priced and unpriced entries were merged, as
        // in PrReviewRollup.AggregateTokens.
        var breakdown = entries
            .Select(row => new TokenBreakdownEntry(
                (AiConnectionModelCategory)(int)row.ConnectionCategory,
                row.ModelId,
                row.TotalInputTokens,
                row.TotalOutputTokens,
                row.TotalCachedInputTokens,
                row.TotalCacheWriteTokens,
                row.TotalReasoningTokens,
                row.EstimatedCostUsd,
                row.AnyApproximate || (row.PricedEntries > 0 && row.PricedEntries < row.Entries),
                row.LogicalModelName))
            .ToList();
        var totalInput = clients.Sum(client => client.TotalInputTokens);
        var totalOutput = clients.Sum(client => client.TotalOutputTokens);
        // Without a usable entry there is no row to carry the flags. The usable entries of every job then cover no tokens,
        // so by the same rules a job differs exactly when it recorded tokens, and both flags are set when one of the jobs
        // recorded tokens.
        var anyRecorded = totalInput > 0 || totalOutput > 0;
        var usageMissingFromBreakdown = entries.Count > 0 ? entries[0].UsageMissingFromBreakdown : anyRecorded;
        var breakdownInconsistent = entries.Count > 0 ? entries[0].BreakdownInconsistent : anyRecorded;
        return new PullRequestViewJobTotals(
            clients.Sum(client => client.Count),
            totalInput,
            totalOutput,
            breakdown,
            clients.Select(client => client.ClientId).ToList(),
            usageMissingFromBreakdown,
            !breakdownInconsistent);
    }

    private static async Task<IReadOnlyList<PullRequestViewJob>> ReadSummariesAsync(
        MeisterProPRDbContext db,
        Guid[] jobIds,
        CancellationToken ct)
    {
        // The result is stored through a value converter. The findings are counted in PostgreSQL, so the stored results
        // are not read. The job page shows the protocol rows of a job and the protocol that it selects for the files that
        // the job took over from an earlier attempt, as EfReviewDiagnosticsReader.GetJobProtocolAsync reads them. The query
        // reads the first part, and InheritedReviewProtocol decides the second one for the jobs without protocol rows of
        // their own. JobRepository applies the same rule to the job list.
        var rows = await db.Database.SqlQuery<JobSummaryRow>(
            $"""
             SELECT j.id AS "Id", j.client_id AS "ClientId", j.status AS "Status", j.submitted_at AS "SubmittedAt",
                    j.completed_at AS "CompletedAt",
                    CASE WHEN j.result_json IS NULL OR j.result_json = 'null'::jsonb THEN NULL
                         WHEN jsonb_typeof(j.result_json -> 'Comments') = 'array'
                         THEN jsonb_array_length(j.result_json -> 'Comments') ELSE 0 END AS "FindingCount",
                    COALESCE(j.total_input_tokens_aggregated,
                        (SELECT SUM(p.total_input_tokens)::bigint FROM review_job_protocols p WHERE p.job_id = j.id), 0) AS "TotalInputTokens",
                    COALESCE(j.total_output_tokens_aggregated,
                        (SELECT SUM(p.total_output_tokens)::bigint FROM review_job_protocols p WHERE p.job_id = j.id), 0) AS "TotalOutputTokens",
                    j.token_breakdown::text AS "TokenBreakdownJson", j.total_estimated_cost_usd AS "TotalEstimatedCostUsd",
                    j.cost_is_approximate AS "CostIsApproximate", j.revision_head_sha AS "HeadSha",
                    EXISTS (SELECT 1 FROM review_job_protocols p WHERE p.job_id = j.id) AS "HasProtocol"
             FROM review_jobs j
             WHERE j.id = ANY({jobIds}::uuid[])
             """).ToListAsync(ct).ConfigureAwait(false);
        var inherited = await InheritedReviewProtocol.FindJobsWithInheritedProtocolAsync(
                db, rows.Where(row => !row.HasProtocol).Select(row => row.Id).ToArray(), ct)
            .ConfigureAwait(false);

        var order = jobIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        return rows
            .OrderBy(row => order[row.Id])
            .Select(row => new PullRequestViewJob(
                row.ClientId,
                new PrJobSummaryDto(
                    row.Id, Enum.Parse<JobStatus>(row.Status), row.SubmittedAt, row.CompletedAt, row.FindingCount,
                    row.TotalInputTokens, row.TotalOutputTokens, DeserializeTokenBreakdown(row.TokenBreakdownJson),
                    row.TotalEstimatedCostUsd, row.CostIsApproximate),
                row.HasProtocol || inherited.Contains(row.Id),
                row.HeadSha))
            .ToList();
    }

    private static IReadOnlyList<TokenBreakdownEntry> DeserializeTokenBreakdown(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<TokenBreakdownEntry>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class ClientTotalsRow
    {
        public Guid ClientId { get; set; }
        public int Count { get; set; }
        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
    }

    private sealed class BreakdownRow
    {
        public decimal ConnectionCategory { get; set; }
        public string ModelId { get; set; } = string.Empty;
        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
        public long TotalCachedInputTokens { get; set; }
        public long TotalCacheWriteTokens { get; set; }
        public long TotalReasoningTokens { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public int PricedEntries { get; set; }
        public int Entries { get; set; }
        public bool AnyApproximate { get; set; }
        public string? LogicalModelName { get; set; }
        public bool UsageMissingFromBreakdown { get; set; }
        public bool BreakdownInconsistent { get; set; }
    }

    private sealed class JobSummaryRow
    {
        public Guid Id { get; set; }
        public Guid ClientId { get; set; }
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset SubmittedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public int? FindingCount { get; set; }
        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
        public string TokenBreakdownJson { get; set; } = "[]";
        public decimal? TotalEstimatedCostUsd { get; set; }
        public bool CostIsApproximate { get; set; }
        public bool HasProtocol { get; set; }
        public string? HeadSha { get; set; }
    }
}
