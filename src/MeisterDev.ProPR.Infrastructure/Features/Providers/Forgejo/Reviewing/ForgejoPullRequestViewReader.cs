// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>Reads a Forgejo pull request live for the PR view, with the credentials of the connection named in the target.</summary>
/// <remarks>
///     The reader verifies the named connection on every read. The verification refuses a connection that is inactive,
///     that belongs to another client or provider family, or whose host differs from the host of the target. Forgejo
///     addresses a repository by its owner and name, so the reader first resolves the numeric repository identifier of the
///     target to the current path of the repository.
/// </remarks>
internal sealed partial class ForgejoPullRequestViewReader(
    ForgejoConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory,
    ForgejoLinkedItemProvider linkedItems) : IPullRequestViewReader
{
    // Forgejo caps a page at 50 items unless the instance raises MAX_RESPONSE_ITEMS.
    private const int PageSize = 50;

    public ScmProvider Provider => ScmProvider.Forgejo;

    public async Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);

            // Forgejo has no link between a pull request and an issue, so the provider resolves the #n references in the
            // title and the description. A failed or throttled lookup fails the overview, so an incomplete list never
            // counts as the linked issues of the pull request.
            var linked = await linkedItems
                .ReadLinkedItemsAsync(connection, host, repositoryPath, pullRequest.Title, pullRequest.Body, ct)
                .ConfigureAwait(false);
            return new PullRequestViewLiveOverview(
                string.IsNullOrWhiteSpace(pullRequest.Title)
                    ? $"Pull Request #{target.Number.ToString(CultureInfo.InvariantCulture)}"
                    : pullRequest.Title,
                string.IsNullOrWhiteSpace(pullRequest.Body) ? null : pullRequest.Body,
                MapState(pullRequest),
                Person(pullRequest.User),
                pullRequest.Head?.Name,
                pullRequest.Base?.Ref,
                pullRequest.HtmlUrl,
                Revision(pullRequest),
                linked.Select(item => new PullRequestViewLinkedItem(item.ProviderKey, item.ItemType, item.Title, item.State, item.Url))
                    .ToList()
                    .AsReadOnly());
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    public async Task<PullRequestViewConversation> ReadConversationAsync(
        PullRequestViewTarget target,
        ThreadOwnershipResolver ownership,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ownership);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);

        // Forgejo names an author by login, and the verification of the connection returns the login the connection
        // authenticates as. ProPR's comments are recognized by that login where no provenance is recorded.
        ownership.ContributeIdentity(new ThreadOwnerIdentity(Login: connection.AuthenticatedUsername));
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var pullRequestPath = PullRequestPath(repositoryPath, target);
            var number = target.Number.ToString(CultureInfo.InvariantCulture);

            // The reviews and the comments carry no repository, so the pull request is read for its base repository, as in
            // the overview. The check applies to a numeric repository identifier only, because a path names the repository
            // that the requests address.
            if (IsRepositoryIdentifier(target.RepositoryId))
            {
                await this.ReadPullRequestAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);
            }

            var reviews = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.ReadPageAsync<ReviewResponse>(
                        connection, host, $"{pullRequestPath}/reviews", page, pageSize, "the reviews of the pull request", pageCt),
                    review => review.Id.ToString(CultureInfo.InvariantCulture),
                    $"Forgejo's review listing for pull request {number}",
                    ct,
                    PageSize,
                    PullRequestViewPaging.MaxPages,
                    requireComplete: true)
                .ConfigureAwait(false);

            // A pending review is a draft that only its author sees on Forgejo, so the PR view shows neither its body nor
            // its comments.
            var published = reviews.Where(review => !IsPending(review)).ToList();
            var reviewComments = new List<ReviewCommentResponse>();
            foreach (var review in published.Where(review => review.CommentsCount is not 0))
            {
                // Forgejo returns all comments of one review in one answer and does not page them.
                var comments = await this.ReadAsync<IReadOnlyList<ReviewCommentResponse>>(
                        connection,
                        host,
                        $"{pullRequestPath}/reviews/{review.Id.ToString(CultureInfo.InvariantCulture)}/comments",
                        "the comments of a review",
                        ct)
                    .ConfigureAwait(false);
                reviewComments.AddRange(comments.Select(comment => comment with { ReviewId = review.Id }));
            }

            var issueComments = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.ReadPageAsync<IssueCommentResponse>(
                        connection,
                        host,
                        $"/repos/{repositoryPath}/issues/{number}/comments",
                        page,
                        pageSize,
                        "the comments of the pull request",
                        pageCt),
                    comment => comment.Id.ToString(CultureInfo.InvariantCulture),
                    $"Forgejo's comment listing for pull request {number}",
                    ct,
                    PageSize,
                    PullRequestViewPaging.MaxPages,
                    requireComplete: true)
                .ConfigureAwait(false);

            var threads = FileThreads(reviewComments)
                .Concat(published.Where(ShowsSummary).Select(ToReviewSummary))
                .Concat(issueComments.Select(ToGeneralThread))
                .OrderBy(thread => thread.Comments.Count > 0 ? thread.Comments[0].PublishedAt : null)
                .ThenBy(thread => thread.ThreadId, StringComparer.Ordinal)
                .ToList();
            return PullRequestViewOwnership.Mark(threads, ownership);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <summary>Maps the state of a pull request to the state of the PR view.</summary>
    internal static CodeReviewState MapState(PullRequestResponse pullRequest)
    {
        if (pullRequest.Merged || pullRequest.MergedAt is not null)
        {
            return CodeReviewState.Merged;
        }

        return string.Equals(pullRequest.State?.Trim(), "open", StringComparison.OrdinalIgnoreCase)
            ? pullRequest.Draft ? CodeReviewState.Draft : CodeReviewState.Open
            : CodeReviewState.Closed;
    }

    private async Task<(ForgejoConnectionVerifier.ForgejoConnectionContext Connection, ProviderHostRef Host)> ConnectAsync(
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        if (target.Provider != ScmProvider.Forgejo ||
            !Uri.TryCreate(target.HostBaseUrl?.Trim(), UriKind.Absolute, out _))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "The source control connection does not serve this Forgejo host.");
        }

        var host = new ProviderHostRef(ScmProvider.Forgejo, target.HostBaseUrl);
        try
        {
            var connection = await connectionVerifier
                .VerifyAsync(new ConnectionDiscoveryContext(target.ClientId, target.ConnectionId, host), ct)
                .ConfigureAwait(false);
            return (connection, host);
        }
        catch (InvalidOperationException ex)
        {
            // The verification raises this when the connection is unavailable for the client and the host, when Forgejo
            // does not accept its credentials, and, as a typed failure, when Forgejo limits the rate or answers with an
            // error.
            var failure = PullRequestViewVerificationFailures.Classify(ex);
            throw new PullRequestViewReadException(
                failure,
                failure switch
                {
                    PullRequestViewReadFailure.Throttled => "Forgejo limited the rate of requests.",
                    PullRequestViewReadFailure.Refused =>
                        "The source control connection is not available for this Forgejo host, or Forgejo did not accept its credentials.",
                    _ => "The source control connection could not be verified with Forgejo.",
                },
                ex);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The source control connection could not be verified with Forgejo.", ex);
        }
    }

    // A repository coordinate with a slash is a path below the owner. A numeric coordinate is the repository identifier,
    // which Forgejo resolves to the current path, also after a rename.
    private async Task<string> ResolveRepositoryPathAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryId,
        CancellationToken ct)
    {
        var coordinate = repositoryId.Trim();
        if (!coordinate.Contains('/', StringComparison.Ordinal))
        {
            var repository = await this.ReadAsync<RepositoryResponse>(
                    connection, host, $"/repositories/{Uri.EscapeDataString(coordinate)}", "the repository", ct)
                .ConfigureAwait(false);
            coordinate = repository.FullName?.Trim() ?? string.Empty;
        }

        var segments = coordinate.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length < 2)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo returned no owner and name for the repository.");
        }

        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    private async Task<T> ReadAsync<T>(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string path,
        string subject,
        CancellationToken ct,
        string? query = null)
        where T : class
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, path, query),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, subject);
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false)
               ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, $"Forgejo returned an empty answer for {subject}.");
    }

    // Forgejo clamps a requested page size to the maximum of the instance, so the read follows the total that Forgejo
    // reports in X-Total-Count. The further query parameters, if any, follow the paging parameters.
    private async Task<ProviderRestPager.RestPage<T>> ReadPageAsync<T>(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        string subject,
        CancellationToken ct,
        string? query = null)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                path,
                $"limit={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}" +
                (query is null ? string.Empty : "&" + query)),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, subject);
        var items = await response.Content.ReadFromJsonAsync<IReadOnlyList<T>>(ct).ConfigureAwait(false)
                    ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, $"Forgejo returned an empty answer for a page of {subject}.");
        return new ProviderRestPager.RestPage<T>(items, TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
    }

    // Forgejo has no thread object. Review comments on the same line of the same file form one thread, as for the review
    // pipeline; a reply on Forgejo is a new review comment on that line. Position zero means that the comment has no line
    // on the new side, so a comment on the old side of the diff is grouped by its original position.
    private static IEnumerable<PullRequestViewThread> FileThreads(IReadOnlyList<ReviewCommentResponse> comments) =>
        comments
            .DistinctBy(comment => comment.Id)
            .GroupBy(ThreadKey)
            .Select(group => group.OrderBy(comment => comment.CreatedAt).ThenBy(comment => comment.Id).ToList())
            .Select(ToFileThread);

    // The key holds the path, the side and the position as separate values, because a Git path can contain a colon and
    // a key joined into one string could not tell the path src/a:old on the new side from the path src/a on the old side.
    // A comment without a path forms a thread of its own.
    private static FileThreadKey ThreadKey(ReviewCommentResponse comment)
    {
        if (string.IsNullOrWhiteSpace(comment.Path))
        {
            return new FileThreadKey(null, false, 0, comment.Id);
        }

        return comment.Position is > 0
            ? new FileThreadKey(comment.Path, false, comment.Position.Value, null)
            : new FileThreadKey(comment.Path, true, comment.OriginalPosition ?? 0, null);
    }

    // The thread key of the view combines the path, the position and the first comment, because Forgejo has no thread
    // identifier. The line of the view is a line on the new side, so a thread on the old side has no line but an old
    // line, and its key carries the original position after "old" as the grouping does. The key keeps the position as
    // Forgejo returns it, which stays the same when a later commit moves the line.
    private static PullRequestViewThread ToFileThread(IReadOnlyList<ReviewCommentResponse> group)
    {
        var first = group[0];
        var line = first.Line is > 0 ? first.Line : null;
        var oldLine = line is null && first.OriginalPosition is > 0 ? first.OriginalPosition : null;
        var hasPath = !string.IsNullOrWhiteSpace(first.Path);
        var anchor = first.Position is > 0
            ? first.Position.Value.ToString(CultureInfo.InvariantCulture)
            : $"old:{(first.OriginalPosition ?? 0).ToString(CultureInfo.InvariantCulture)}";
        var threadId = hasPath
            ? $"file:{first.Path}:{anchor}:{first.Id.ToString(CultureInfo.InvariantCulture)}"
            : $"file:{first.Id.ToString(CultureInfo.InvariantCulture)}";
        return new PullRequestViewThread(
            threadId,
            null,
            hasPath ? PullRequestViewThreadKind.File : PullRequestViewThreadKind.General,
            hasPath ? first.Path : null,
            hasPath ? line : null,
            IsResolved(group) ? "Fixed" : "Active",
            group.Max(comment => comment.UpdatedAt ?? comment.CreatedAt),
            group.Select(comment =>
                    Comment(comment.Id.ToString(CultureInfo.InvariantCulture), comment.User, comment.CreatedAt, comment.UpdatedAt, comment.Body) with
                    {
                        // Forgejo deletes a review comment only through its review.
                        ReviewId = comment.ReviewId > 0 ? comment.ReviewId.ToString(CultureInfo.InvariantCulture) : null,
                    })
                .ToList()
                .AsReadOnly(),
            OldLine: hasPath ? oldLine : null);
    }

    // Forgejo forms a conversation from the comments of one review on one line, where a reply carries the review of the
    // comment it answers, and records who resolved the conversation on its first comment. A thread of the view groups the
    // comments of all reviews on the line, so it is fixed only when the conversation of every review in it is resolved.
    private static bool IsResolved(IReadOnlyList<ReviewCommentResponse> group) =>
        group.GroupBy(comment => comment.ReviewId).All(conversation => conversation.First().Resolver is not null);

    // The body of a review is the summary its author wrote when submitting it. Its comment is identified by the review.
    private static PullRequestViewThread ToReviewSummary(ReviewResponse review)
    {
        var id = review.Id.ToString(CultureInfo.InvariantCulture);
        return new PullRequestViewThread(
            $"review-{id}",
            null,
            PullRequestViewThreadKind.ReviewSummary,
            null,
            null,
            null,
            review.SubmittedAt,
            [Comment(id, review.User, review.SubmittedAt, null, review.Body)],
            review.Dismissed ? "DISMISSED" : review.State);
    }

    private static PullRequestViewThread ToGeneralThread(IssueCommentResponse comment)
    {
        var id = comment.Id.ToString(CultureInfo.InvariantCulture);
        return new PullRequestViewThread(
            $"comment-{id}",
            null,
            PullRequestViewThreadKind.General,
            null,
            null,
            null,
            comment.UpdatedAt ?? comment.CreatedAt,
            [Comment(id, comment.User, comment.CreatedAt, comment.UpdatedAt, comment.Body)]);
    }

    private static PullRequestViewComment Comment(string id, UserResponse? user, DateTimeOffset? createdAt, DateTimeOffset? updatedAt, string? body)
    {
        var login = string.IsNullOrWhiteSpace(user?.Login) ? null : user.Login.Trim();
        return new PullRequestViewComment(
            id,
            login,
            ReviewOverviewPresentation.AuthorName(user?.FullName, login) ?? login ?? "Unknown",
            ProviderSnapshotCommentIdentity.FromLogin(login),
            false,
            createdAt,
            updatedAt is { } updated && createdAt is { } created && updated > created ? updated : null,
            body ?? string.Empty);
    }

    private static PullRequestIndexPerson? Person(UserResponse? user)
    {
        if (string.IsNullOrWhiteSpace(user?.Login))
        {
            return null;
        }

        var login = user.Login.Trim();
        return new PullRequestIndexPerson(login, ReviewOverviewPresentation.AuthorName(user.FullName, login) ?? login);
    }

    // A review appears in the conversation when its author wrote a summary, or when it approved, requested changes or
    // was dismissed with an empty summary, so the decision stays visible. A review with line comments only shows them
    // in its file threads.
    private static bool ShowsSummary(ReviewResponse review) =>
        !string.IsNullOrWhiteSpace(review.Body) || review.Dismissed ||
        review.State?.Trim().ToUpperInvariant() is "APPROVED" or "REQUEST_CHANGES";

    private static bool IsPending(ReviewResponse review) =>
        string.Equals(review.State?.Trim(), "PENDING", StringComparison.OrdinalIgnoreCase);

    // Forgejo addresses a pull request by the path of its repository. The path resolved from the identifier can belong to
    // another repository when the repository is renamed between the two requests and a new one takes the old name. The
    // repository identifier in the answer then differs from the requested one.
    private static void ThrowIfAnotherRepository(string requested, long? answered)
    {
        if (answered is > 0 &&
            IsRepositoryIdentifier(requested) &&
            !string.Equals(requested.Trim(), answered.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.NotFound,
                "Forgejo answered for another repository than the requested one. The repository may have been renamed or moved.");
        }
    }

    private static bool IsRepositoryIdentifier(string repositoryId)
    {
        var coordinate = repositoryId.Trim();
        return coordinate.Length > 0 && coordinate.All(char.IsAsciiDigit);
    }

    // Forgejo compares a pull request with the merge base of its branches, and with the base branch while it has none.
    private static PullRequestViewRevision Revision(PullRequestResponse pullRequest) =>
        new(pullRequest.Head?.Sha, string.IsNullOrWhiteSpace(pullRequest.MergeBase) ? pullRequest.Base?.Sha : pullRequest.MergeBase);

    private static string PullRequestPath(string repositoryPath, PullRequestViewTarget target) =>
        $"/repos/{repositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}";

    private static void EnsureSuccess(HttpResponseMessage response, string subject)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (ForgejoReadFailures.IsThrottled(response))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "Forgejo limited the rate of requests.");
        }

        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, $"Forgejo does not know {subject}."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new PullRequestViewReadException(
                PullRequestViewReadFailure.Refused, $"Forgejo refused {subject} to the source control connection."),
            _ => new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed,
                $"Forgejo answered the request for {subject} with status {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}."),
        };
    }

    // A failure that the reader did not raise itself, other than the cancellation of the caller.
    private static bool IsUntranslated(Exception ex, CancellationToken ct) =>
        ex is not PullRequestViewReadException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    // The messages name the failed step and carry no text of the answer. A JSON error can quote the answer, so it is not
    // kept as the inner exception.
    private static PullRequestViewReadException Translate(Exception ex) =>
        ex switch
        {
            ProviderThrottledException => new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "Forgejo limited the rate of requests.", ex),
            JsonException => new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo returned an answer that could not be read."),
            _ => new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The read from Forgejo failed.", ex),
        };

    private sealed record RepositoryResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);

    /// <summary>A pull request as the single pull request endpoint returns it.</summary>
    internal sealed record PullRequestResponse(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("merged")] bool Merged,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("html_url")]
        string? HtmlUrl,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("head")] BranchResponse? Head,
        [property: JsonPropertyName("base")] BranchResponse? Base,
        [property: JsonPropertyName("merge_base")]
        string? MergeBase)
    {
        /// <summary>
        ///     Whether Forgejo can merge the pull request without conflicts. Forgejo reports false also while it checks
        ///     the pull request and for a draft, and the value does not include the protection of the target branch.
        /// </summary>
        [JsonPropertyName("mergeable")]
        public bool Mergeable { get; init; }

        /// <summary>The accounts whose review the pull request requests.</summary>
        [JsonPropertyName("requested_reviewers")]
        public IReadOnlyList<UserResponse>? RequestedReviewers { get; init; }
    }

    /// <summary>A branch of a pull request.</summary>
    internal sealed record BranchResponse(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("repo_id")]
        long? RepoId,
        [property: JsonPropertyName("label")] string? Label = null)
    {
        /// <summary>The name of the branch, also when the source branch no longer exists.</summary>
        [JsonIgnore]
        public string? Name => ForgejoSourceBranch.NameOf(this.Ref, this.Label);
    }

    /// <summary>An account as Forgejo names it in a pull request, a review or a comment.</summary>
    internal sealed record UserResponse(
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("full_name")]
        string? FullName);

    private sealed record ReviewResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("dismissed")]
        bool Dismissed,
        [property: JsonPropertyName("submitted_at")]
        DateTimeOffset? SubmittedAt,
        [property: JsonPropertyName("comments_count")]
        int? CommentsCount)
    {
        /// <summary>Whether Forgejo counts the review toward the required approvals of the branch.</summary>
        [JsonPropertyName("official")]
        public bool Official { get; init; }
    }

    private readonly record struct FileThreadKey(string? Path, bool OldSide, int Position, long? CommentId);

    private sealed record ReviewCommentResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("resolver")]
        UserResponse? Resolver,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("position")]
        int? Position,
        [property: JsonPropertyName("original_position")]
        int? OriginalPosition,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt)
    {
        // The review whose comment listing returned the comment.
        [JsonIgnore]
        public long ReviewId { get; init; }

        [JsonPropertyName("diff_hunk")]
        public string? DiffHunk { get; init; }

        [JsonPropertyName("extra_lines_count")]
        public int? ExtraLines { get; init; }

        /// <summary>The line on the new side in the revision on which the author wrote the comment.</summary>
        [JsonIgnore]
        public int? Line => ForgejoCommentLine.OnNewSide(this.Position, this.DiffHunk, this.ExtraLines);
    }

    private sealed record IssueCommentResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] UserResponse? User,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt);
}
