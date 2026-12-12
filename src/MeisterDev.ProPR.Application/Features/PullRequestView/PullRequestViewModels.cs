// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     The identity of a pull request: provider family, host, repository and number. The pull request index
///     consolidates the copies of several clients by these four values. The scope and the project coordinates are not
///     part of the identity, because they are the coordinates of one client and can differ between clients.
/// </summary>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host, as the index stores it.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestIdentity(ScmProvider Provider, string HostBaseUrl, string RepositoryId, int Number)
{
    /// <summary>The host compared without case and without a trailing slash.</summary>
    public string HostKey => this.HostBaseUrl.Trim().TrimEnd('/').ToLowerInvariant();

    /// <summary>The repository identifier compared without case.</summary>
    public string RepositoryKey => this.RepositoryId.Trim().ToLowerInvariant();

    /// <summary>The key of the pull request in the pull request list.</summary>
    public string Key => PullRequestHubService.IdentityKey(this.Provider, this.HostBaseUrl, this.RepositoryId, this.Number);
}

/// <summary>Where the overview of a pull request in the PR view comes from.</summary>
public enum PullRequestViewSource
{
    /// <summary>The pull request index of the client lists the pull request.</summary>
    Index = 0,

    /// <summary>The index of the client does not list the pull request, and the newest review job of the client describes it.</summary>
    ReviewJob = 1,
}

/// <summary>A client that reaches a pull request, as the client selector of the PR view lists it.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Role">The role of the user in the client, or null for a platform administrator.</param>
/// <param name="ProviderScopePath">The scope coordinate that review jobs of the client record for the pull request.</param>
/// <param name="ProviderProjectKey">The project coordinate that review jobs of the client record for the pull request.</param>
/// <param name="RepositoryId">The repository coordinate that review jobs of the client record for the pull request.</param>
/// <param name="Indexed">Whether the pull request index of the client lists the pull request.</param>
/// <param name="Covered">
///     Whether a crawl or webhook configuration of the client covers the pull request, or an enabled scope on an active
///     connection of the client lists its repository. ProPR reads a pull request live only through a client that covers
///     it.
/// </param>
/// <param name="ContentReadable">
///     Whether the caller may read the content of the client. Always true for a user with a role; for a platform
///     administrator true for a client of the System tenant and for a client that an elevation covers.
/// </param>
public sealed record PullRequestViewClient(
    Guid ClientId,
    string ClientName,
    ClientRole? Role,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    bool Indexed,
    bool Covered,
    bool ContentReadable);

/// <summary>The clients that reach a pull request, with the client that the PR view selects when none is named.</summary>
/// <param name="Clients">The clients, ordered by name.</param>
/// <param name="DefaultClientId">
///     The first client whose content the caller may read, or the first client when the caller may read none, or null
///     when no client reaches the pull request.
/// </param>
public sealed record PullRequestViewClientList(IReadOnlyList<PullRequestViewClient> Clients, Guid? DefaultClientId);

/// <summary>The coordinates of a pull request in one client: the values that the review jobs of the client record for it.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
public sealed record PullRequestViewCoordinates(
    Guid ClientId,
    string ClientName,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId);

