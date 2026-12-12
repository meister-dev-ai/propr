// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>The identity of a pull request in the query of the PR view endpoints.</summary>
/// <param name="Provider">The provider family.</param>
/// <param name="Host">The base address of the host, as the pull request list returns it in <c>hostBaseUrl</c>.</param>
/// <param name="Repository">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestViewIdentityQuery(
    [property: FromQuery(Name = "provider")]
    ScmProvider? Provider,
    [property: FromQuery(Name = "host")] string? Host,
    [property: FromQuery(Name = "repository")]
    string? Repository,
    [property: FromQuery(Name = "number")] int? Number) : IAuditedWriteTarget
{
    /// <summary>
    ///     The identity, or null when a part is missing, the host is not an absolute address, or the host carries user
    ///     information, a query or a fragment. A host address of a provider holds none of them, and a refused value
    ///     cannot carry a credential into a log or an audit record.
    /// </summary>
    internal PullRequestIdentity? ToIdentity() =>
        this.Provider is { } provider &&
        !string.IsNullOrWhiteSpace(this.Host) &&
        Uri.TryCreate(this.Host.Trim(), UriKind.Absolute, out var host) &&
        host.UserInfo.Length == 0 &&
        host.Query.Length == 0 &&
        host.Fragment.Length == 0 &&
        !string.IsNullOrWhiteSpace(this.Repository) &&
        this.Number is > 0 and var number
            ? new PullRequestIdentity(provider, this.Host.Trim(), this.Repository.Trim(), number)
            : null;

    /// <summary>Names the pull request by provider, host, repository and number for the audit record of a write.</summary>
    string? IAuditedWriteTarget.DescribeWriteTarget() =>
        this.ToIdentity() is { } identity
            ? $"pull request {identity.Number.ToString(CultureInfo.InvariantCulture)} of repository {identity.RepositoryId} on {identity.Provider} {identity.HostBaseUrl}"
            : null;
}

/// <summary>The identity of a pull request.</summary>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestIdentityResponse(ScmProvider Provider, string HostBaseUrl, string RepositoryId, int Number)
{
    internal static PullRequestIdentityResponse From(PullRequestIdentity identity) =>
        new(identity.Provider, identity.HostBaseUrl, identity.RepositoryId, identity.Number);
}

/// <summary>A client that reaches a pull request.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Role">The role of the user in the client; null for a platform administrator.</param>
/// <param name="ProviderScopePath">The scope coordinate that review jobs of the client record for the pull request.</param>
/// <param name="ProviderProjectKey">The project coordinate that review jobs of the client record for the pull request.</param>
/// <param name="RepositoryId">The repository coordinate that review jobs of the client record for the pull request.</param>
/// <param name="Indexed">Whether the pull request list of the client lists the pull request.</param>
/// <param name="LiveReadable">
///     Whether the client governs the pull request through a crawl or webhook configuration or an enabled scope, so
///     ProPR may read it live with the connection of the client.
/// </param>
/// <param name="ContentReadable">
///     Whether the caller may read the content of the client. A platform administrator reads the content of a client of
///     the System tenant and of a client that an elevation covers.
/// </param>
public sealed record PullRequestViewClientResponse(
    Guid ClientId,
    string ClientName,
    ClientRole? Role,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    bool Indexed,
    bool LiveReadable,
    bool ContentReadable);

/// <summary>The clients that reach a pull request.</summary>
/// <param name="Clients">The clients the caller reaches that reach the pull request, ordered by name.</param>
/// <param name="DefaultClientId">The client the PR view opens when the link names none, or null when no client reaches the pull request.</param>
public sealed record PullRequestViewClientsResponse(IReadOnlyList<PullRequestViewClientResponse> Clients, Guid? DefaultClientId)
{
    internal static PullRequestViewClientsResponse From(PullRequestViewClientList list) =>
        new(
            list.Clients.Select(client => new PullRequestViewClientResponse(
                client.ClientId,
                client.ClientName,
                client.Role,
                client.ProviderScopePath,
                client.ProviderProjectKey,
                client.RepositoryId,
                client.Indexed,
                client.Covered,
                client.ContentReadable)).ToList(),
            list.DefaultClientId);
}

