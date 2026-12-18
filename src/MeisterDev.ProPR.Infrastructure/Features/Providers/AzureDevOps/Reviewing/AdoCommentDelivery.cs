// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>Posts comments of the review pipeline on one pull request, each of them once.</summary>
/// <remarks>
///     Azure DevOps can store a comment although its answer does not arrive. After such a write the delivery reads the pull
///     request and looks for the comment. If the comment exists, the delivery returns it as the answer of the write. If it does
///     not exist, the delivery posts it one more time. The client has to come from a connection that does not repeat a write on
///     its own (<see cref="VssConnectionFactory.GetCommentConnectionAsync" />).
/// </remarks>
/// <param name="client">The Git client that writes and reads.</param>
/// <param name="authorId">The identity of the connection, or null when Azure DevOps reported none.</param>
/// <param name="repositoryId">The repository.</param>
/// <param name="pullRequestId">The pull request.</param>
internal sealed class AdoCommentDelivery(GitHttpClient client, Guid? authorId, string repositoryId, int pullRequestId)
{
    /// <summary>The wait between a lost answer and the read, in which Azure DevOps can finish the write.</summary>
    internal static readonly TimeSpan DefaultSettlingTime = TimeSpan.FromSeconds(5);

    // The clocks of ProPR and Azure DevOps can differ by this much.
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    private readonly HashSet<int> _knownThreadIds = [];

    /// <summary>The wait between a lost answer and the read.</summary>
    internal TimeSpan SettlingTime { get; init; } = DefaultSettlingTime;

    /// <summary>The check that runs before a comment is posted a second time. It throws when ProPR may no longer write.</summary>
    internal Func<CancellationToken, Task>? BeforeSecondWrite { get; init; }

    /// <summary>
    ///     The threads that existed before the first write. The delivery adds the threads that it creates, so it never takes one
    ///     of these threads for the thread of a lost answer.
    /// </summary>
    internal IEnumerable<int> KnownThreadIds
    {
        init => this._knownThreadIds.UnionWith(value);
    }

