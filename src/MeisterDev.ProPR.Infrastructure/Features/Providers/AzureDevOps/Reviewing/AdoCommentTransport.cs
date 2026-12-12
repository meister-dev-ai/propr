// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>
///     The Azure DevOps requests that write comments and thread statuses on a pull request. The thread replier and the
///     thread client of the review pipeline send them with the client connection and, for comments, a body that carries
///     the AI marker; the comment writer of the PR view sends them with a user's personal token and the text of the user.
/// </summary>
internal static class AdoCommentTransport
{
    /// <summary>Starts a thread without a file context, with one comment and the status active.</summary>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="body">The finished text of the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<GitPullRequestCommentThread> CreateGeneralThreadAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string body,
        CancellationToken ct) =>
        gitClient.CreateThreadAsync(
            new GitPullRequestCommentThread
            {
                Comments = [new Comment { Content = body, CommentType = CommentType.Text }],
                Status = CommentThreadStatus.Active,
            },
            projectId,
            repositoryId,
            pullRequestId,
            null,
            ct);

    /// <summary>Starts a thread on lines of a file, with one comment and the status active.</summary>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="body">The finished text of the comment.</param>
    /// <param name="threadContext">The file and the lines of the thread.</param>
    /// <param name="pullRequestThreadContext">The change of the file and the iterations of the diff.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<GitPullRequestCommentThread> CreateFileThreadAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        string body,
        CommentThreadContext threadContext,
        GitPullRequestCommentThreadContext pullRequestThreadContext,
        CancellationToken ct) =>
        gitClient.CreateThreadAsync(
            new GitPullRequestCommentThread
            {
                Comments = [new Comment { Content = body, CommentType = CommentType.Text }],
                Status = CommentThreadStatus.Active,
                ThreadContext = threadContext,
                PullRequestThreadContext = pullRequestThreadContext,
            },
            projectId,
            repositoryId,
            pullRequestId,
            null,
            ct);

    /// <summary>Posts a comment into an existing thread.</summary>
    /// <remarks>
    ///     Without a project, the request addresses the repository by its identifier alone, which Azure DevOps resolves
    ///     when the identifier is the repository GUID. The review pipeline sends its replies this way.
    /// </remarks>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project, or null to address the repository by its identifier alone.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="body">The finished text of the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<Comment> CreateReplyAsync(
        GitHttpClient gitClient,
        string? projectId,
        string repositoryId,
        int pullRequestId,
        int threadId,
        string body,
        CancellationToken ct)
    {
        var comment = new Comment { Content = body, CommentType = CommentType.Text };
        return string.IsNullOrWhiteSpace(projectId)
            ? gitClient.CreateCommentAsync(comment, repositoryId, pullRequestId, threadId, null, ct)
            : gitClient.CreateCommentAsync(comment, projectId, repositoryId, pullRequestId, threadId, null, ct);
    }

    /// <summary>Sets the status of a thread.</summary>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="status">The new status.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<GitPullRequestCommentThread> UpdateStatusAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int threadId,
        CommentThreadStatus status,
        CancellationToken ct) =>
        gitClient.UpdateThreadAsync(
            new GitPullRequestCommentThread { Status = status },
            projectId,
            repositoryId,
            pullRequestId,
            threadId,
            null,
            ct);

    /// <summary>Replaces the text of a comment in a thread.</summary>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project, or null when the repository id is unique in the organization.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="commentId">The comment.</param>
    /// <param name="body">The new text.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<Comment> UpdateCommentAsync(
        GitHttpClient gitClient,
        string? projectId,
        string repositoryId,
        int pullRequestId,
        int threadId,
        int commentId,
        string body,
        CancellationToken ct)
    {
        var comment = new Comment { Content = body };
        return string.IsNullOrWhiteSpace(projectId)
            ? gitClient.UpdateCommentAsync(comment, repositoryId, pullRequestId, threadId, commentId, null, ct)
            : gitClient.UpdateCommentAsync(comment, projectId, repositoryId, pullRequestId, threadId, commentId, null, ct);
    }

    /// <summary>
    ///     Deletes a comment in a thread. Azure DevOps keeps the comment marked as deleted, and the readers leave it out.
    /// </summary>
    /// <param name="gitClient">The Git client of the credential that writes.</param>
    /// <param name="projectId">The project, or null when the repository id is unique in the organization.</param>
    /// <param name="repositoryId">The repository.</param>
    /// <param name="pullRequestId">The pull request.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="commentId">The comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task DeleteCommentAsync(
        GitHttpClient gitClient,
        string? projectId,
        string repositoryId,
        int pullRequestId,
        int threadId,
        int commentId,
        CancellationToken ct) =>
        string.IsNullOrWhiteSpace(projectId)
            ? gitClient.DeleteCommentAsync(repositoryId, pullRequestId, threadId, commentId, null, ct)
            : gitClient.DeleteCommentAsync(projectId, repositoryId, pullRequestId, threadId, commentId, null, ct);
}