/// <summary>
///     The overview of a pull request in one client: the live values of the provider when ProPR can read live, and the
///     values of the pull request list and the review jobs of the client.
/// </summary>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="Number">The number of the pull request.</param>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="ProviderScopePath">The scope coordinate of the pull request in the client.</param>
/// <param name="ProviderProjectKey">The project coordinate of the pull request in the client.</param>
/// <param name="ClientRepositoryId">The repository coordinate of the pull request in the client.</param>
/// <param name="Source">
///     <c>index</c> when the pull request list of the client lists the pull request, <c>reviewJob</c> when the newest
///     review job of the client describes it.
/// </param>
/// <param name="Owner">The owner, namespace or project of the repository.</param>
/// <param name="RepositoryPath">The path of the repository.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="Title">The title, from the live read when there is one.</param>
/// <param name="State">
///     Open, draft, merged or closed, from the live read when there is one; null without a live read when the pull request
///     list of the client does not list the pull request.
/// </param>
/// <param name="Author">The author, from the live read when there is one.</param>
/// <param name="CreatedAt">When the pull request was opened.</param>
/// <param name="UpdatedAt">When the provider last recorded a change.</param>
/// <param name="ClosedAt">When the pull request was merged or closed.</param>
/// <param name="SourceBranch">The source branch, from the live read when there is one.</param>
/// <param name="TargetBranch">The target branch, from the live read when there is one.</param>
/// <param name="HeadSha">The head commit, from the live read when there is one.</param>
/// <param name="WebUrl">The address of the pull request at the provider, from the live read when there is one.</param>
/// <param name="BuildStatus">The build status of the head.</param>
/// <param name="Reviewers">The reviewers with their votes.</param>
/// <param name="Votes">The combined vote.</param>
/// <param name="LatestReview">The latest review job of the pull request in the client.</param>
/// <param name="Blocked">Whether the pull request is blocked from review processing in the client.</param>
/// <param name="BlockedCoordinates">
///     The coordinates under which the pull request is blocked in the client, empty when it is not blocked. A request
///     to lift the block names these coordinates, because ProPR compares them exactly.
/// </param>
/// <param name="AutomaticReviewsSuppressed">Whether automatic reviews of the pull request are paused in the client until the next push.</param>
/// <param name="PendingReview">The revision that waits for a review, when the client reviews only the first increment.</param>
/// <param name="ReviewProviderScopePath">The scope coordinate of the newest review job in the client, or null without a job.</param>
/// <param name="ReviewProviderProjectKey">The project coordinate of the newest review job in the client, or null without a job.</param>
/// <param name="ReviewRepositoryId">
///     The repository coordinate of the newest review job in the client, or null without a job. The retained data and
///     the findings of the reviews are stored under the coordinates of the jobs.
/// </param>
/// <param name="Description">The description in the markup of the provider; null without a live read or when the pull request has none.</param>
/// <param name="LinkedItems">The linked work items or issues; empty without a live read.</param>
/// <param name="BaseSha">The commit of the target branch that the pull request is compared with; null without a live read.</param>
/// <param name="ContentSource">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy of a read within the last
///     minute answered, and <c>retained</c> when ProPR could not read live and the overview holds only the values of the
///     pull request list and the review jobs.
/// </param>
/// <param name="ContentReadAt">When the provider was read, or null without a live read.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="HasActiveReview">
///     Whether a review job of the pull request in the client is queued, running, or held for budget or admission. The
///     stop of the reviews of the pull request stops every such job. The latest review can have finished while an older
///     review still runs, so the header offers the stop from this value.
/// </param>
/// <param name="HasRunningReview">
///     Whether one of these jobs is queued, running or waiting for admission, so its status changes without an action of
///     a user and the view reads the overview again.
/// </param>
public sealed record PullRequestViewResponse(
    ScmProvider Provider,
    string HostBaseUrl,
    string RepositoryId,
    int Number,
    Guid ClientId,
    string ClientName,
    string ProviderScopePath,
    string ProviderProjectKey,
    string ClientRepositoryId,
    PullRequestViewSource Source,
    string? Owner,
    string RepositoryPath,
    string? RepositoryName,
    string? Title,
    CodeReviewState? State,
    PullRequestPersonResponse? Author,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? ClosedAt,
    string? SourceBranch,
    string? TargetBranch,
    string? HeadSha,
    string? WebUrl,
    PullRequestBuildStatus BuildStatus,
    IReadOnlyList<PullRequestReviewerResponse> Reviewers,
    PullRequestVoteSummary Votes,
    PullRequestLatestReviewResponse? LatestReview,
    bool Blocked,
    IReadOnlyList<PullRequestViewCoordinatesResponse> BlockedCoordinates,
    bool AutomaticReviewsSuppressed,
    PendingReviewDto? PendingReview,
    string? ReviewProviderScopePath,
    string? ReviewProviderProjectKey,
    string? ReviewRepositoryId,
    string? Description,
    IReadOnlyList<PullRequestViewLinkedItemResponse> LinkedItems,
    string? BaseSha,
    PullRequestViewContentSource ContentSource,
    DateTimeOffset? ContentReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    bool HasActiveReview,
    bool HasRunningReview)
{
    internal static PullRequestViewResponse From(PullRequestViewOverviewContent content)
    {
        var overview = content.Overview;
        var live = content.Live;
        // A value that a live read leaves empty stays empty, so the answer never mixes an older retained value, such as an
        // earlier head commit, into a live read. The retained values count only without a live read.
        var author = live is null ? overview.Author : live.Author;
        return From(overview) with
        {
            Title = live?.Title ?? overview.Title,
            State = live?.State ?? overview.State,
            Author = author is null ? null : new PullRequestPersonResponse(author.Login, author.DisplayName),
            SourceBranch = live is null ? overview.SourceBranch : live.SourceBranch,
            TargetBranch = live is null ? overview.TargetBranch : live.TargetBranch,
            HeadSha = live is null ? overview.HeadSha : live.Revision.HeadSha,
            WebUrl = live is null ? overview.WebUrl : live.WebUrl,
            Description = live?.Description,
            LinkedItems = live?.LinkedItems
                .Select(item => new PullRequestViewLinkedItemResponse(item.Key, item.Type, item.Title, item.State, item.Url))
                .ToList() ?? [],
            BaseSha = live?.Revision.BaseSha,
            ContentSource = content.Source,
            ContentReadAt = content.ReadAt,
            LiveFailure = content.LiveFailure,
        };
    }

    internal static PullRequestViewResponse From(PullRequestViewOverview overview) =>
        new(
            overview.Identity.Provider,
            overview.Identity.HostBaseUrl,
            overview.Identity.RepositoryId,
            overview.Identity.Number,
            overview.Client.ClientId,
            overview.Client.ClientName,
            overview.Client.ProviderScopePath,
            overview.Client.ProviderProjectKey,
            overview.Client.RepositoryId,
            overview.Source,
            overview.Owner,
            overview.RepositoryPath,
            overview.RepositoryName,
            overview.Title,
            overview.State,
            overview.Author is null ? null : new PullRequestPersonResponse(overview.Author.Login, overview.Author.DisplayName),
            overview.CreatedAt,
            overview.UpdatedAt,
            overview.ClosedAt,
            overview.SourceBranch,
            overview.TargetBranch,
            overview.HeadSha,
            overview.WebUrl,
            overview.BuildStatus,
            overview.Reviewers.Select(reviewer => new PullRequestReviewerResponse(
                new PullRequestPersonResponse(reviewer.Person.Login, reviewer.Person.DisplayName), reviewer.Vote, reviewer.IsRequired)).ToList(),
            overview.Votes,
            overview.LatestReview is { } review
                ? new PullRequestLatestReviewResponse(review.JobId, review.ClientId, review.Status, review.SubmittedAt, review.HeadSha)
                : null,
            overview.Blocked,
            overview.BlockedCoordinates
                .Select(coordinates => new PullRequestViewCoordinatesResponse(
                    coordinates.ProviderScopePath, coordinates.ProviderProjectKey, coordinates.RepositoryId))
                .ToList(),
            overview.AutomaticReviewsSuppressed,
            overview.PendingReview,
            overview.ReviewCoordinates?.ProviderScopePath,
            overview.ReviewCoordinates?.ProviderProjectKey,
            overview.ReviewCoordinates?.RepositoryId,
            null,
            [],
            null,
            PullRequestViewContentSource.Retained,
            null,
            null,
            overview.ReviewActivity.HasActiveReview,
            overview.ReviewActivity.HasRunningReview);
}

