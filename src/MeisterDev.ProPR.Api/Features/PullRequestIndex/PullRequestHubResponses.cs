// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>A person at the provider.</summary>
/// <param name="Login">The login or user name.</param>
/// <param name="DisplayName">The name the provider shows.</param>
public sealed record PullRequestPersonResponse(string Login, string DisplayName)
{
    internal static PullRequestPersonResponse From(PullRequestIndexPerson person) => new(person.Login, person.DisplayName);
}

/// <summary>An Azure DevOps team.</summary>
/// <param name="Id">The identifier of the team, which the <c>team</c> filter takes.</param>
/// <param name="Name">The name of the team.</param>
/// <param name="Project">The project of the team.</param>
public sealed record PullRequestTeamResponse(string Id, string Name, string Project)
{
    internal static PullRequestTeamResponse From(PullRequestIndexTeam team) => new(team.Id, team.Name, team.Project);
}

/// <summary>A reviewer of a pull request with the reviewer's latest vote.</summary>
/// <param name="Person">The reviewer.</param>
/// <param name="Vote">The latest vote.</param>
/// <param name="IsRequired">Whether the provider marks the reviewer as required.</param>
public sealed record PullRequestReviewerResponse(PullRequestPersonResponse Person, PullRequestVote Vote, bool IsRequired);

/// <summary>The latest review job of a pull request.</summary>
/// <param name="JobId">The review job.</param>
/// <param name="ClientId">The client of the job.</param>
/// <param name="Status">The status of the job.</param>
/// <param name="SubmittedAt">When the job was submitted.</param>
/// <param name="HeadSha">The head commit the job reviews.</param>
public sealed record PullRequestLatestReviewResponse(Guid JobId, Guid ClientId, JobStatus Status, DateTimeOffset SubmittedAt, string? HeadSha)
{
    internal static PullRequestLatestReviewResponse? From(PullRequestHubReview? review) =>
        review is null ? null : new(review.JobId, review.ClientId, review.Status, review.SubmittedAt, review.HeadSha);
}

/// <summary>A client that reaches a pull request.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Role">The role of the user in the client; null for a platform administrator.</param>
/// <param name="ProviderScopePath">The scope coordinate of the client's review jobs.</param>
/// <param name="ProviderProjectKey">The project coordinate of the client's review jobs.</param>
/// <param name="RepositoryId">The repository coordinate of the client's review jobs.</param>
/// <param name="LatestReview">The latest review job of the pull request in this client, or null when the client has none.</param>
/// <param name="AutomaticReviewsSuppressed">
///     Whether automatic reviews of the pull request are paused in this client until the next push, because a user
///     stopped its review.
/// </param>
/// <param name="HasActiveReview">
///     Whether a review job of the pull request in this client is queued, running, or held for budget or admission. The
///     stop of the reviews of the pull request stops every such job. The latest review can have finished while an older
///     review still runs, so the list offers the stop from this value.
/// </param>
/// <param name="HasRunningReview">
///     Whether one of these jobs is queued, running or waiting for admission, so its status changes without an action of
///     a user and the list reads the pull requests again.
/// </param>
public sealed record PullRequestClientResponse(
    Guid ClientId,
    string ClientName,
    ClientRole? Role,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    PullRequestLatestReviewResponse? LatestReview,
    bool AutomaticReviewsSuppressed,
    bool HasActiveReview,
    bool HasRunningReview);

/// <summary>One pull request of the list.</summary>
/// <param name="Key">The identity of the pull request: provider, host, repository and number.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="Owner">The owner, namespace or project of the repository.</param>
/// <param name="RepositoryPath">The path of the repository.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
/// <param name="Title">The title.</param>
/// <param name="State">Open, draft, merged or closed.</param>
/// <param name="Author">The author, when the provider names one.</param>
/// <param name="CreatedAt">When the pull request was opened.</param>
/// <param name="UpdatedAt">When the provider last recorded a change.</param>
/// <param name="ClosedAt">When the pull request was merged or closed.</param>
/// <param name="SourceBranch">The source branch.</param>
/// <param name="TargetBranch">The target branch.</param>
/// <param name="HeadSha">The head commit.</param>
/// <param name="WebUrl">The address of the pull request at the provider.</param>
/// <param name="BuildStatus">The build status of the head.</param>
/// <param name="Reviewers">The reviewers with their votes.</param>
/// <param name="Votes">The combined vote.</param>
/// <param name="Clients">The clients that reach the pull request.</param>
/// <param name="LatestReview">The latest review job in any of these clients.</param>
/// <param name="AreaPaths">
///     The area paths of the work items linked to an Azure DevOps pull request; empty for the other providers and until
///     ProPR has read the linked work items.
/// </param>
/// <param name="Teams">The Azure DevOps teams that own these area paths.</param>
public sealed record PullRequestHubItemResponse(
    string Key,
    ScmProvider Provider,
    string HostBaseUrl,
    string Owner,
    string RepositoryPath,
    string RepositoryName,
    int Number,
    string Title,
    CodeReviewState State,
    PullRequestPersonResponse? Author,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    string? SourceBranch,
    string? TargetBranch,
    string? HeadSha,
    string? WebUrl,
    PullRequestBuildStatus BuildStatus,
    IReadOnlyList<PullRequestReviewerResponse> Reviewers,
    PullRequestVoteSummary Votes,
    IReadOnlyList<PullRequestClientResponse> Clients,
    PullRequestLatestReviewResponse? LatestReview,
    IReadOnlyList<string> AreaPaths,
    IReadOnlyList<PullRequestTeamResponse> Teams)
{
    internal static PullRequestHubItemResponse From(PullRequestHubItem item) =>
        new(
            item.Key,
            item.Provider,
            item.HostBaseUrl,
            item.Owner,
            item.RepositoryPath,
            item.RepositoryName,
            item.Item.Number,
            item.Item.Title,
            item.Item.State,
            item.Item.Author is null ? null : PullRequestPersonResponse.From(item.Item.Author),
            item.Item.CreatedAt,
            item.Item.UpdatedAt,
            item.Item.ClosedAt,
            item.Item.SourceBranch,
            item.Item.TargetBranch,
            item.Item.HeadSha,
            item.Item.WebUrl,
            item.BuildStatus,
            item.Reviewers.Select(reviewer => new PullRequestReviewerResponse(
                PullRequestPersonResponse.From(reviewer.Person), reviewer.Vote, reviewer.IsRequired)).ToList(),
            item.Votes,
            item.Clients.Select(client => new PullRequestClientResponse(
                client.ClientId, client.ClientName, client.Role, client.ProviderScopePath, client.ProviderProjectKey, client.RepositoryId,
                PullRequestLatestReviewResponse.From(client.LatestReview), client.AutomaticReviewsSuppressed,
                client.ReviewActivity?.HasActiveReview ?? false, client.ReviewActivity?.HasRunningReview ?? false)).ToList(),
            PullRequestLatestReviewResponse.From(item.LatestReview),
            item.AreaPaths ?? [],
            (item.Teams ?? []).Select(PullRequestTeamResponse.From).ToList());
}

