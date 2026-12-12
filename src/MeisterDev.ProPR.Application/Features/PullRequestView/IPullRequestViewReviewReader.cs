// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The newest review job of a pull request in one client, with the coordinates and the pull request data it recorded.</summary>
/// <param name="ClientId">The client of the job.</param>
/// <param name="JobId">The review job.</param>
/// <param name="Status">The status of the job.</param>
/// <param name="SubmittedAt">When the job was submitted.</param>
/// <param name="HeadSha">The head commit the job reviews, when the provider names one.</param>
/// <param name="ProviderScopePath">The scope coordinate of the job.</param>
/// <param name="ProviderProjectKey">The project coordinate of the job.</param>
/// <param name="RepositoryId">The repository coordinate of the job.</param>
/// <param name="Title">The title of the pull request when the job was created.</param>
/// <param name="SourceBranch">The source branch when the job was created.</param>
/// <param name="TargetBranch">The target branch when the job was created.</param>
/// <param name="RepositoryName">The name of the repository, when the job recorded one.</param>
/// <param name="AuthorLogin">The login of the author, when the job recorded one.</param>
/// <param name="AuthorDisplayName">The name of the author, when the job recorded one.</param>
public sealed record PullRequestViewJobReference(
    Guid ClientId,
    Guid JobId,
    JobStatus Status,
    DateTimeOffset SubmittedAt,
    string? HeadSha,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string? Title,
    string? SourceBranch,
    string? TargetBranch,
    string? RepositoryName,
    string? AuthorLogin,
    string? AuthorDisplayName);

/// <summary>The provider, host and repository that the newest review job at legacy coordinates recorded.</summary>
/// <param name="Provider">The provider family of the job.</param>
/// <param name="HostBaseUrl">The host of the job, or null for a job that recorded no host.</param>
/// <param name="OrganizationUrl">The scope coordinate of the job.</param>
/// <param name="RepositoryId">The repository coordinate of the job.</param>
public sealed record PullRequestLegacyJob(ScmProvider Provider, string? HostBaseUrl, string OrganizationUrl, string RepositoryId);

/// <summary>The contribution samples of the newest review jobs of a pull request in one client.</summary>
/// <param name="Payloads">The samples, newest job first.</param>
/// <param name="JobsLeftOut">Whether the client has more matching review jobs than were read.</param>
public sealed record PullRequestViewContributionSamples(IReadOnlyList<string> Payloads, bool JobsLeftOut)
{
    /// <summary>The samples of a pull request without review jobs.</summary>
    public static PullRequestViewContributionSamples None { get; } = new([], false);
}

/// <summary>The totals over every matching review job of a pull request, computed in the database.</summary>
/// <param name="Count">How many jobs match.</param>
/// <param name="TotalInputTokens">The input tokens of these jobs.</param>
/// <param name="TotalOutputTokens">The output tokens of these jobs.</param>
/// <param name="Breakdown">The token breakdowns of these jobs, merged by connection category and model.</param>
/// <param name="ClientIds">The clients with at least one of these jobs.</param>
/// <param name="UsageMissingFromBreakdown">
///     Whether the usable breakdown entries of one of these jobs leave out part of the tokens the job recorded, as
///     PrReviewRollup.MissesUsage decides it.
/// </param>
/// <param name="BreakdownConsistent">
///     Whether the usable breakdown entries of every one of these jobs add up to the tokens the job recorded, as
///     PrReviewRollup.BreakdownAddsUp decides it per job.
/// </param>
public sealed record PullRequestViewJobTotals(
    int Count,
    long TotalInputTokens,
    long TotalOutputTokens,
    IReadOnlyList<TokenBreakdownEntry> Breakdown,
    IReadOnlyList<Guid> ClientIds,
    bool UsageMissingFromBreakdown,
    bool BreakdownConsistent)
{
    /// <summary>The totals of a pull request without review jobs.</summary>
    public static PullRequestViewJobTotals None { get; } = new(0, 0, 0, [], [], false, true);
}

/// <summary>A page of the review jobs of a pull request, with the totals over every matching job.</summary>
/// <param name="Page">The requested page, newest first, with finding counts.</param>
/// <param name="Totals">The totals over every matching job.</param>
public sealed record PullRequestViewJobPage(IReadOnlyList<PullRequestViewJob> Page, PullRequestViewJobTotals Totals);