/// <summary>A work item or issue linked to a pull request.</summary>
/// <param name="Key">The provider identifier of the item, such as the work item id or the issue number.</param>
/// <param name="Type">The type of the item, such as <c>Bug</c>, <c>User Story</c> or <c>Issue</c>.</param>
/// <param name="Title">The title of the item.</param>
/// <param name="State">The state of the item as the provider names it, or null when the provider returned none.</param>
/// <param name="Url">The address of the item at the provider.</param>
public sealed record PullRequestViewLinkedItemResponse(string Key, string Type, string Title, string? State, string? Url);

/// <summary>
///     The conversation of a pull request in one client. The fields of threads and comments keep the names of the
///     retained threads, so the console renders live and retained threads alike.
/// </summary>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy of a read within the last
///     minute answered, <c>retained</c> when ProPR could not read live and the threads come from the data it retained, and
///     <c>unavailable</c> when ProPR could neither read live nor find retained threads.
/// </param>
/// <param name="ReadAt">
///     When the provider was read; for retained threads, the newest time at which ProPR retained one of them.
/// </param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="Threads">The threads, general comments, review summaries and activity entries, ordered by their first comment.</param>
public sealed record PullRequestViewThreadsResponse(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    IReadOnlyList<PullRequestViewThreadResponse> Threads)
{
    internal static PullRequestViewThreadsResponse From(PullRequestViewThreadsContent content) =>
        new(content.Source, content.ReadAt, content.LiveFailure, content.Threads.Select(PullRequestViewThreadResponse.From).ToList());
}

/// <summary>A thread of the conversation of a pull request.</summary>
/// <param name="ThreadId">
///     The key of the thread within the conversation: the provider thread identifier where the provider has one, and
///     otherwise a key such as <c>comment-42</c> for an issue comment or <c>review-7</c> for a review summary.
/// </param>
/// <param name="Kind">
///     <c>general</c> for a discussion on the pull request as a whole, <c>file</c> for a discussion on a file,
///     <c>reviewSummary</c> for the body of a GitHub or Forgejo review, and <c>activity</c> for entries that the provider
///     wrote itself, such as votes and pushes.
/// </param>
/// <param name="FilePath">The path of the file the thread is anchored to, or null.</param>
/// <param name="Line">
///     The line on the new side of the file, and for a range of lines its last line; null for a thread on the old side and
///     for a thread without a line.
/// </param>
/// <param name="Status">The status as the provider names it, such as <c>Active</c> or <c>Fixed</c>, or null when the provider has none for this kind of thread.</param>
/// <param name="UpdatedAt">When the thread last changed, or null.</param>
/// <param name="ReviewState">For a review summary, the state of the review as the provider names it, such as <c>APPROVED</c>; null otherwise.</param>
/// <param name="Comments">The comments in publication order.</param>
/// <param name="OldLine">For a thread on the old side of the file, the line on the old side, and for a range its last line; null otherwise.</param>
/// <param name="StartLine">For a thread on a range of lines, the first line of the range on the side of the thread; null otherwise.</param>
public sealed record PullRequestViewThreadResponse(
    string ThreadId,
    PullRequestViewThreadKind Kind,
    string? FilePath,
    int? Line,
    string? Status,
    DateTimeOffset? UpdatedAt,
    string? ReviewState,
    IReadOnlyList<PullRequestViewCommentResponse> Comments,
    int? OldLine,
    int? StartLine)
{
    internal static PullRequestViewThreadResponse From(PullRequestViewThread thread) =>
        new(
            thread.ThreadId,
            thread.Kind,
            thread.FilePath,
            thread.Line,
            thread.Status,
            thread.UpdatedAt,
            thread.ReviewState,
            thread.Comments.Select(comment => new PullRequestViewCommentResponse(
                    comment.CommentId,
                    comment.AuthorLogin ?? comment.AuthorDisplayName,
                    comment.AuthorDisplayName,
                    comment.IsAiAuthored,
                    comment.IsSystem,
                    comment.PublishedAt,
                    comment.EditedAt,
                    comment.Body,
                    comment.OriginatingJobId))
                .ToList(),
            thread.OldLine,
            thread.StartLine);
}