/// <summary>The overview of a pull request in one client, from the pull request index or from the newest review job.</summary>
/// <param name="Identity">The identity of the pull request.</param>
/// <param name="Client">The client the overview belongs to, with the coordinates of the pull request in that client.</param>
/// <param name="Source">Where the overview comes from.</param>
/// <param name="Owner">The owner, namespace or project of the repository, when the index lists it.</param>
/// <param name="RepositoryPath">The path of the repository as the UI shows it.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="Title">The title, or null when no source records one.</param>
/// <param name="State">The state, or null when the index of the client does not list the pull request.</param>
/// <param name="Author">The author, when a source names one.</param>
/// <param name="CreatedAt">When the pull request was opened, when the index lists it.</param>
/// <param name="UpdatedAt">When the provider last recorded a change, when the index lists it.</param>
/// <param name="ClosedAt">When the pull request was merged or closed.</param>
/// <param name="SourceBranch">The source branch.</param>
/// <param name="TargetBranch">The target branch.</param>
/// <param name="HeadSha">The head commit.</param>
/// <param name="WebUrl">The address of the pull request at the provider.</param>
/// <param name="BuildStatus">The build status of the head, as the index last read it.</param>
/// <param name="Reviewers">The reviewers with their votes, as the index last read them.</param>
/// <param name="Votes">The combined vote of the reviewers.</param>
/// <param name="LatestReview">The latest review job of the pull request in the client.</param>
/// <param name="BlockedCoordinates">
///     The coordinates under which a client administrator blocked the pull request from review processing in the
///     client, empty when it is not blocked. A block made from the PR view is stored under the coordinates of the index
///     source, and a block made elsewhere under the coordinates of a review job. Lifting the block takes the same
///     coordinates, because the block store compares them exactly.
/// </param>
/// <param name="AutomaticReviewsSuppressed">
///     Whether a user stopped the review of the pull request in the client and the index has seen no other head commit
///     since the stop.
/// </param>
/// <param name="PendingReview">The revision that waits for a review, when the client reviews only the first increment.</param>
/// <param name="ReviewCoordinates">
///     The coordinates of the newest review job of the pull request in the client, or null when the client has none.
///     The retained data and the findings of a review are stored under these coordinates, which can be spelled
///     differently from the coordinates of the index source.
/// </param>
/// <param name="ReviewActivity">
///     Whether review jobs of the pull request in the client have not finished. The latest review can have finished
///     while an older review still runs, so the header decides the stop from this value and not from the latest review.
/// </param>
public sealed record PullRequestViewOverview(
    PullRequestIdentity Identity,
    PullRequestViewCoordinates Client,
    PullRequestViewSource Source,
    string? Owner,
    string RepositoryPath,
    string? RepositoryName,
    string? Title,
    CodeReviewState? State,
    PullRequestIndexPerson? Author,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? ClosedAt,
    string? SourceBranch,
    string? TargetBranch,
    string? HeadSha,
    string? WebUrl,
    PullRequestBuildStatus BuildStatus,
    IReadOnlyList<PullRequestIndexReviewer> Reviewers,
    PullRequestVoteSummary Votes,
    PullRequestHubReview? LatestReview,
    IReadOnlyList<PrCoordinates> BlockedCoordinates,
    bool AutomaticReviewsSuppressed,
    PendingReviewDto? PendingReview,
    PullRequestViewCoordinates? ReviewCoordinates,
    PullRequestReviewActivity ReviewActivity)
{
    /// <summary>Whether a client administrator blocked the pull request from review processing in the client.</summary>
    public bool Blocked => this.BlockedCoordinates.Count > 0;
}

/// <summary>A review job of a pull request with its client.</summary>
/// <param name="ClientId">The client of the job.</param>
/// <param name="Summary">The summary of the job.</param>
/// <param name="HasProtocol">
///     Whether the job page can show a protocol of the job: the job recorded protocol rows, or it took over reviewed
///     files of an earlier attempt, whose protocol the job page shows as inherited. A job that ended before it reached its
///     first file has none.
/// </param>
/// <param name="HeadSha">The head commit that the job reviews, or null when the job recorded none.</param>
public sealed record PullRequestViewJob(Guid ClientId, PrJobSummaryDto Summary, bool HasProtocol, string? HeadSha = null);

/// <summary>A thread pass of a pull request with its client.</summary>
/// <param name="ClientId">The client of the pass.</param>
/// <param name="Summary">The summary of the pass.</param>
/// <param name="HasProtocol">Whether the pass recorded protocol rows, which the job page shows. A pass that failed before it evaluated a thread has none.</param>
public sealed record PullRequestViewThreadPass(Guid ClientId, PrThreadPassSummaryDto Summary, bool HasProtocol);

