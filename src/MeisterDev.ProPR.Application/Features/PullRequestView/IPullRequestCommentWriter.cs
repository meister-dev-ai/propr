// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Writes comments and thread statuses on a pull request of one provider family with a user's personal token, and
///     edits and deletes the comments of the token's account.
/// </summary>
/// <remarks>
///     <para>
///         The writer sends the text of the user unchanged: it adds no AI marker and records no origin of a posted
///         comment, so the PR view and the review pipeline do not count the comment as ProPR's. A reply to a thread that
///         the provider cannot answer in place, such as a GitHub issue comment or a Forgejo comment without a line, is a
///         new comment that opens with a quote of the comment it answers. A reply to a Forgejo thread on a line is a new
///         review comment on the same line.
///     </para>
///     <para>
///         The writer resolves the repository of the target with the connection of the client, as the live read does.
///         The personal token appears in the check of its account and in the write request. Before the write, the writer
///         compares the account of the token with the account of the connection and refuses the write when both are the
///         same account, because the PR view marks the comments of that account as ProPR's.
///     </para>
///     <para>
///         Every failure is reported as <see cref="PullRequestWriteException" />.
///     </para>
/// </remarks>
public interface IPullRequestCommentWriter
{
    /// <summary>The provider family this writer writes to.</summary>
    ScmProvider Provider { get; }

    /// <summary>The writes that the provider supports.</summary>
    PullRequestCommentCapabilities Capabilities { get; }

    /// <summary>Posts a general comment on the pull request.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="body">The text of the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task<PullRequestCommentWritten> PostGeneralAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        string body,
        CancellationToken ct);

    /// <summary>Starts a thread on lines of a changed file.</summary>
    /// <remarks>
    ///     The writer names the revision of the anchor to the provider, not the current head, so a push after the check
    ///     of the anchor leaves the thread at the checked commit, where the provider shows it as outdated. A provider
    ///     without ranges anchors a range on its last line.
    /// </remarks>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="anchor">The lines, which ProPR checked against the diff of the revision.</param>
    /// <param name="body">The text of the comment, with the quote of the selection when there is one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task<PullRequestCommentWritten> PostFileThreadAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestLineAnchor anchor,
        string body,
        CancellationToken ct);

    /// <summary>Answers a thread of the conversation.</summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="thread">The thread, as the current conversation read with the connection returned it.</param>
    /// <param name="body">The text of the reply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task<PullRequestCommentWritten> ReplyAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string body,
        CancellationToken ct);

    /// <summary>Changes the status of a thread of the conversation.</summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="thread">The thread, as the current conversation read with the connection returned it.</param>
    /// <param name="status">A name of <see cref="PullRequestCommentCapabilities.Statuses" />.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string status,
        CancellationToken ct);

    /// <summary>Replaces the text of a comment of the conversation.</summary>
    /// <remarks>
    ///     The comment service calls the writer only for a comment of the account of the token in a kind of thread of
    ///     <see cref="PullRequestCommentCapabilities.EditableKinds" />, because GitHub, GitLab and Forgejo also let accounts
    ///     with write access change the comments of other accounts.
    /// </remarks>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="thread">The thread of the comment, as the current conversation read with the connection returned it.</param>
    /// <param name="comment">The comment, from the same conversation.</param>
    /// <param name="body">The new text, which the writer sends unchanged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task EditAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        string body,
        CancellationToken ct);

    /// <summary>Deletes a comment of the conversation.</summary>
    /// <remarks>
    ///     The comment service calls the writer only for a comment of the account of the token in a kind of thread of
    ///     <see cref="PullRequestCommentCapabilities.DeletableKinds" />.
    /// </remarks>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="thread">The thread of the comment, as the current conversation read with the connection returned it.</param>
    /// <param name="comment">The comment, from the same conversation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestWriteException">The provider did not carry out the write.</exception>
    Task DeleteAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        CancellationToken ct);
}