/// <summary>A comment of the conversation of a pull request.</summary>
/// <param name="CommentId">The provider identifier of the comment, or of the review for a review summary.</param>
/// <param name="AuthorIdentity">The login or unique name of the author.</param>
/// <param name="AuthorDisplayName">The display name of the author, or the login when the provider has none.</param>
/// <param name="IsAiAuthored">Whether ProPR posted the comment.</param>
/// <param name="IsSystem">Whether the provider wrote the comment itself to record an activity.</param>
/// <param name="PublishedAt">When the comment was published.</param>
/// <param name="EditedAt">When the comment was last edited, or null when the provider records no later edit.</param>
/// <param name="Body">The text in the markup of the provider.</param>
/// <param name="OriginatingJobId">The review job or mention reply job that posted the comment, when ProPR recorded it.</param>
public sealed record PullRequestViewCommentResponse(
    string CommentId,
    string AuthorIdentity,
    string AuthorDisplayName,
    bool IsAiAuthored,
    bool IsSystem,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? EditedAt,
    string Body,
    Guid? OriginatingJobId);

/// <summary>The state of a pull request in one client, without content, for the polling of the PR view.</summary>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy answered, and
///     <c>unavailable</c> when ProPR could not read live or, for a platform administrator who may not read the content of
///     the client, when there is no copy.
/// </param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="Stamp">
///     A value that changes whenever the overview with its title, description and linked items, a value of the pull
///     request list or the review jobs such as the latest review or the build status, the conversation, the revision or
///     the reason why ProPR cannot read live changes. The PR view loads the content again when the stamp changes.
/// </param>
/// <param name="HeadSha">The head commit of the newest overview read.</param>
/// <param name="BaseSha">The base commit of the newest overview read.</param>
/// <param name="Iteration">The newest Azure DevOps iteration; null for the other providers.</param>
/// <param name="ThreadCount">The number of threads, general comments, review summaries and activity entries.</param>
/// <param name="CommentCount">The number of comments in all of them.</param>
/// <param name="NewestActivityAt">The newest publication, edit or change time of the conversation.</param>
/// <param name="OverviewReadAt">When the overview was last read from the provider.</param>
/// <param name="ThreadsReadAt">When the conversation was last read from the provider.</param>
public sealed record PullRequestViewStateResponse(
    PullRequestViewContentSource Source,
    PullRequestViewLiveFailure? LiveFailure,
    string Stamp,
    string? HeadSha,
    string? BaseSha,
    int? Iteration,
    int? ThreadCount,
    int? CommentCount,
    DateTimeOffset? NewestActivityAt,
    DateTimeOffset? OverviewReadAt,
    DateTimeOffset? ThreadsReadAt)
{
    internal static PullRequestViewStateResponse From(PullRequestViewState state) =>
        new(
            state.Source,
            state.LiveFailure,
            state.Stamp,
            state.Revision.HeadSha,
            state.Revision.BaseSha,
            state.Revision.Iteration,
            state.Threads?.ThreadCount,
            state.Threads?.CommentCount,
            state.Threads?.NewestActivityAt,
            state.OverviewReadAt,
            state.ThreadsReadAt);
}

/// <summary>The revision of a pull request.</summary>
/// <param name="Key">The key of the revision, which a diff request names in <c>revision</c>.</param>
/// <param name="HeadSha">The head commit.</param>
/// <param name="BaseSha">The commit of the target branch that the pull request is compared with.</param>
/// <param name="Iteration">The Azure DevOps iteration; null for the other providers.</param>
public sealed record PullRequestViewRevisionResponse(string Key, string? HeadSha, string? BaseSha, int? Iteration)
{
    internal static PullRequestViewRevisionResponse From(PullRequestViewRevision revision) =>
        new(revision.Key, revision.HeadSha, revision.BaseSha, revision.Iteration);
}

/// <summary>
///     The changed files of a pull request in one client. The fields of a file keep the names of the retained files, so
///     the console renders live and retained files alike.
/// </summary>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy answered, and
///     <c>unavailable</c> when ProPR could not read live.
/// </param>
/// <param name="ReadAt">When the provider was read, or null.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, for example that GitLab left out part of the changes, or null.</param>
/// <param name="Revision">The revision that the files belong to, or null when ProPR could not read live.</param>
/// <param name="CompareTo">The head commit of the earlier revision that the files are compared with, or null.</param>
/// <param name="LastReviewedHeadSha">
///     The head commit of the newest completed ProPR review of the pull request in the client, which <c>compareTo</c>
///     takes to show the changes since that review, or null when the client has no completed review of it.
/// </param>
/// <param name="Files">The changed files in the order of the provider.</param>
/// <param name="Commit">
///     The commit of the pull request whose changes the files are, as the request named it in <c>commit</c>, or null for the
///     changes of the pull request.
/// </param>
/// <param name="CommitParent">
///     The first parent of <c>commit</c>, which the changes of the commit are compared with, or null without a commit or when
///     ProPR could not read live.
/// </param>
public sealed record PullRequestViewFilesResponse(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevisionResponse? Revision,
    string? CompareTo,
    string? LastReviewedHeadSha,
    IReadOnlyList<PullRequestViewFileResponse> Files,
    string? Commit,
    string? CommitParent)
{
    internal static PullRequestViewFilesResponse From(PullRequestViewFilesContent content)
    {
        var revision = content.LiveFailure is null ? PullRequestViewRevisionResponse.From(content.Revision) : null;
        return new PullRequestViewFilesResponse(
            content.Source,
            content.ReadAt,
            content.LiveFailure,
            content.LiveFailureMessage,
            revision,
            content.CompareTo,
            content.LastReviewedHeadSha,
            content.Files
                .Select(file => new PullRequestViewFileResponse(
                    file.Path,
                    file.OriginalPath,
                    PullRequestViewChangeTypes.Name(file.ChangeType),
                    content.Revision.Key,
                    file.Additions,
                    file.Deletions))
                .ToList(),
            content.Commit,
            content.CommitParent);
    }
}

