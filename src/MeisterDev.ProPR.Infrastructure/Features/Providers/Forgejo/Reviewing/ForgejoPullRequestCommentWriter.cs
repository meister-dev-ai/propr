// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>Writes, edits and deletes comments on a Forgejo pull request with a user's personal token.</summary>
/// <remarks>
///     A general comment is an issue comment on the pull request, which needs the token scope <c>write:issue</c>. A comment
///     on lines is a review with one comment on the last line. Forgejo has no API to reply into a conversation, so a reply
///     to a thread on a line is a review with one comment on the same path, side and line, which the conversation of the
///     PR view lists in the same thread. A reply to a comment without a line is an issue comment that opens with a quote of
///     the last comment of the thread, so its author can edit and delete it later. Forgejo offers no API to resolve a
///     conversation and none to change the text of a submitted review, and it deletes a review together with its comments
///     on lines, so review summaries can be neither edited nor deleted.
/// </remarks>
internal sealed class ForgejoPullRequestCommentWriter(ForgejoConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestCommentWriter
{
    private const string ProviderName = "Forgejo";

    private const string GeneralAdvice =
        "Posting a comment on a pull request needs a token with the scope write:issue and an account that can comment in the repository.";

    private const string ReplyAdvice =
        "Replying in a thread on a line and commenting on lines need a token with the scope write:repository and an account that can comment in the repository.";

    private const string EditAdvice =
        "Editing a comment on a pull request needs a token with the scope write:issue and an account that can comment in the repository.";

    private const string DeleteCommentAdvice =
        "Deleting a comment on a pull request needs a token with the scope write:issue and an account that can comment in the repository.";

    private const string DeleteLineCommentAdvice =
        "Deleting a comment on a line needs a token with the scope write:repository and an account that can comment in the repository.";

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.Forgejo;

    /// <inheritdoc />
    public PullRequestCommentCapabilities Capabilities { get; } =
        new([], "Forgejo has no API to resolve a conversation. Resolve it in Forgejo.")
        {
            EditableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
            DeletableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
        };

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> PostGeneralAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        string body,
        CancellationToken ct)
    {
        var (host, repositoryPath) = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => ForgejoCommentTransport.PostIssueCommentAsync(httpClientFactory, host, credential.Token, repositoryPath, target.Number, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the comment", GeneralAdvice);
        var id = await ReadIdAsync(response, ct).ConfigureAwait(false);
        return new PullRequestCommentWritten(id, $"comment-{id}");
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Forgejo has no ranges, so a range is a comment on its last line, and the quote in the body shows the
    ///     selection. The key of the thread holds the first comment on the line, so the comment service takes it from the
    ///     conversation read after the write.
    /// </remarks>
    public async Task<PullRequestCommentWritten> PostFileThreadAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestLineAnchor anchor,
        string body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var commit = anchor.Revision.HeadSha is { Length: > 0 } head
            ? head
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The revision of the comment has no head commit.");
        var (host, repositoryPath) = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var comment = anchor.Side == PullRequestDiffSide.Old
            ? new ForgejoCommentTransport.LineReviewComment(body, anchor.Path, 0, anchor.Line)
            : new ForgejoCommentTransport.LineReviewComment(body, anchor.Path, anchor.Line, 0);
        var commentId = await this.PostLineReviewAsync(target, credential, host, repositoryPath, comment, commit, ct).ConfigureAwait(false);
        return new PullRequestCommentWritten(commentId, null);
    }

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> ReplyAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var (host, repositoryPath) = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        if (LineOf(thread) is { } line)
        {
            // The review names no commit, so Forgejo places the comment at the head, where the reader groups it with the
            // comments on the same path, side and line.
            var commentId = await this.PostLineReviewAsync(target, credential, host, repositoryPath, line with { Body = body }, null, ct)
                .ConfigureAwait(false);
            return new PullRequestCommentWritten(commentId, thread.ThreadId);
        }

        var answered = thread.Comments.LastOrDefault(comment => !comment.IsSystem)?.Body;
        using var response = await PullRequestWriteFailures.SendAsync(
                () => ForgejoCommentTransport.PostIssueCommentAsync(
                    httpClientFactory, host, credential.Token, repositoryPath, target.Number, ReviewCommentQuoting.BuildQuotedReply(answered, body), ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the reply", GeneralAdvice);

        // The reply is an issue comment, which the conversation of the PR view lists as a thread of its own.
        var id = await ReadIdAsync(response, ct).ConfigureAwait(false);
        return new PullRequestCommentWritten(id, $"comment-{id}");
    }

    /// <inheritdoc />
    public Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string status,
        CancellationToken ct) =>
        throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, this.Capabilities.StatusNote!);

    /// <inheritdoc />
    /// <remarks>
    ///     Forgejo edits issue comments and review comments through the route of issue comments. It answers 204 without a
    ///     change for a kind of comment that holds no text, so the writer reports that answer as refused.
    /// </remarks>
    public async Task EditAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        string body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(comment);
        if (thread.Kind == PullRequestViewThreadKind.ReviewSummary)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "Forgejo has no API to change the text of a submitted review.");
        }

        var commentId = NumericId(comment.CommentId);
        var (host, repositoryPath) = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => ForgejoCommentTransport.EditCommentAsync(httpClientFactory, host, credential.Token, repositoryPath, commentId, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "Forgejo refused the text of the comment (HTTP 422).",
                providerStatus: 422);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "edit the comment", EditAdvice);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected, "Forgejo accepted the request but did not change the comment, because it holds no text.",
                providerStatus: 204);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     An issue comment is deleted through the route of issue comments, and a review comment through its review, whose
    ///     id the reader of the conversation recorded on the comment. The route of issue comments answers 204 for a review
    ///     comment without deleting it, so the writer never sends a review comment there.
    /// </remarks>
    public async Task DeleteAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(comment);
        if (thread.Kind == PullRequestViewThreadKind.ReviewSummary)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "Forgejo deletes a review together with its comments on lines, so ProPR does not delete review summaries.");
        }

        var commentId = NumericId(comment.CommentId);
        long? reviewId = comment.ReviewId is { } review ? NumericId(review) : null;
        if (reviewId is null && thread.Kind != PullRequestViewThreadKind.General)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "The conversation that ProPR read holds no review of this comment, which Forgejo needs to delete it. Try again in a minute.");
        }

        var (host, repositoryPath) = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => reviewId is { } inReview
                    ? ForgejoCommentTransport.DeleteReviewCommentAsync(
                        httpClientFactory, host, credential.Token, repositoryPath, target.Number, inReview, commentId, ct)
                    : ForgejoCommentTransport.DeleteIssueCommentAsync(httpClientFactory, host, credential.Token, repositoryPath, commentId, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "delete the comment", reviewId is null ? DeleteCommentAdvice : DeleteLineCommentAdvice);
    }

    // The numeric id of a comment or a review, as the reader of the conversation recorded it.
    private static long NumericId(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The comment has no Forgejo id.");

    // The comment of a reply on the path, side and line of a thread on a line, or null for a thread without a line.
    private static ForgejoCommentTransport.LineReviewComment? LineOf(PullRequestViewThread thread) =>
        thread is { Kind: PullRequestViewThreadKind.File, FilePath: { Length: > 0 } path }
            ? thread.Line is > 0
                ? new ForgejoCommentTransport.LineReviewComment(string.Empty, path, thread.Line.Value, 0)
                : thread.OldLine is > 0
                    ? new ForgejoCommentTransport.LineReviewComment(string.Empty, path, 0, thread.OldLine.Value)
                    : null
            : null;

    // Submits the review with the comment and returns the id of the created comment, which the conversation of the PR view
    // gives as the comment id. The answer of the review holds the review id only, so the comment id comes from the
    // comments of the review. When that read fails, the write stays a success without a comment id.
    private async Task<string?> PostLineReviewAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        ProviderHostRef host,
        string repositoryPath,
        ForgejoCommentTransport.LineReviewComment comment,
        string? commitId,
        CancellationToken ct)
    {
        using var response = await PullRequestWriteFailures.SendAsync(
                () => ForgejoCommentTransport.PostLineReviewAsync(
                    httpClientFactory, host, credential.Token, repositoryPath, target.Number, comment, commitId, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfLineCommentFailed(response, ProviderName, ReplyAdvice);
        var reviewId = long.Parse(await ReadIdAsync(response, ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        try
        {
            using var comments = await ForgejoCommentTransport.ReadReviewCommentsAsync(
                    httpClientFactory, host, credential.Token, repositoryPath, target.Number, reviewId, ct)
                .ConfigureAwait(false);
            if (!comments.IsSuccessStatusCode)
            {
                return null;
            }

            var created = await comments.Content.ReadFromJsonAsync<IReadOnlyList<CreatedResponse>>(ct).ConfigureAwait(false);
            return created?.FirstOrDefault(entry => entry.Id is > 0)?.Id?.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
                                          (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    // Verifies the connection and the personal token, refuses a token of the connection's account and resolves the
    // repository with the connection, as the live read does.
    /// <summary>
    ///     Verifies the connection of the client and the personal token, refuses a token of the connection's account, and
    ///     resolves the repository path with the connection. The action writer opens its writes in the same way.
    /// </summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<(ProviderHostRef Host, string RepositoryPath)> OpenAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        CancellationToken ct)
    {
        var session = await this.OpenSessionAsync(target, credential, ct).ConfigureAwait(false);
        return (session.Host, session.RepositoryPath);
    }

    /// <summary>Opens a write as <see cref="OpenAsync" /> does, and returns the account of the personal token as well.</summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<(ProviderHostRef Host, string RepositoryPath, string PersonalAccount)> OpenSessionAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        var host = new ProviderHostRef(ScmProvider.Forgejo, target.HostBaseUrl);
        var connection = await PullRequestWriteFailures.VerifyConnectionAsync(
                () => connectionVerifier.VerifyAsync(new ConnectionDiscoveryContext(target.ClientId, target.ConnectionId, host), ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        var personal = await PullRequestWriteFailures.VerifyTokenAsync(
                () => connectionVerifier.VerifyCredentialAsync(PersonalTokenCredentials.Describe(host, credential.Token), host, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfSameAccount(personal.AuthenticatedUsername, connection.AuthenticatedUsername);
        var repositoryPath = await PullRequestWriteFailures.VerifyConnectionAsync(
                () => ForgejoCommentTransport.ResolveRepositoryPathAsync(httpClientFactory, host, connection.Connection.Secret, target.RepositoryId, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        return (host, repositoryPath, personal.AuthenticatedUsername);
    }

    private static async Task<string> ReadIdAsync(HttpResponseMessage response, CancellationToken ct)
    {
        CreatedResponse? created;
        try
        {
            created = await response.Content.ReadFromJsonAsync<CreatedResponse>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            created = null;
        }

        return created?.Id is { } id && id > 0
            ? id.ToString(CultureInfo.InvariantCulture)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    private sealed record CreatedResponse([property: JsonPropertyName("id")] long? Id);
}
