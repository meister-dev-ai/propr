// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>A review job of one pull request in one client, as the pull request list and the stop of its reviews read it.</summary>
/// <param name="ClientId">The client of the job.</param>
/// <param name="Provider">The provider family of the job.</param>
/// <param name="HostBaseUrl">The host of the job, or null for a job that recorded no host.</param>
/// <param name="RepositoryId">The repository coordinate of the job.</param>
/// <param name="PullRequestNumber">The number of the pull request.</param>
/// <param name="JobId">The review job.</param>
/// <param name="Status">The status of the job.</param>
/// <param name="SubmittedAt">When the job was submitted.</param>
/// <param name="HeadSha">The head commit the job reviews, when the provider names one.</param>
/// <param name="ProviderScopePath">
///     The scope coordinate of the job. It begins with the address of the host, so it locates a job that recorded no
///     host.
/// </param>
/// <param name="ProviderProjectKey">
///     The project coordinate of the job. It tells two repositories of the same name on one host apart.
/// </param>
public sealed record PullRequestLatestReview(
    Guid ClientId,
    ScmProvider Provider,
    string? HostBaseUrl,
    string RepositoryId,
    int PullRequestNumber,
    Guid JobId,
    JobStatus Status,
    DateTimeOffset SubmittedAt,
    string? HeadSha,
    string? ProviderScopePath = null,
    string? ProviderProjectKey = null);

/// <summary>Reads the latest review job of pull requests.</summary>
public interface IPullRequestReviewLookup
{
    /// <summary>Reads the latest review job per client, provider, host, repository and pull request number.</summary>
    /// <param name="clientIds">The clients.</param>
    /// <param name="repositoryIds">The repository coordinates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One entry per client, provider, host, repository and pull request that has a review job.</returns>
    Task<IReadOnlyList<PullRequestLatestReview>> GetLatestAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<string> repositoryIds,
        CancellationToken ct);

    /// <summary>
    ///     Reads every review job of the given clients and repositories that has not finished, with one of the
    ///     <see cref="PullRequestReviewActivity.ActiveStatuses" />. The latest review job of a pull request can have
    ///     finished while an older one still runs, so the list reads these jobs beside the latest ones.
    /// </summary>
    /// <param name="clientIds">The clients.</param>
    /// <param name="repositoryIds">
    ///     The repository coordinates, compared without case and surrounding spaces as <see cref="PullRequestReviewMatch" />
    ///     compares them.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<PullRequestLatestReview>> GetActiveAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<string> repositoryIds,
        CancellationToken ct);

    /// <summary>
    ///     Reads every review job of one pull request in one client that has one of the given statuses. The repository
    ///     identifier is compared without case, and the scope and project coordinates of the jobs are not compared, so
    ///     the result also holds jobs whose coordinates a crawl or webhook configuration wrote in another spelling.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="repositoryId">The repository coordinate.</param>
    /// <param name="pullRequestNumber">The number of the pull request.</param>
    /// <param name="statuses">The statuses to read.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<PullRequestLatestReview>> GetJobsAsync(
        Guid clientId,
        string repositoryId,
        int pullRequestNumber,
        IReadOnlyCollection<JobStatus> statuses,
        CancellationToken ct);
}