/// <summary>A changed file of a pull request.</summary>
/// <param name="FilePath">The path of the file at the head; for a deleted file, its path at the base.</param>
/// <param name="OriginalPath">The path of a renamed file at the base, or null.</param>
/// <param name="ChangeType"><c>Added</c>, <c>Modified</c>, <c>Deleted</c> or <c>Renamed</c>.</param>
/// <param name="RevisionKey">The key of the revision of the file list, which a diff request names in <c>revision</c>.</param>
/// <param name="Additions">The number of added lines, or null when the provider lists no line counts, as Azure DevOps.</param>
/// <param name="Deletions">The number of deleted lines, or null when the provider lists no line counts, as Azure DevOps.</param>
public sealed record PullRequestViewFileResponse(
    string FilePath,
    string? OriginalPath,
    string ChangeType,
    string RevisionKey,
    int? Additions,
    int? Deletions);

/// <summary>
///     The diff of one changed file of a pull request in one client. The fields keep the names of the diff of a review
///     job, so the console renders live and retained diffs alike.
/// </summary>
/// <param name="FilePath">The path of the file.</param>
/// <param name="OriginalPath">The path of a renamed file at the base, or null.</param>
/// <param name="ChangeType"><c>Added</c>, <c>Modified</c>, <c>Deleted</c> or <c>Renamed</c>, or null when ProPR could not read live.</param>
/// <param name="UnifiedDiff">The diff in unified format with file headers, or null when it is not available.</param>
/// <param name="IsBinary">Whether the file is binary and has no diff.</param>
/// <param name="Availability">
///     <c>Available</c>, <c>Binary</c>, or <c>ProviderUnavailable</c> when the provider returns no diff for the file or
///     ProPR could not read live.
/// </param>
/// <param name="AvailabilityMessage">Why the diff is not available, or null.</param>
/// <param name="Additions">The number of added lines, or null when the diff is not available.</param>
/// <param name="Deletions">The number of deleted lines, or null when the diff is not available.</param>
/// <param name="RevisionKey">The key of the revision of the diff, or null when ProPR could not read live.</param>
/// <param name="CompareTo">The head commit of the earlier revision that the diff is compared with, or null.</param>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy answered, and
///     <c>unavailable</c> when ProPR could not read live.
/// </param>
/// <param name="ReadAt">When the provider was read, or null.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="Commit">
///     The commit of the pull request whose change of the file the diff shows against its first parent, or null for the
///     diff of the pull request.
/// </param>
public sealed record PullRequestViewFileDiffResponse(
    string FilePath,
    string? OriginalPath,
    string? ChangeType,
    string? UnifiedDiff,
    bool IsBinary,
    string Availability,
    string? AvailabilityMessage,
    int? Additions,
    int? Deletions,
    string? RevisionKey,
    string? CompareTo,
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? Commit)
{
    internal static PullRequestViewFileDiffResponse From(PullRequestViewFileDiffContent content, string path)
    {
        if (content.Diff is not { } diff)
        {
            return new PullRequestViewFileDiffResponse(
                path, null, null, null, false, FileDiffAvailability.ProviderUnavailable, content.LiveFailureMessage, null, null, null,
                content.CompareTo, content.Source, content.ReadAt, content.LiveFailure, content.Commit);
        }

        return new PullRequestViewFileDiffResponse(
            diff.Path,
            diff.OriginalPath,
            PullRequestViewChangeTypes.Name(diff.ChangeType),
            diff.UnifiedDiff,
            diff.Availability == FileDiffAvailability.Binary,
            diff.Availability,
            diff.Message,
            diff.Additions,
            diff.Deletions,
            content.Revision.Key,
            content.CompareTo,
            content.Source,
            content.ReadAt,
            null,
            content.Commit);
    }
}

/// <summary>The answer when a diff request names a revision that is no longer the current revision of the pull request.</summary>
/// <param name="Error">What the caller needs to do.</param>
/// <param name="Code">Always <c>revision_changed</c>.</param>
/// <param name="Revision">The current revision of the pull request.</param>
public sealed record PullRequestViewRevisionChangedResponse(string Error, string Code, PullRequestViewRevisionResponse Revision);

// The names of the change types, as the diffs of review jobs and the retained files name them.
internal static class PullRequestViewChangeTypes
{
    internal static string Name(ChangeType changeType) => changeType switch
    {
        ChangeType.Add => "Added",
        ChangeType.Delete => "Deleted",
        ChangeType.Rename => "Renamed",
        _ => "Modified",
    };
}

/// <summary>The answer of the PR view when a request fails with 400 or 404.</summary>
/// <param name="Error">What went wrong, and what the caller needs to do.</param>
public sealed record PullRequestViewErrorResponse(string Error);

/// <summary>The answer when a refresh of the same copy follows the previous one too soon.</summary>
/// <param name="Error">What the caller needs to do.</param>
/// <param name="Code">Always <c>refresh_too_soon</c>.</param>
/// <param name="RetryAfterSeconds">The seconds after which the caller refreshes again, as in the Retry-After header.</param>
public sealed record PullRequestViewRefreshRefusedResponse(string Error, string Code, int RetryAfterSeconds);

/// <summary>The coordinates of a pull request in one client, as a store of the client records them.</summary>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
public sealed record PullRequestViewCoordinatesResponse(string ProviderScopePath, string ProviderProjectKey, string RepositoryId);