/// <summary>The name of a client in the Reviews tab.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
public sealed record PullRequestViewClientName(Guid ClientId, string ClientName);

/// <summary>The memory records of a pull request in the client the PR view shows.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="Memories">The memory records.</param>
/// <param name="ContributionsLimitedToNewestJobs">
///     The number of newest review jobs whose protocols name the contributing records, when the client has more matching
///     jobs; null when the contributing records come from every job of the client.
/// </param>
public sealed record PullRequestViewMemories(Guid ClientId, PrMemoryRollup Memories, int? ContributionsLimitedToNewestJobs);

/// <summary>The review jobs and thread passes of a pull request in the clients the caller may read.</summary>
/// <param name="Clients">The clients with a job or a pass of the pull request, ordered by name.</param>
/// <param name="TotalJobs">How many review jobs the clients have for the pull request.</param>
/// <param name="TotalInputTokens">The input tokens of all these jobs.</param>
/// <param name="TotalOutputTokens">The output tokens of all these jobs.</param>
/// <param name="AggregatedTokenBreakdown">The token breakdown of all these jobs by connection category and model.</param>
/// <param name="BreakdownConsistent">
///     Whether the breakdown of every job adds up to the tokens that the job recorded. A job that recorded tokens without
///     a breakdown makes it inconsistent, also when the differences of two jobs cancel out in the totals.
/// </param>
/// <param name="TotalEstimatedCostUsd">The estimated cost of all these jobs, or null when no spend was priced.</param>
/// <param name="CostIsApproximate">Whether part of the spend had no known price.</param>
/// <param name="Jobs">The requested page of jobs, newest first.</param>
/// <param name="ThreadPasses">The newest thread passes, newest first.</param>
/// <param name="TotalThreadPasses">How many thread passes the clients have for the pull request, listed or not.</param>
/// <param name="ThreadPassTotalEstimatedCostUsd">The estimated cost of all these thread passes.</param>
/// <param name="ThreadPassCostIsApproximate">Whether part of the spend of the passes had no known price.</param>
/// <param name="Memories">The memory records of the requested client, when a client was requested.</param>
public sealed record PullRequestViewReviews(
    IReadOnlyList<PullRequestViewClientName> Clients,
    int TotalJobs,
    long TotalInputTokens,
    long TotalOutputTokens,
    IReadOnlyList<TokenBreakdownEntry> AggregatedTokenBreakdown,
    bool BreakdownConsistent,
    decimal? TotalEstimatedCostUsd,
    bool CostIsApproximate,
    IReadOnlyList<PullRequestViewJob> Jobs,
    IReadOnlyList<PullRequestViewThreadPass> ThreadPasses,
    int TotalThreadPasses,
    decimal? ThreadPassTotalEstimatedCostUsd,
    bool ThreadPassCostIsApproximate,
    PullRequestViewMemories? Memories);

/// <summary>Where the PR view finds a pull request in one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="ProviderScopePath">The scope coordinate of the pull request in the client.</param>
/// <param name="ProviderProjectKey">The project coordinate of the pull request in the client.</param>
/// <param name="RepositoryId">The repository coordinate of the pull request in the client.</param>
/// <param name="RepositoryPath">
///     The path of the repository as the UI shows it, such as acme/shop: the path of the index source, else the
///     repository name of the newest review job, else the repository coordinate.
/// </param>
/// <param name="IndexConnectionId">
///     The source control connection of the index source that lists the repository, or null when the pull request index
///     of the client has no source for it.
/// </param>
/// <param name="StoredCoordinates">
///     The coordinates of the index source or newest job, and those of every review job of the pull request in the
///     client. The retained data and the provenance of posted comments are stored under the coordinates of the jobs.
/// </param>
public sealed record PullRequestViewLocation(
    Guid ClientId,
    string ClientName,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string RepositoryPath,
    Guid? IndexConnectionId,
    IReadOnlyList<PrCoordinates> StoredCoordinates);