/// <summary>The newest thread passes of a pull request, with the count and the cost of every matching pass.</summary>
/// <param name="Newest">The newest passes, newest first.</param>
/// <param name="Total">How many passes match.</param>
/// <param name="TotalEstimatedCostUsd">The estimated cost of every matching pass, or null when no pass recorded priced spend.</param>
/// <param name="CostIsApproximate">Whether part of the spend of a matching pass had no known price.</param>
/// <param name="ClientIds">The clients with at least one matching pass.</param>
public sealed record PullRequestViewThreadPassPage(
    IReadOnlyList<PullRequestViewThreadPass> Newest,
    int Total,
    decimal? TotalEstimatedCostUsd,
    bool CostIsApproximate,
    IReadOnlyList<Guid> ClientIds)
{
    /// <summary>The page of a pull request without thread passes.</summary>
    public static PullRequestViewThreadPassPage None { get; } = new([], 0, null, false, []);
}

/// <summary>
///     Reads the review jobs and thread passes of a pull request by its identity. A record matches when its client is one
///     of the given clients, its provider family and number agree, and its repository coordinate agrees without case.
///     The host of a record agrees without case and without a trailing slash. A record that ProPR wrote before it
///     recorded the host counts for the host of its scope coordinate: the organization address for Azure DevOps and
///     the address of the host for GitHub, GitLab and Forgejo. ProPR leaves out such a record when its scope coordinate
///     lies on another host. The scope and project coordinates are not compared otherwise, so the result also holds jobs
///     whose coordinates a crawl or webhook configuration wrote in another spelling.
/// </summary>
public interface IPullRequestViewReviewReader
{
    /// <summary>Reads the newest review job of the pull request in each of the given clients that has one.</summary>
    Task<IReadOnlyList<PullRequestViewJobReference>> GetLatestJobsAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        CancellationToken ct);

    /// <summary>
    ///     Reads the newest review job of a client at legacy coordinates: scope, project and repository compared without
    ///     case, and the number. A null scope or project does not filter.
    /// </summary>
    Task<PullRequestLegacyJob?> FindLegacyJobAsync(
        Guid clientId,
        string? providerScopePath,
        string? providerProjectKey,
        string repositoryId,
        int pullRequestNumber,
        CancellationToken ct);

    /// <summary>
    ///     Reads one page of the review jobs of the pull request in the given clients, newest first, and the totals over
    ///     every matching job.
    /// </summary>
    Task<PullRequestViewJobPage> ReadJobsAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        int skip,
        int take,
        CancellationToken ct);

    /// <summary>
    ///     Reads the newest thread passes of the pull request in the given clients, newest first, and the count and the
    ///     cost of every matching pass.
    /// </summary>
    Task<PullRequestViewThreadPassPage> ReadThreadPassesAsync(
        IReadOnlyCollection<Guid> clientIds,
        PullRequestIdentity identity,
        int limit,
        CancellationToken ct);

    /// <summary>
    ///     Reads the contribution samples of the memory reconsideration in the protocols of the newest review jobs of the
    ///     pull request in one client, and whether the client has more matching jobs than were read.
    /// </summary>
    Task<PullRequestViewContributionSamples> ReadContributionPayloadsAsync(
        Guid clientId,
        PullRequestIdentity identity,
        int jobLimit,
        CancellationToken ct);

    /// <summary>
    ///     Reads the head commits that the completed review jobs of the pull request in one client reviewed, in lower case,
    ///     newest job first and each commit once. The read stops after the newest 100 completed jobs.
    /// </summary>
    Task<IReadOnlyList<string>> ReadReviewedHeadsAsync(
        Guid clientId,
        PullRequestIdentity identity,
        CancellationToken ct);

    /// <summary>
    ///     Reads whether review jobs of the pull request in one client have not finished. The newest job can have finished
    ///     while an older one still runs, so the activity covers every job of the pull request in the client. The jobs are
    ///     selected by <see cref="PullRequestReviewMatch" />, with <paramref name="scope" /> as the scope and project
    ///     coordinates that a job has to share when the repository identifier can be a bare repository name.
    /// </summary>
    Task<PullRequestReviewActivity> ReadReviewActivityAsync(
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestRepositoryScope? scope,
        CancellationToken ct);

    /// <summary>Reads the distinct coordinates that the review jobs of the pull request in one client recorded.</summary>
    Task<IReadOnlyList<PrCoordinates>> ReadJobCoordinatesAsync(
        Guid clientId,
        PullRequestIdentity identity,
        CancellationToken ct);

    /// <summary>
    ///     Reads the review watermark of the pull request in one client under any of the given coordinates, compared
    ///     exactly. When several coordinates hold a watermark, the one that changed last counts.
    /// </summary>
    Task<PrReviewWatermark?> ReadWatermarkAsync(
        Guid clientId,
        IReadOnlyCollection<PrCoordinates> coordinates,
        int pullRequestNumber,
        CancellationToken ct);
}