/// <summary>A review job of a pull request with its client.</summary>
/// <param name="ClientId">The client of the job.</param>
/// <param name="JobId">The review job.</param>
/// <param name="Status">The status of the job.</param>
/// <param name="SubmittedAt">When the job was submitted.</param>
/// <param name="CompletedAt">When the job reached a terminal status.</param>
/// <param name="FindingCount">How many findings the result of the job holds, or null when the job has no result.</param>
/// <param name="TotalInputTokens">The input tokens of the job.</param>
/// <param name="TotalOutputTokens">The output tokens of the job.</param>
/// <param name="TokenBreakdown">The tokens of the job by connection category and model.</param>
/// <param name="TotalEstimatedCostUsd">The estimated cost of the job.</param>
/// <param name="CostIsApproximate">Whether part of the spend of the job had no known price.</param>
/// <param name="HasProtocol">
///     Whether the job page can show a protocol of the job: the job recorded protocol rows, or it took over reviewed files
///     of an earlier attempt, whose protocol the job page shows as inherited. A job that ended before it reached its first
///     file has none, so the Reviews tab links no protocol for it.
/// </param>
public sealed record PullRequestViewJobResponse(
    Guid ClientId,
    Guid JobId,
    JobStatus Status,
    DateTimeOffset SubmittedAt,
    DateTimeOffset? CompletedAt,
    int? FindingCount,
    long? TotalInputTokens,
    long? TotalOutputTokens,
    IReadOnlyList<TokenBreakdownEntry> TokenBreakdown,
    decimal? TotalEstimatedCostUsd,
    bool CostIsApproximate,
    bool HasProtocol);

/// <summary>A thread pass of a pull request with its client.</summary>
/// <param name="ClientId">The client of the pass.</param>
/// <param name="ThreadPassId">The pass and its trace.</param>
/// <param name="Status">The status of the pass.</param>
/// <param name="CreatedAt">When the pass was queued.</param>
/// <param name="CompletedAt">When the pass reached a terminal status.</param>
/// <param name="ThreadCount">How many threads the pass acted on.</param>
/// <param name="TotalInputTokens">The input tokens of the pass.</param>
/// <param name="TotalOutputTokens">The output tokens of the pass.</param>
/// <param name="TotalEstimatedCostUsd">The estimated cost of the pass.</param>
/// <param name="CostIsApproximate">Whether part of the spend of the pass had no known price.</param>
/// <param name="ErrorMessage">Why the last attempt failed.</param>
/// <param name="BudgetBlockScope">The budget scope that blocked the pass.</param>
/// <param name="BudgetBlockCapKind">Whether the cap that blocked the pass was soft or hard.</param>
/// <param name="BudgetBlockThresholdUsd">The cap the blocked scope was measured against.</param>
/// <param name="BudgetBlockSpentUsd">What the blocked scope had already spent.</param>
/// <param name="HasProtocol">
///     Whether the pass recorded a protocol. A pass that failed before it evaluated a thread has none, so the Reviews tab
///     links no protocol for it.
/// </param>
public sealed record PullRequestViewThreadPassResponse(
    Guid ClientId,
    Guid ThreadPassId,
    ThreadPassJobStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    int ThreadCount,
    long TotalInputTokens,
    long TotalOutputTokens,
    decimal? TotalEstimatedCostUsd,
    bool CostIsApproximate,
    string? ErrorMessage,
    BudgetScopeKind? BudgetBlockScope,
    BudgetCapKind? BudgetBlockCapKind,
    decimal? BudgetBlockThresholdUsd,
    decimal? BudgetBlockSpentUsd,
    bool HasProtocol);

/// <summary>The name of a client in the Reviews tab.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
public sealed record PullRequestViewClientNameResponse(Guid ClientId, string ClientName);

/// <summary>The memory records of a pull request in one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="OriginatedMemoryCount">How many memory records originated from resolved threads of the pull request.</param>
/// <param name="OriginatedMemories">The newest of these records.</param>
/// <param name="ContributedMemoryCount">How many records of other pull requests contributed to the reviews of the client.</param>
/// <param name="ContributedMemories">The contributing records that still exist.</param>
/// <param name="ContributionsLimitedToNewestJobs">
///     The number of newest review jobs of the client whose protocols name the contributing records, when the client has
///     more review jobs of the pull request; null when the contributing records come from every review job.
/// </param>
public sealed record PullRequestViewMemoriesResponse(
    Guid ClientId,
    int OriginatedMemoryCount,
    IReadOnlyList<ThreadMemorySummaryDto> OriginatedMemories,
    int ContributedMemoryCount,
    IReadOnlyList<ContributingMemorySummaryDto> ContributedMemories,
    int? ContributionsLimitedToNewestJobs);

