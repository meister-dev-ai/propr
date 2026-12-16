// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Support;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <summary>Reads a GitHub pull request live for the PR view, with the credentials of the connection the target names.</summary>
/// <remarks>
///     <para>
///         The conversation combines three sources: the review threads through GraphQL, the issue comments of the pull
///         request, and the reviews. A review becomes a review summary when the reviewer wrote a body or when it approved,
///         requested changes or was dismissed. A review without a body that only carries line comments is left out, because
///         its comments appear in the review threads. GitHub returns no system events through these sources.
///     </para>
///     <para>
///         A review thread is read with all its comments: the query of the threads returns the first 100 comments of each
///         thread, and a thread with more comments is read further by its node. The status of a review thread is
///         <c>Fixed</c> when it is resolved and <c>Active</c> otherwise, as in the threads that ProPR retains.
///     </para>
///     <para>
///         GitHub numbers issue comments and review comments in separate collections, so an issue comment and a review
///         comment of one pull request can carry the same identifier. The posted-comment provenance holds no kind, but it
///         holds the thread of each comment: ProPR records a review comment with the node id of its review thread, or
///         without a thread when it could not resolve one, and a reply to an issue comment with the numeric identifier of
///         that issue comment. The reader therefore matches the review threads against the rows without a numeric thread
///         and the issue comments against the rows with one.
///     </para>
///     <para>
///         GraphQL names a GitHub App by its slug, and the REST API by the slug with the suffix <c>[bot]</c>. The reader
///         writes every bot login with the suffix, so that the account of a GitHub App connection matches its comments in
///         every source.
///     </para>
/// </remarks>
internal sealed partial class GitHubPullRequestViewReader(
    GitHubConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory,
    ILogger<GitHubPullRequestViewReader> logger) : IPullRequestViewReader
{
    private const string ReviewThreadsQuery =
        "query ViewReviewThreads($owner: String!, $name: String!, $number: Int!, $after: String) { repository(owner: $owner, name: $name) { databaseId pullRequest(number: $number) { reviewThreads(first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { id isResolved path line startLine diffSide startDiffSide comments(first: 100) { pageInfo { hasNextPage endCursor } nodes { databaseId body createdAt publishedAt lastEditedAt author { __typename login } } } } } } } }";

    private const string ReviewThreadCommentsQuery =
        "query ViewReviewThreadComments($id: ID!, $after: String) { node(id: $id) { ... on PullRequestReviewThread { comments(first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { databaseId body createdAt publishedAt lastEditedAt author { __typename login } } } } } }";

    private const string ClosingIssuesQuery =
        "query ViewLinkedIssues($owner: String!, $name: String!, $number: Int!, $after: String) { repository(owner: $owner, name: $name) { databaseId pullRequest(number: $number) { closingIssuesReferences(first: 100, after: $after) { pageInfo { hasNextPage endCursor } nodes { number title state url } } } } }";

    private const string BotSuffix = "[bot]";

    // The overview and the conversation of one view request run in one scoped instance. The verification reads the
    // connection and, for a token, the account from GitHub, so it runs once per connection in that instance.
    private readonly Dictionary<(Guid ClientId, Guid ConnectionId, string ScopePath), GitHubConnectionVerifier.GitHubConnectionContext> _verified = [];
    private readonly Dictionary<(Guid ConnectionId, string RepositoryId, string ProjectKey), RepositoryPath> _paths = [];

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitHub;

    /// <inheritdoc />
    public async Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        var host = EnsureTarget(target);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(context, host, path, target.Number, ct).ConfigureAwait(false);
            var linkedItems = await this.ReadLinkedItemsAsync(context, host, path, target.Number, ct).ConfigureAwait(false);
            return new PullRequestViewLiveOverview(
                string.IsNullOrWhiteSpace(pullRequest.Title) ? $"Pull Request #{target.Number}" : pullRequest.Title,
                string.IsNullOrEmpty(pullRequest.Body) ? null : pullRequest.Body,
                MapState(pullRequest),
                string.IsNullOrWhiteSpace(pullRequest.User?.Login)
                    ? null
                    : new PullRequestIndexPerson(pullRequest.User.Login.Trim(), pullRequest.User.Login.Trim()),
                pullRequest.Head?.Ref,
                pullRequest.Base?.Ref,
                pullRequest.HtmlUrl,
                new PullRequestViewRevision(pullRequest.Head?.Sha, pullRequest.Base?.Sha),
                linkedItems);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the pull request.");
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewConversation> ReadConversationAsync(
        PullRequestViewTarget target,
        ThreadOwnershipResolver ownership,
        CancellationToken ct)
    {
        var host = EnsureTarget(target);
        ArgumentNullException.ThrowIfNull(ownership);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var number = target.Number.ToString(CultureInfo.InvariantCulture);

            // The REST collections are read by owner and name, which a rename can give to another repository. The review
            // threads are read last, and every page of them carries the numeric id of the repository, so a repository
            // that took over the name before or during the REST reads fails the read and its comments are never returned.
            var issueComments = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.GetRestPageAsync<IssueCommentResponse>(
                        context, host, $"{path.RestPath}/issues/{number}/comments", "conversation", page, pageSize, pageCt),
                    comment => comment.Id.ToString(CultureInfo.InvariantCulture),
                    $"GitHub's comments of pull request {number}",
                    ct,
                    maxPages: PullRequestViewPaging.MaxPages)
                .ConfigureAwait(false);
            var reviews = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.GetRestPageAsync<ReviewResponse>(
                        context, host, $"{path.RestPath}/pulls/{number}/reviews", "conversation", page, pageSize, pageCt),
                    review => review.Id.ToString(CultureInfo.InvariantCulture),
                    $"GitHub's reviews of pull request {number}",
                    ct,
                    maxPages: PullRequestViewPaging.MaxPages)
                .ConfigureAwait(false);
            var reviewThreads = await ProviderCursorPager.LoadAllAsync(
                    (cursor, pageCt) => this.GetReviewThreadPageAsync(context, host, path, target.Number, cursor, pageCt),
                    $"GitHub's review threads of pull request {number}",
                    ct,
                    PullRequestViewPaging.MaxPages)
                .ConfigureAwait(false);
            reviewThreads = await this.ReadRemainingCommentsAsync(context, host, reviewThreads, ct).ConfigureAwait(false);

            // GitHub names an author by login, and the verification of the connection resolved the login it posts as.
            ownership.ContributeIdentity(new ThreadOwnerIdentity(Login: context.AuthenticatedActorLogin));
            var threads = PullRequestViewOwnership.Mark(
                    reviewThreads.Select(ToReviewThread).OfType<PullRequestViewThread>().ToList(),
                    ownership.Restrict(row => !RecordsIssueComment(row)))
                .Threads
                .Concat(PullRequestViewOwnership.Mark(issueComments.Select(ToCommentThread).ToList(), ownership.Restrict(RecordsIssueComment)).Threads)
                .Concat(PullRequestViewOwnership.Mark(reviews.Where(IsSummary).Select(ToSummaryThread).ToList(), ownership).Threads)
                .OrderBy(thread => thread.Comments[0].PublishedAt ?? DateTimeOffset.MaxValue)
                .ThenBy(thread => thread.ThreadId, StringComparer.Ordinal)
                .ToList();
            return new PullRequestViewConversation(threads);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the conversation of the pull request.");
        }
    }

    private static ProviderHostRef EnsureTarget(PullRequestViewTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Provider != ScmProvider.GitHub)
        {
            throw new ArgumentException("The target does not name a GitHub pull request.", nameof(target));
        }

        if (target.Number <= 0)
        {
            throw new ArgumentException("The pull request number must be positive.", nameof(target));
        }

        return new ProviderHostRef(ScmProvider.GitHub, target.HostBaseUrl);
    }

    private async Task<GitHubConnectionVerifier.GitHubConnectionContext> VerifyAsync(
        PullRequestViewTarget target,
        ProviderHostRef host,
        CancellationToken ct)
    {
        var key = (target.ClientId, target.ConnectionId, target.ProviderScopePath);
        if (this._verified.TryGetValue(key, out var verified))
        {
            return verified;
        }

        try
        {
            verified = await connectionVerifier.VerifyAsync(
                    target.ClientId,
                    host,
                    new ReviewDiscoveryContext(target.ConnectionId, target.ProviderScopePath),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var failure = PullRequestViewVerificationFailures.Classify(ex);
            throw new PullRequestViewReadException(
                failure,
                failure switch
                {
                    PullRequestViewReadFailure.Throttled => "GitHub limited the rate of requests.",
                    PullRequestViewReadFailure.Refused => "The source control connection is unavailable for this pull request.",
                    _ => "GitHub could not verify the source control connection.",
                },
                ex);
        }

        this._verified[key] = verified;
        return verified;
    }

    // Reads the pull request and refuses an answer for another pull request or for another repository.
    private async Task<PullRequestResponse> ReadPullRequestAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        int number,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"{path.RestPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}"),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "pull request");
        var pullRequest = await ReadAsync<PullRequestResponse>(response, ct).ConfigureAwait(false);
        if (pullRequest.Number != number)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned another pull request.");
        }

        ThrowIfAnotherRepository(path, pullRequest.Base?.Repo?.Id);
        return pullRequest;
    }

    /// <summary>Returns the owner and the name of the repository of the target.</summary>
    /// <remarks>
    ///     The repository is named by its numeric id, by <c>owner/name</c>, or by its name below the owner of the project
    ///     coordinate. A numeric id is resolved through GitHub, because GitHub addresses pull requests by owner and name.
    /// </remarks>
    private async Task<RepositoryPath> ResolveRepositoryPathAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        var key = (target.ConnectionId, target.RepositoryId, target.ProviderProjectKey);
        if (this._paths.TryGetValue(key, out var known))
        {
            return known;
        }

        var repositoryId = target.RepositoryId.Trim();
        var parts = repositoryId.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        RepositoryPath path;
        if (parts.Length == 2)
        {
            path = new RepositoryPath(parts[0], parts[1]);
        }
        else if (repositoryId.Length > 0 && repositoryId.All(char.IsAsciiDigit))
        {
            using var request = await context.CreateAuthenticatedRequestAsync(
                    GitHubConnectionVerifier.BuildApiUri(host, $"/repositories/{repositoryId}"),
                    ct: ct)
                .ConfigureAwait(false);
            using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
            ThrowIfFailed(response, "repository");
            var repository = await ReadAsync<RepositoryResponse>(response, ct).ConfigureAwait(false);
            var fullName = repository.FullName?.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            path = fullName is { Length: 2 }
                ? new RepositoryPath(fullName[0], fullName[1], long.Parse(repositoryId, NumberStyles.None, CultureInfo.InvariantCulture))
                : throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned a repository without a full name.");
        }
        else if (parts.Length == 1 && !string.IsNullOrWhiteSpace(target.ProviderProjectKey))
        {
            path = new RepositoryPath(target.ProviderProjectKey.Trim(), parts[0]);
        }
        else
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The target names no GitHub repository.");
        }

        this._paths[key] = path;
        return path;
    }

    private async Task<ProviderCursorPager.CursorPage<ReviewThreadNode>> GetReviewThreadPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        int number,
        string? after,
        CancellationToken ct)
    {
        var payload = await this.PostGraphQlAsync<ReviewThreadsData>(
                context,
                host,
                ReviewThreadsQuery,
                new { owner = path.Owner, name = path.Name, number, after },
                ct)
            .ConfigureAwait(false);
        ThrowIfAnotherRepository(path, payload.Repository?.DatabaseId);
        var pullRequest = payload.Repository?.PullRequest
                          ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "GitHub does not know the pull request.");
        var connection = pullRequest.ReviewThreads;
        if (connection?.Nodes is null || connection.PageInfo is null)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned review threads without pages.");
        }

        return new ProviderCursorPager.CursorPage<ReviewThreadNode>(connection.Nodes, connection.PageInfo.HasNextPage, connection.PageInfo.EndCursor);
    }

    /// <summary>Reads the comments after the first page of every review thread that has more than one page of comments.</summary>
    private async Task<IReadOnlyList<ReviewThreadNode>> ReadRemainingCommentsAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        IReadOnlyList<ReviewThreadNode> threads,
        CancellationToken ct)
    {
        var complete = new List<ReviewThreadNode>(threads.Count);
        foreach (var thread in threads)
        {
            if (thread.Comments?.PageInfo is not { HasNextPage: true } pageInfo || thread.Id is not { } threadId || string.IsNullOrWhiteSpace(threadId))
            {
                complete.Add(thread);
                continue;
            }

            if (pageInfo.EndCursor is not { Length: > 0 } firstEnd)
            {
                throw new PullRequestViewReadException(
                    PullRequestViewReadFailure.Failed, "GitHub returned the comments of a review thread without the cursor of the next page.");
            }

            var remaining = await ProviderCursorPager.LoadAllAsync(
                    (cursor, pageCt) => this.GetThreadCommentPageAsync(context, host, threadId, cursor ?? firstEnd, pageCt),
                    $"GitHub's comments of review thread {threadId}",
                    ct,
                    PullRequestViewPaging.MaxPages)
                .ConfigureAwait(false);
            complete.Add(thread with { Comments = new ReviewCommentConnection(null, [.. thread.Comments.Nodes ?? [], .. remaining]) });
        }

        return complete;
    }

    private async Task<ProviderCursorPager.CursorPage<ReviewCommentNode>> GetThreadCommentPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string threadId,
        string after,
        CancellationToken ct)
    {
        var payload = await this.PostGraphQlAsync<ThreadCommentsData>(context, host, ReviewThreadCommentsQuery, new { id = threadId, after }, ct)
            .ConfigureAwait(false);
        var comments = payload.Node?.Comments;
        if (comments?.Nodes is null || comments.PageInfo is null)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned the comments of a review thread without pages.");
        }

        return new ProviderCursorPager.CursorPage<ReviewCommentNode>(comments.Nodes, comments.PageInfo.HasNextPage, comments.PageInfo.EndCursor);
    }

    // ProPR records a reply to an issue comment under the numeric identifier of that issue comment, and a review comment
    // under the node id of its review thread or under no thread.
    private static bool RecordsIssueComment(PostedCommentOriginRow row) =>
        long.TryParse(row.ProviderThreadId, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private async Task<ProviderRestPager.RestPage<T>> GetRestPageAsync<T>(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string path,
        string what,
        int page,
        int pageSize,
        CancellationToken ct)
        where T : class
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(
                    host,
                    path,
                    string.Create(CultureInfo.InvariantCulture, $"per_page={pageSize}&page={page}")),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        ThrowIfFailed(response, what);
        var items = await ReadAsync<IReadOnlyList<T>>(response, ct).ConfigureAwait(false);
        return new ProviderRestPager.RestPage<T>(items, GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    /// <summary>
    ///     Reads every page of the issues the pull request closes; a failed read yields none, because the overview stays
    ///     usable without them. A page for another repository than the target fails the read, so the overview shows no
    ///     issue of a repository that took over the name of the target.
    /// </summary>
    private async Task<IReadOnlyList<PullRequestViewLinkedItem>> ReadLinkedItemsAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        int number,
        CancellationToken ct)
    {
        try
        {
            var issues = await ProviderCursorPager.LoadAllAsync(
                    (cursor, pageCt) => this.GetClosingIssuesPageAsync(context, host, path, number, cursor, pageCt),
                    $"GitHub's closing issues of pull request {number.ToString(CultureInfo.InvariantCulture)}",
                    ct)
                .ConfigureAwait(false);
            return issues
                .Where(issue => issue.Number > 0)
                .Select(issue =>
                {
                    var key = issue.Number.ToString(CultureInfo.InvariantCulture);
                    return new PullRequestViewLinkedItem(
                        key,
                        "Issue",
                        string.IsNullOrWhiteSpace(issue.Title) ? $"Issue #{key}" : issue.Title,
                        GitHubLinkedItemProvider.NormalizeState(issue.State),
                        issue.Url);
                })
                .ToList()
                .AsReadOnly();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLinkedItemsFailed(logger, number, ex);
            return [];
        }
    }

    private async Task<ProviderCursorPager.CursorPage<ClosingIssueNode>> GetClosingIssuesPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        int number,
        string? after,
        CancellationToken ct)
    {
        var payload = await this.PostGraphQlAsync<ClosingIssuesData>(
                context,
                host,
                ClosingIssuesQuery,
                new { owner = path.Owner, name = path.Name, number, after },
                ct)
            .ConfigureAwait(false);
        ThrowIfAnotherRepository(path, payload.Repository?.DatabaseId);
        var connection = payload.Repository?.PullRequest?.ClosingIssuesReferences;
        if (connection?.Nodes is null || connection.PageInfo is null)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned the closing issues without pages.");
        }

        return new ProviderCursorPager.CursorPage<ClosingIssueNode>(connection.Nodes, connection.PageInfo.HasNextPage, connection.PageInfo.EndCursor);
    }

    private async Task<TData> PostGraphQlAsync<TData>(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string query,
        object variables,
        CancellationToken ct)
        where TData : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GitHubConnectionVerifier.BuildGraphQlUri(host))
        {
            Content = JsonContent.Create(new { query, variables }),
        };
        await context.AuthorizeRequestAsync(request, ct).ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "GraphQL");
        var payload = await ReadAsync<GraphQlResponse<TData>>(response, ct).ConfigureAwait(false);
        if (payload.Errors is { Count: > 0 } errors)
        {
            var types = errors.Select(error => error.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
            throw types.Contains("NOT_FOUND")
                ? new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "GitHub does not know the pull request.")
                : types.Contains("RATE_LIMITED")
                    ? new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "GitHub limited the rate of requests.")
                    : types.Contains("FORBIDDEN")
                        ? new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "GitHub refused the read to the source control connection.")
                        : new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub answered the query with errors.");
        }

        return payload.Data ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub answered the query without data.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        await httpClientFactory.CreateClient("GitHubProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

    private static void ThrowIfFailed(HttpResponseMessage response, string what)
    {
        if (GitHubReadFailures.IsThrottled(response))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "GitHub limited the rate of requests.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "GitHub refused the read to the source control connection.");
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "GitHub does not know the pull request or the repository.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed,
                string.Create(CultureInfo.InvariantCulture, $"GitHub answered the {what} request with status {(int)response.StatusCode}."));
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false)
                   ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned an empty answer.");
        }
        catch (JsonException exception)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned an answer that could not be read.", exception);
        }
    }

    private static PullRequestViewReadException MapFailure(Exception exception, string message)
    {
        if (exception is PullRequestViewReadException read)
        {
            return read;
        }

        if (ProviderThrottleSignal.IsThrottled(exception))
        {
            return new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "GitHub limited the rate of requests.", exception);
        }

        if (ProviderReadFailures.DeniedStatus(exception) is not null)
        {
            return new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "GitHub refused the read to the source control connection.", exception);
        }

        return new PullRequestViewReadException(PullRequestViewReadFailure.Failed, message, exception);
    }

    private static CodeReviewState MapState(PullRequestResponse pullRequest)
    {
        if (pullRequest.MergedAt is not null)
        {
            return CodeReviewState.Merged;
        }

        if (!string.Equals(pullRequest.State, "open", StringComparison.OrdinalIgnoreCase))
        {
            return CodeReviewState.Closed;
        }

        return pullRequest.Draft ? CodeReviewState.Draft : CodeReviewState.Open;
    }

    private static PullRequestViewThread? ToReviewThread(ReviewThreadNode thread)
    {
        if (string.IsNullOrWhiteSpace(thread.Id))
        {
            return null;
        }

        var comments = (thread.Comments?.Nodes ?? [])
            .Where(comment => comment.DatabaseId is > 0)
            .Select(comment => Comment(
                comment.DatabaseId!.Value.ToString(CultureInfo.InvariantCulture),
                AuthorLogin(comment.Author),
                comment.PublishedAt ?? comment.CreatedAt,
                comment.LastEditedAt,
                comment.Body))
            .ToList();
        if (comments.Count == 0)
        {
            return null;
        }

        var path = string.IsNullOrWhiteSpace(thread.Path) ? null : thread.Path;
        var oldSide = IsLeft(thread.DiffSide);
        return new PullRequestViewThread(
            thread.Id,
            thread.Id,
            path is null ? PullRequestViewThreadKind.General : PullRequestViewThreadKind.File,
            path,
            path is null || oldSide ? null : thread.Line,
            thread.IsResolved == true ? "Fixed" : "Active",
            comments.Select(comment => comment.EditedAt ?? comment.PublishedAt).Max(),
            comments,
            OldLine: path is not null && oldSide ? thread.Line : null,
            StartLine: path is null ? null : StartLineOnSide(thread));
    }

    private static PullRequestViewThread ToCommentThread(IssueCommentResponse comment)
    {
        var id = comment.Id.ToString(CultureInfo.InvariantCulture);
        var edited = comment.UpdatedAt is { } updated && comment.CreatedAt is { } created && updated > created ? updated : (DateTimeOffset?)null;
        return new PullRequestViewThread(
            $"comment-{id}",
            null,
            PullRequestViewThreadKind.General,
            null,
            null,
            null,
            comment.UpdatedAt ?? comment.CreatedAt,
            [Comment(id, NormalizeLogin(comment.User?.Login), comment.CreatedAt, edited, comment.Body)]);
    }

    private static bool IsSummary(ReviewResponse review) =>
        review.SubmittedAt is not null &&
        (!string.IsNullOrWhiteSpace(review.Body) || review.State is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED");

    private static PullRequestViewThread ToSummaryThread(ReviewResponse review)
    {
        // GitHub has no thread for a review, so the summary carries no provider thread id. The account of the reviewer
        // then decides its ownership, and a review id cannot match a thread id of a publication receipt.
        var id = review.Id.ToString(CultureInfo.InvariantCulture);
        return new PullRequestViewThread(
            $"review-{id}",
            null,
            PullRequestViewThreadKind.ReviewSummary,
            null,
            null,
            null,
            review.SubmittedAt,
            [Comment(id, NormalizeLogin(review.User?.Login), review.SubmittedAt, null, review.Body)],
            review.State);
    }

    private static PullRequestViewComment Comment(
        string id,
        string? login,
        DateTimeOffset? publishedAt,
        DateTimeOffset? editedAt,
        string? body) =>
        new(
            id,
            login,
            login ?? "Unknown",
            ProviderSnapshotCommentIdentity.FromLogin(login),
            false,
            publishedAt,
            editedAt,
            body ?? string.Empty);

    // GitHub gives the last line of a range in line and its first line in startLine, each with its side. A range that
    // starts on the old side and ends on the new side has no first line on the side of the thread.
    private static int? StartLineOnSide(ReviewThreadNode thread) =>
        thread.StartLine is { } start && start != thread.Line && IsLeft(thread.StartDiffSide) == IsLeft(thread.DiffSide) ? start : null;

    private static bool IsLeft(string? side) => string.Equals(side, "LEFT", StringComparison.OrdinalIgnoreCase);

    private static string? AuthorLogin(ActorNode? author)
    {
        var login = NormalizeLogin(author?.Login);
        return login is not null && string.Equals(author!.TypeName, "Bot", StringComparison.Ordinal) &&
               !login.EndsWith(BotSuffix, StringComparison.OrdinalIgnoreCase)
            ? login + BotSuffix
            : login;
    }

    private static string? NormalizeLogin(string? login) => string.IsNullOrWhiteSpace(login) ? null : login.Trim();

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The issues linked to pull request #{PullRequestId} could not be read. The PR view shows none.")]
    private static partial void LogLinkedItemsFailed(ILogger logger, int pullRequestId, Exception ex);

    // A target that gives the repository by its numeric id resolves it to an owner and a name. A rename can give that
    // name to another repository between two requests, so a read compares the id that GitHub returns with the id of the
    // target and refuses an answer for another repository, as the Forgejo reader does.
    private static void ThrowIfAnotherRepository(RepositoryPath path, long? answered)
    {
        if (path.DatabaseId is { } requested && answered is > 0 && answered.Value != requested)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.NotFound,
                "GitHub answered for another repository than the requested one. The repository may have been renamed or moved.");
        }
    }

    /// <summary>The owner and the name of a repository, and its numeric id when the target gives the repository by it.</summary>
    private sealed record RepositoryPath(string Owner, string Name, long? DatabaseId = null)
    {
        /// <summary>The path of the repository in the REST API, with escaped segments.</summary>
        public string RestPath => $"/repos/{Uri.EscapeDataString(this.Owner)}/{Uri.EscapeDataString(this.Name)}";
    }

    private sealed record RepositoryResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);

    private sealed record UserResponse([property: JsonPropertyName("login")] string? Login);

    private sealed record RefResponse(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("repo")] RepositoryIdResponse? Repo = null);

    private sealed record RepositoryIdResponse([property: JsonPropertyName("id")] long? Id);

    private sealed record PullRequestResponse(
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("html_url")]
        string? HtmlUrl,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("head")] RefResponse? Head,
        [property: JsonPropertyName("base")] RefResponse? Base,
        [property: JsonPropertyName("changed_files")]
        int? ChangedFiles)
    {
        /// <summary>The accounts whose review the pull request requests.</summary>
        [JsonPropertyName("requested_reviewers")]
        public IReadOnlyList<UserResponse>? RequestedReviewers { get; init; }

        /// <summary>The GraphQL node id of the pull request.</summary>
        [JsonPropertyName("node_id")]
        public string? NodeId { get; init; }
    }

    private sealed record IssueCommentResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt);

    private sealed record ReviewResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("submitted_at")]
        DateTimeOffset? SubmittedAt);

    private sealed record GraphQlResponse<TData>(
        [property: JsonPropertyName("data")] TData? Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<GraphQlError>? Errors);

    private sealed record GraphQlError([property: JsonPropertyName("type")] string? Type);

    private sealed record ReviewThreadsData(
        [property: JsonPropertyName("repository")]
        ReviewThreadsRepository? Repository);

    private sealed record ReviewThreadsRepository(
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId,
        [property: JsonPropertyName("pullRequest")]
        ReviewThreadsPullRequest? PullRequest);

    private sealed record ReviewThreadsPullRequest(
        [property: JsonPropertyName("reviewThreads")]
        ReviewThreadConnection? ReviewThreads);

    private sealed record ReviewThreadConnection(
        [property: JsonPropertyName("pageInfo")]
        PageInfo? PageInfo,
        [property: JsonPropertyName("nodes")] IReadOnlyList<ReviewThreadNode>? Nodes);

    private sealed record PageInfo(
        [property: JsonPropertyName("hasNextPage")]
        bool HasNextPage,
        [property: JsonPropertyName("endCursor")]
        string? EndCursor);

    private sealed record ReviewThreadNode(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("isResolved")]
        bool? IsResolved,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("line")] int? Line,
        [property: JsonPropertyName("startLine")]
        int? StartLine,
        [property: JsonPropertyName("diffSide")]
        string? DiffSide,
        [property: JsonPropertyName("startDiffSide")]
        string? StartDiffSide,
        [property: JsonPropertyName("comments")]
        ReviewCommentConnection? Comments);

    private sealed record ReviewCommentConnection(
        [property: JsonPropertyName("pageInfo")]
        PageInfo? PageInfo,
        [property: JsonPropertyName("nodes")] IReadOnlyList<ReviewCommentNode>? Nodes);

    private sealed record ThreadCommentsData([property: JsonPropertyName("node")] ThreadCommentsNode? Node);

    private sealed record ThreadCommentsNode(
        [property: JsonPropertyName("comments")]
        ReviewCommentConnection? Comments);

    private sealed record ReviewCommentNode(
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("createdAt")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("publishedAt")]
        DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("lastEditedAt")]
        DateTimeOffset? LastEditedAt,
        [property: JsonPropertyName("author")] ActorNode? Author);

    private sealed record ActorNode(
        [property: JsonPropertyName("__typename")]
        string? TypeName,
        [property: JsonPropertyName("login")] string? Login);

    private sealed record ClosingIssuesData(
        [property: JsonPropertyName("repository")]
        ClosingIssuesRepository? Repository);

    private sealed record ClosingIssuesRepository(
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId,
        [property: JsonPropertyName("pullRequest")]
        ClosingIssuesPullRequest? PullRequest);

    private sealed record ClosingIssuesPullRequest(
        [property: JsonPropertyName("closingIssuesReferences")]
        ClosingIssuesConnection? ClosingIssuesReferences);

    private sealed record ClosingIssuesConnection(
        [property: JsonPropertyName("pageInfo")]
        PageInfo? PageInfo,
        [property: JsonPropertyName("nodes")] IReadOnlyList<ClosingIssueNode>? Nodes);

    private sealed record ClosingIssueNode(
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("url")] string? Url);
}