    /// <summary>Starts a thread with one comment.</summary>
    /// <param name="body">The finished text of the comment.</param>
    /// <param name="threadContext">The file and the lines of the thread, or null for a thread on the pull request.</param>
    /// <param name="pullRequestThreadContext">The change of the file and the iterations of the diff, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<GitPullRequestCommentThread> CreateThreadAsync(
        string body,
        CommentThreadContext? threadContext,
        GitPullRequestCommentThreadContext? pullRequestThreadContext,
        CancellationToken ct)
    {
        var earliest = DateTime.UtcNow - ClockTolerance;
        var created = await this.WriteAndConfirmAsync(
            () => client.CreateThreadAsync(
                new GitPullRequestCommentThread
                {
                    Comments = [new Comment { Content = body, CommentType = CommentType.Text }],
                    Status = CommentThreadStatus.Active,
                    ThreadContext = threadContext,
                    PullRequestThreadContext = pullRequestThreadContext,
                },
                repositoryId,
                pullRequestId,
                cancellationToken: ct),
            () => this.FindThreadAsync(body, threadContext, earliest, ct),
            ct);
        if (created is not null)
        {
            this._knownThreadIds.Add(created.Id);
        }

        return created!;
    }

    /// <summary>Posts a comment into an existing thread.</summary>
    /// <param name="threadId">The thread.</param>
    /// <param name="body">The finished text of the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<Comment> ReplyAsync(int threadId, string body, CancellationToken ct)
    {
        var earliest = DateTime.UtcNow - ClockTolerance;

        // The reply addresses the repository by its identifier alone, as the threads do.
        return this.WriteAndConfirmAsync(
            () => AdoCommentTransport.CreateReplyAsync(client, null, repositoryId, pullRequestId, threadId, body, ct),
            () => this.FindReplyAsync(threadId, body, earliest, ct),
            ct);
    }

    private async Task<T> WriteAndConfirmAsync<T>(Func<Task<T>> write, Func<Task<T?>> find, CancellationToken ct)
        where T : class
    {
        try
        {
            return await write();
        }
        catch (Exception exception) when (this.IsLost(exception, ct))
        {
            if (await this.FindAfterLostAnswerAsync(find, exception, ct) is { } existing)
            {
                return existing;
            }
        }

        if (this.BeforeSecondWrite is { } check)
        {
            await check(ct);
        }

        try
        {
            return await write();
        }
        catch (Exception exception) when (this.IsLost(exception, ct))
        {
            return await this.FindAfterLostAnswerAsync(find, exception, ct) ??
                   throw new HttpRequestException(
                       "Azure DevOps did not confirm the comment in two attempts, and the pull request does not show it.", exception);
        }
    }

    private bool IsLost(Exception exception, CancellationToken ct) =>
        !ct.IsCancellationRequested && AdoWriteAnswers.IsLost(client, exception);

    private async Task<T?> FindAfterLostAnswerAsync<T>(Func<Task<T?>> find, Exception lostAnswer, CancellationToken ct)
        where T : class
    {
        await Task.Delay(this.SettlingTime, ct);
        try
        {
            return await find();
        }
        catch (Exception failedRead) when (!ct.IsCancellationRequested)
        {
            // Without the comments of the pull request a second write could duplicate the comment.
            throw new HttpRequestException(
                "Azure DevOps did not confirm the comment, and ProPR could not check whether the pull request shows it.",
                new AggregateException(lostAnswer, failedRead));
        }
    }

    private async Task<GitPullRequestCommentThread?> FindThreadAsync(string body, CommentThreadContext? place, DateTime earliest, CancellationToken ct)
    {
        var threads = await client.GetThreadsAsync(repositoryId, pullRequestId, cancellationToken: ct)
                      ?? throw new InvalidOperationException("Azure DevOps returned no threads.");

        // Another user can have answered in the thread already, so only the opening comment is returned.
        return threads
            .Where(thread => !thread.IsDeleted && !this._knownThreadIds.Contains(thread.Id) && IsSamePlace(thread.ThreadContext, place))
            .OrderBy(thread => thread.Id)
            .Select(thread => (thread.Id, Opening: thread.Comments?.MinBy(comment => comment.Id)))
            .Where(thread => this.IsOwn(thread.Opening, body, earliest))
            .Select(thread => new GitPullRequestCommentThread { Id = thread.Id, Comments = [thread.Opening] })
            .FirstOrDefault();
    }

    private async Task<Comment?> FindReplyAsync(int threadId, string body, DateTime earliest, CancellationToken ct)
    {
        var comments = await client.GetCommentsAsync(repositoryId, pullRequestId, threadId, cancellationToken: ct)
                       ?? throw new InvalidOperationException("Azure DevOps returned no comments.");

        return comments
            .Where(comment => this.IsOwn(comment, body, earliest))
            .MaxBy(comment => comment.Id);
    }

    // ProPR can have posted the same text before, for example the notice about a used-up budget, so the date counts as well.
    private bool IsOwn(Comment? comment, string body, DateTime earliest) =>
        comment is { IsDeleted: false } &&
        comment.PublishedDate.ToUniversalTime() >= earliest &&
        (authorId is null || (Guid.TryParse(comment.Author?.Id, out var author) && author == authorId)) &&
        string.Equals(Normalize(comment.Content), Normalize(body), StringComparison.Ordinal);

    private static string Normalize(string? content) => (content ?? string.Empty).ReplaceLineEndings("\n").Trim();

    private static bool IsSamePlace(CommentThreadContext? left, CommentThreadContext? right) =>
        string.Equals(left?.FilePath, right?.FilePath, StringComparison.Ordinal) && left?.RightFileStart?.Line == right?.RightFileStart?.Line;
}