/// <summary>The review jobs and thread passes of a pull request in every client the caller may read.</summary>
/// <param name="Clients">The clients with a job or a pass of the pull request, ordered by name.</param>
/// <param name="TotalJobs">How many review jobs these clients have for the pull request.</param>
/// <param name="TotalInputTokens">The input tokens of all these jobs.</param>
/// <param name="TotalOutputTokens">The output tokens of all these jobs.</param>
/// <param name="AggregatedTokenBreakdown">The tokens of all these jobs by connection category and model.</param>
/// <param name="BreakdownConsistent">Whether the breakdown of every job adds up to the tokens that the job recorded.</param>
/// <param name="TotalEstimatedCostUsd">The estimated cost of all these jobs, or null when no spend was priced.</param>
/// <param name="CostIsApproximate">Whether part of the spend had no known price.</param>
/// <param name="Page">The page of review jobs.</param>
/// <param name="PageSize">The size of a page.</param>
/// <param name="Jobs">The review jobs of the page, newest first.</param>
/// <param name="ThreadPasses">The newest 50 thread passes, newest first.</param>
/// <param name="TotalThreadPasses">How many thread passes these clients have for the pull request, listed or not.</param>
/// <param name="ThreadPassTotalEstimatedCostUsd">The estimated cost of all these thread passes, or null when no spend was priced.</param>
/// <param name="ThreadPassCostIsApproximate">Whether part of the spend of the passes had no known price.</param>
/// <param name="Memories">The memory records of the requested client, or null when no client was requested.</param>
public sealed record PullRequestViewReviewsResponse(
    IReadOnlyList<PullRequestViewClientNameResponse> Clients,
    int TotalJobs,
    long TotalInputTokens,
    long TotalOutputTokens,
    IReadOnlyList<TokenBreakdownEntry> AggregatedTokenBreakdown,
    bool BreakdownConsistent,
    decimal? TotalEstimatedCostUsd,
    bool CostIsApproximate,
    int Page,
    int PageSize,
    IReadOnlyList<PullRequestViewJobResponse> Jobs,
    IReadOnlyList<PullRequestViewThreadPassResponse> ThreadPasses,
    int TotalThreadPasses,
    decimal? ThreadPassTotalEstimatedCostUsd,
    bool ThreadPassCostIsApproximate,
    PullRequestViewMemoriesResponse? Memories)
{
    internal static PullRequestViewReviewsResponse From(PullRequestViewReviews reviews, int page, int pageSize) =>
        new(
            reviews.Clients.Select(client => new PullRequestViewClientNameResponse(client.ClientId, client.ClientName)).ToList(),
            reviews.TotalJobs,
            reviews.TotalInputTokens,
            reviews.TotalOutputTokens,
            reviews.AggregatedTokenBreakdown,
            reviews.BreakdownConsistent,
            reviews.TotalEstimatedCostUsd,
            reviews.CostIsApproximate,
            page,
            pageSize,
            reviews.Jobs.Select(job => new PullRequestViewJobResponse(
                job.ClientId,
                job.Summary.JobId,
                job.Summary.Status,
                job.Summary.SubmittedAt,
                job.Summary.CompletedAt,
                job.Summary.FindingCount,
                job.Summary.TotalInputTokens,
                job.Summary.TotalOutputTokens,
                job.Summary.TokenBreakdown,
                job.Summary.TotalEstimatedCostUsd,
                job.Summary.CostIsApproximate,
                job.HasProtocol)).ToList(),
            reviews.ThreadPasses.Select(pass => new PullRequestViewThreadPassResponse(
                pass.ClientId,
                pass.Summary.ThreadPassId,
                pass.Summary.Status,
                pass.Summary.CreatedAt,
                pass.Summary.CompletedAt,
                pass.Summary.ThreadCount,
                pass.Summary.TotalInputTokens,
                pass.Summary.TotalOutputTokens,
                pass.Summary.TotalEstimatedCostUsd,
                pass.Summary.CostIsApproximate,
                pass.Summary.ErrorMessage,
                pass.Summary.BudgetBlockScope,
                pass.Summary.BudgetBlockCapKind,
                pass.Summary.BudgetBlockThresholdUsd,
                pass.Summary.BudgetBlockSpentUsd,
                pass.HasProtocol)).ToList(),
            reviews.TotalThreadPasses,
            reviews.ThreadPassTotalEstimatedCostUsd,
            reviews.ThreadPassCostIsApproximate,
            reviews.Memories is { } memories
                ? new PullRequestViewMemoriesResponse(
                    memories.ClientId,
                    memories.Memories.OriginatedMemoryCount,
                    memories.Memories.OriginatedMemories,
                    memories.Memories.ContributedMemoryCount,
                    memories.Memories.ContributedMemories,
                    memories.ContributionsLimitedToNewestJobs)
                : null);
}

/// <summary>The iterations or commits of a pull request in one client.</summary>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy answered, and
///     <c>unavailable</c> when ProPR could not read live.
/// </param>
/// <param name="ReadAt">When the provider was read, or null.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, or null.</param>
/// <param name="Revision">The current revision of the pull request, or null when ProPR could not read live.</param>
/// <param name="Revisions">
///     The iterations of an Azure DevOps pull request or the commits of a GitHub, GitLab or Forgejo pull request, newest
///     first and at most 250. The file list accepts the head commit of each in <c>compareTo</c>.
/// </param>
/// <param name="Truncated">Whether the pull request has more revisions than the list holds.</param>
public sealed record PullRequestViewRevisionsResponse(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevisionResponse? Revision,
    IReadOnlyList<PullRequestViewRevisionEntryResponse> Revisions,
    bool Truncated)
{
    internal static PullRequestViewRevisionsResponse From(PullRequestViewRevisionsContent content) =>
        new(
            content.Source,
            content.ReadAt,
            content.LiveFailure,
            content.LiveFailureMessage,
            content.LiveFailure is null ? PullRequestViewRevisionResponse.From(content.Revision) : null,
            content.Revisions
                .Select(revision => new PullRequestViewRevisionEntryResponse(
                    revision.HeadSha, revision.Iteration, revision.Title, revision.Author, revision.CreatedAt))
                .ToList(),
            content.Truncated);
}