/// <summary>The state of the index of one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Repositories">How many repositories the index lists pull requests for.</param>
/// <param name="RefreshedAt">
///     When the oldest of the repositories read at least once was last refreshed; for a client without repositories, when
///     its repositories were last listed; null while neither happened.
/// </param>
/// <param name="Refreshing">Whether a refresh of the client or of one of its repositories is queued or runs on any ProPR instance.</param>
/// <param name="Failures">The failures of the last refreshes, at most five.</param>
/// <param name="FailureCount">How many distinct failures the client has, including those beyond <c>failures</c>.</param>
/// <param name="SelectedRepositories">
///     How many repositories an administrator selected for the pull request list in the settings of the SCM connections
///     of the client. The index reads no repository of a client without a selection.
/// </param>
public sealed record PullRequestHubClientStatusResponse(
    Guid ClientId,
    string ClientName,
    int Repositories,
    DateTimeOffset? RefreshedAt,
    bool Refreshing,
    IReadOnlyList<string> Failures,
    int FailureCount,
    int SelectedRepositories);

/// <summary>The filter choices.</summary>
/// <param name="Owners">The owners, namespaces and projects.</param>
/// <param name="Repositories">The repository paths.</param>
/// <param name="Authors">The authors.</param>
/// <param name="AreaPaths">The Azure DevOps area paths of the linked work items, with the paths above them.</param>
/// <param name="Teams">The Azure DevOps teams that own these area paths.</param>
public sealed record PullRequestHubFacetsResponse(
    IReadOnlyList<string> Owners,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<PullRequestPersonResponse> Authors,
    IReadOnlyList<string> AreaPaths,
    IReadOnlyList<PullRequestTeamResponse> Teams);

/// <summary>The pull request list.</summary>
/// <param name="Items">The pull requests that match the filter, newest change first.</param>
/// <param name="Total">How many pull requests match the filter.</param>
/// <param name="Clients">The state of the index of each client that was read.</param>
/// <param name="Facets">The filter choices.</param>
public sealed record PullRequestHubListResponse(
    IReadOnlyList<PullRequestHubItemResponse> Items,
    int Total,
    IReadOnlyList<PullRequestHubClientStatusResponse> Clients,
    PullRequestHubFacetsResponse Facets)
{
    internal static PullRequestHubListResponse From(PullRequestHubList list) =>
        new(
            list.Items.Select(PullRequestHubItemResponse.From).ToList(),
            list.Total,
            list.Clients.Select(status => new PullRequestHubClientStatusResponse(
                status.ClientId, status.ClientName, status.Repositories, status.RefreshedAt, status.Refreshing, status.Failures,
                status.FailureCount, status.SelectedRepositories)).ToList(),
            new PullRequestHubFacetsResponse(
                list.Facets.Owners,
                list.Facets.Repositories,
                list.Facets.Authors.Select(PullRequestPersonResponse.From).ToList(),
                list.Facets.AreaPaths ?? [],
                (list.Facets.Teams ?? []).Select(PullRequestTeamResponse.From).ToList()));
}

/// <summary>The request to refresh the pull requests of one client or of every client the user reaches.</summary>
/// <param name="ClientId">The client, or null for every client.</param>
public sealed record PullRequestHubRefreshRequest(Guid? ClientId);

/// <summary>The result of a forced refresh of one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="Forced">Whether the refresh was forced.</param>
/// <param name="RetryAt">When a forced refresh is possible again, when it was refused.</param>
public sealed record PullRequestHubRefreshResponse(Guid ClientId, bool Forced, DateTimeOffset? RetryAt);