/// <summary>The commits of a pull request in one client.</summary>
/// <param name="Source">
///     <c>live</c> when this request read the provider, <c>copy</c> when the temporary copy answered, and
///     <c>unavailable</c> when ProPR could not read live.
/// </param>
/// <param name="ReadAt">When the provider was read, or null.</param>
/// <param name="LiveFailure">Why ProPR could not read live, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, or null.</param>
/// <param name="Revision">The current revision of the pull request, or null when ProPR could not read live.</param>
/// <param name="Commits">
///     The commits in the order of the provider, at most <c>limit</c>: GitHub lists the oldest commit first, Azure DevOps,
///     GitLab and Forgejo the newest. The file list and the diff accept each commit in <c>commit</c>.
/// </param>
/// <param name="Truncated">Whether the pull request has more commits than the list holds.</param>
/// <param name="Limit">The number of commits that the list holds at most.</param>
public sealed record PullRequestViewCommitsResponse(
    PullRequestViewContentSource Source,
    DateTimeOffset? ReadAt,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    PullRequestViewRevisionResponse? Revision,
    IReadOnlyList<PullRequestViewCommitResponse> Commits,
    bool Truncated,
    int Limit)
{
    internal static PullRequestViewCommitsResponse From(PullRequestViewCommitsContent content) =>
        new(
            content.Source,
            content.ReadAt,
            content.LiveFailure,
            content.LiveFailureMessage,
            content.LiveFailure is null ? PullRequestViewRevisionResponse.From(content.Revision) : null,
            content.Commits
                .Select(commit => new PullRequestViewCommitResponse(
                    commit.Sha,
                    commit.Parents,
                    PullRequestViewCommitResponse.SubjectOf(commit.Message),
                    commit.Message,
                    commit.MessageTruncated,
                    commit.AuthorName,
                    commit.AuthoredAt))
                .ToList(),
            content.Truncated,
            PullRequestViewCommits.MaxCommits);
}

/// <summary>A commit of a pull request.</summary>
/// <param name="Sha">The full hash of the commit.</param>
/// <param name="Parents">
///     The full hashes of the parent commits, the first parent first; empty when the provider lists no parents, as Azure
///     DevOps and GitLab do. A commit with more than one parent is a merge commit.
/// </param>
/// <param name="Subject">The first line of the commit message, or null for an empty message.</param>
/// <param name="Message">The whole commit message, or null.</param>
/// <param name="MessageTruncated">Whether the provider shortened the message, as Azure DevOps does with long messages.</param>
/// <param name="AuthorName">The name of the author, or null.</param>
/// <param name="AuthoredAt">When the author made the commit, or null.</param>
public sealed record PullRequestViewCommitResponse(
    string Sha,
    IReadOnlyList<string> Parents,
    string? Subject,
    string? Message,
    bool MessageTruncated,
    string? AuthorName,
    DateTimeOffset? AuthoredAt)
{
    internal static string? SubjectOf(string? message)
    {
        var subject = message?.Split('\n', 2)[0].Trim();
        return string.IsNullOrEmpty(subject) ? null : subject;
    }
}

/// <summary>An iteration or a commit of a pull request.</summary>
/// <param name="HeadSha">The commit; for an Azure DevOps iteration, its head commit.</param>
/// <param name="Iteration">The number of the Azure DevOps iteration; null for the other providers.</param>
/// <param name="Title">The first line of the commit message or the description of the iteration, or null.</param>
/// <param name="Author">The name of the author, or null.</param>
/// <param name="CreatedAt">When the commit was made or the iteration was created, or null.</param>
public sealed record PullRequestViewRevisionEntryResponse(string HeadSha, int? Iteration, string? Title, string? Author, DateTimeOffset? CreatedAt);

/// <summary>The files that the calling user marked as reviewed on a pull request in one client.</summary>
/// <param name="Revision">The current revision of the pull request, or null when ProPR did not read it.</param>
/// <param name="LastMarkedHeadSha">
///     The head commit of the newest mark that is not at the current head, which the file list takes in
///     <c>compareTo</c> to show the changes since the last review of the user, or null.
/// </param>
/// <param name="LiveFailure">Why ProPR could not read the current revision or a comparison, or null.</param>
/// <param name="LiveFailureMessage">What failed in the live read, or null.</param>
/// <param name="Marks">The marks, ordered by path.</param>
public sealed record PullRequestReviewMarksResponse(
    PullRequestViewRevisionResponse? Revision,
    string? LastMarkedHeadSha,
    PullRequestViewLiveFailure? LiveFailure,
    string? LiveFailureMessage,
    IReadOnlyList<PullRequestReviewMarkResponse> Marks)
{
    internal static PullRequestReviewMarksResponse From(PullRequestReviewMarksContent content) =>
        new(
            content.Revision.HeadSha is null ? null : PullRequestViewRevisionResponse.From(content.Revision),
            content.LastMarkedHeadSha,
            content.LiveFailure,
            content.LiveFailureMessage,
            content.Marks.Select(mark => new PullRequestReviewMarkResponse(mark.FilePath, mark.HeadSha, mark.MarkedAt, mark.Status)).ToList());
}

/// <summary>A file that the calling user marked as reviewed.</summary>
/// <param name="FilePath">The path of the file at the head commit of the mark.</param>
/// <param name="HeadSha">The head commit of the revision at which the user marked the file.</param>
/// <param name="MarkedAt">When the user marked the file.</param>
/// <param name="Status">
///     <c>valid</c> when the mark is at the current head, when the pull request changes the file in the same way as at the
///     head commit of the mark, or, for a provider without diff versions, when the file did not change since that commit;
///     <c>outdated</c> otherwise and when ProPR could not read the file list or compare the two commits.
/// </param>
public sealed record PullRequestReviewMarkResponse(string FilePath, string HeadSha, DateTimeOffset MarkedAt, PullRequestReviewMarkStatus Status);

/// <summary>A change of the reviewed marks of the calling user on a pull request.</summary>
/// <param name="HeadSha">The head commit of the file list that the user marked the files in, as its <c>revision.headSha</c>.</param>
/// <param name="Files">The files to mark or unmark, each once.</param>
public sealed record PullRequestReviewMarksRequest(string? HeadSha, IReadOnlyList<PullRequestReviewMarkChangeRequest>? Files);

/// <summary>A file to mark as reviewed or to unmark.</summary>
/// <param name="Path">The path of the file, as the file list gives it in <c>filePath</c>.</param>
/// <param name="Reviewed">True to mark the file as reviewed, false to remove its mark.</param>
public sealed record PullRequestReviewMarkChangeRequest(string? Path, bool Reviewed);
