// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <summary>Writes, edits and deletes comments and resolves threads on a GitHub pull request with a user's personal token.</summary>
/// <remarks>
///     A general comment is an issue comment on the pull request. A reply to a review thread goes into the thread through
///     GraphQL. An issue comment and a review summary have no thread, so a reply to them is a new issue comment that opens
///     with a quote of the answered comment. GitHub resolves and reopens review threads only; the other kinds of thread
///     have no status. The text of a review summary can be changed, but GitHub deletes only pending reviews, so a review
///     summary cannot be deleted.
/// </remarks>
internal sealed class GitHubPullRequestCommentWriter(GitHubConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestCommentWriter
{
    private const string ProviderName = "GitHub";

    private const string CommentAdvice =
        "Commenting needs a token with Pull requests read and write on the repository, or the repo scope on a classic token.";

    private const string ResolveAdvice =
        "Resolving a review thread needs a token with Contents read and write on the repository, in addition to pull request access.";

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitHub;

    /// <inheritdoc />
    public PullRequestCommentCapabilities Capabilities { get; } = new(PullRequestThreadStatuses.ResolveOrReopen)
    {
        EditableKinds = [PullRequestViewThreadKind.General, PullRequestViewThreadKind.File, PullRequestViewThreadKind.ReviewSummary],
        DeletableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
    };

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> PostGeneralAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        string body,
        CancellationToken ct)
    {
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        return await this.PostIssueCommentAsync(session, target, body, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The REST route names the commit of the anchor. GitHub answers with the database id of the comment, which the
    ///     conversation of the PR view gives as the comment id. The key of the thread is the GraphQL node id of the review
    ///     thread, which the answer does not hold, so the comment service takes it from the conversation read after the
    ///     write.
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
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var side = anchor.Side == PullRequestDiffSide.Old ? "LEFT" : "RIGHT";
        var comment = new GitHubCommentTransport.LineReviewComment(
            body, commit, anchor.Path, anchor.Line, side, anchor.StartLine, anchor.StartLine is null ? null : side);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.PostReviewCommentAsync(
                    httpClientFactory, session.Personal, session.Host, session.RepositoryPath, target.Number, comment, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfLineCommentFailed(response, ProviderName, CommentAdvice);
        return new PullRequestCommentWritten(await ReadCreatedIdAsync(response, ct).ConfigureAwait(false), null);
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
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        if (!IsReviewThread(thread))
        {
            var answered = thread.Comments.LastOrDefault(comment => !comment.IsSystem)?.Body;
            return await this.PostIssueCommentAsync(session, target, ReviewCommentQuoting.BuildQuotedReply(answered, body), ct).ConfigureAwait(false);
        }

        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.SendThreadReplyAsync(httpClientFactory, session.Personal, session.Host, thread.ProviderThreadId!, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the reply", CommentAdvice);
        var data = await ReadMutationAsync(response, CommentAdvice, ct).ConfigureAwait(false);
        var databaseId = data.TryGetProperty("addPullRequestReviewThreadReply", out var payload) &&
                         payload.ValueKind == JsonValueKind.Object &&
                         payload.TryGetProperty("comment", out var comment) &&
                         comment.ValueKind == JsonValueKind.Object &&
                         comment.TryGetProperty("databaseId", out var id) &&
                         id.TryGetInt64(out var value)
            ? value
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
        return new PullRequestCommentWritten(databaseId.ToString(CultureInfo.InvariantCulture), thread.ThreadId);
    }

    /// <inheritdoc />
    public async Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string status,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (!IsReviewThread(thread))
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "GitHub has a status for review threads only.");
        }

        var resolve = PullRequestThreadStatuses.Resolves(status);
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.SendResolutionAsync(httpClientFactory, session.Personal, session.Host, thread.ProviderThreadId!, resolve, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, resolve ? "resolve the thread" : "reopen the thread", ResolveAdvice);
        var data = await ReadMutationAsync(response, ResolveAdvice, ct).ConfigureAwait(false);
        var field = resolve ? "resolveReviewThread" : "unresolveReviewThread";
        var resolved = data.TryGetProperty(field, out var payload) &&
                       payload.ValueKind == JsonValueKind.Object &&
                       payload.TryGetProperty("thread", out var changed) &&
                       changed.ValueKind == JsonValueKind.Object &&
                       changed.TryGetProperty("isResolved", out var flag) &&
                       flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean()
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);

        // The mutation returns the thread it changed. A thread in the state it started in means that GitHub accepted the
        // request without changing the thread.
        if (resolved != resolve)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected, $"GitHub accepted the request but reports the thread as {(resolved ? "resolved" : "open")}.");
        }
    }

    /// <inheritdoc />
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
        var id = DatabaseId(comment);
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.EditCommentAsync(
                    httpClientFactory, session.Personal, session.Host, session.RepositoryPath, target.Number, KindOf(thread), id, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "edit the comment", CommentAdvice);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(comment);
        var kind = KindOf(thread);
        if (kind == GitHubCommentTransport.CommentKind.ReviewSummary)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "GitHub deletes only pending reviews, not a submitted review.");
        }

        var id = DatabaseId(comment);
        var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.DeleteCommentAsync(httpClientFactory, session.Personal, session.Host, session.RepositoryPath, kind, id, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "delete the comment", CommentAdvice);
    }

    // The route of a comment follows from its thread: a review thread holds review comments, a review summary is the body
    // of a review, and every other thread is one issue comment.
    private static GitHubCommentTransport.CommentKind KindOf(PullRequestViewThread thread) =>
        thread.Kind == PullRequestViewThreadKind.ReviewSummary
            ? GitHubCommentTransport.CommentKind.ReviewSummary
            : IsReviewThread(thread)
                ? GitHubCommentTransport.CommentKind.ReviewComment
                : GitHubCommentTransport.CommentKind.IssueComment;

    // The database id of a comment, or of the review for a review summary, as the reader of the conversation gives it.
    private static long DatabaseId(PullRequestViewComment comment) =>
        long.TryParse(comment.CommentId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The comment has no GitHub database id.");

    // A review thread carries its GraphQL node id; issue comments and review summaries carry none.
    private static bool IsReviewThread(PullRequestViewThread thread) =>
        thread.ProviderThreadId is { Length: > 0 } nodeId && !long.TryParse(nodeId, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    // GitHub answers a refused mutation with 200 and an entry in the errors array, so the status alone does not confirm
    // the write. Returns the data object of the answer.
    private static async Task<JsonElement> ReadMutationAsync(HttpResponseMessage response, string advice, CancellationToken ct)
    {
        MutationResponse? payload;
        try
        {
            payload = JsonSerializer.Deserialize<MutationResponse>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            payload = null;
        }

        if (payload?.Errors is { Count: > 0 } errors)
        {
            var types = errors.Select(error => error.Type ?? string.Empty).ToList();
            throw types.Any(type => string.Equals(type, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase))
                ? new PullRequestWriteException(PullRequestWriteFailure.Throttled, "GitHub limited the requests of the token's account.")
                : types.Any(type => string.Equals(type, "FORBIDDEN", StringComparison.OrdinalIgnoreCase))
                    ? new PullRequestWriteException(PullRequestWriteFailure.TokenPermission, $"GitHub refused the request with your token. {advice}")
                    : types.Any(type => string.Equals(type, "NOT_FOUND", StringComparison.OrdinalIgnoreCase))
                        ? new PullRequestWriteException(PullRequestWriteFailure.NotFound, "GitHub did not find the thread.")
                        : new PullRequestWriteException(PullRequestWriteFailure.Rejected, "GitHub refused the request.");
        }

        return payload?.Data is { ValueKind: JsonValueKind.Object } data ? data : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    private async Task<PullRequestCommentWritten> PostIssueCommentAsync(Session session, PullRequestViewTarget target, string body, CancellationToken ct)
    {
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitHubCommentTransport.PostIssueCommentAsync(
                    httpClientFactory, session.Personal, session.Host, session.RepositoryPath, target.Number, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the comment", CommentAdvice);
        var id = await ReadCreatedIdAsync(response, ct).ConfigureAwait(false);
        return new PullRequestCommentWritten(id, $"comment-{id}");
    }

    // The id of the created comment in a successful REST answer.
    private static async Task<string> ReadCreatedIdAsync(HttpResponseMessage response, CancellationToken ct)
    {
        CreatedResponse? created;
        try
        {
            created = JsonSerializer.Deserialize<CreatedResponse>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            created = null;
        }

        return created?.Id is { } value && value > 0
            ? value.ToString(CultureInfo.InvariantCulture)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    // Verifies the connection and the personal token, refuses a token of the account under which the connection writes,
    // and resolves the repository with the connection, as the live read does.
    /// <summary>
    ///     Verifies the connection of the client and the personal token, refuses a token of the connection's acting
    ///     account, and resolves the repository path with the connection. The action writer opens its writes in the same
    ///     way.
    /// </summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<Session> OpenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        var host = new ProviderHostRef(ScmProvider.GitHub, target.HostBaseUrl);
        var connection = await PullRequestWriteFailures.VerifyConnectionAsync(
                () => connectionVerifier.VerifyAsync(target.ClientId, host, new ReviewDiscoveryContext(target.ConnectionId, target.ProviderScopePath), ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        var personal = await PullRequestWriteFailures.VerifyTokenAsync(
                () => connectionVerifier.VerifyCredentialAsync(PersonalTokenCredentials.Describe(host, credential.Token), host, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);

        // The PR view marks the comments of the connection's acting account as ProPR's: the user of a personal access
        // token, or the bot of a GitHub App.
        PullRequestWriteFailures.ThrowIfSameAccount(personal.AuthenticatedLogin, connection.AuthenticatedActorLogin);
        var repositoryPath = await PullRequestWriteFailures.VerifyConnectionAsync(
                () => GitHubCommentTransport.ResolveRepositoryPathAsync(httpClientFactory, connection, host, RepositoryCoordinate(target), ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        return new Session(host, personal, repositoryPath);
    }

    // A target names the repository by its numeric id, by owner and name, or by its name below the owner of the project
    // coordinate, as the live read accepts it.
    private static string RepositoryCoordinate(PullRequestViewTarget target)
    {
        var repositoryId = target.RepositoryId.Trim();
        return repositoryId.Contains('/', StringComparison.Ordinal) || repositoryId.All(char.IsAsciiDigit) ||
               string.IsNullOrWhiteSpace(target.ProviderProjectKey)
            ? repositoryId
            : $"{target.ProviderProjectKey.Trim()}/{repositoryId}";
    }

    /// <summary>A write with a verified personal token.</summary>
    /// <param name="Host">The GitHub host.</param>
    /// <param name="Personal">The verified context of the personal token, which authorizes the requests.</param>
    /// <param name="RepositoryPath">The owner and name of the repository.</param>
    internal sealed record Session(ProviderHostRef Host, GitHubConnectionVerifier.GitHubConnectionContext Personal, string RepositoryPath);

    private sealed record MutationResponse(
        [property: JsonPropertyName("data")] JsonElement? Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<GraphQlError>? Errors);

    private sealed record GraphQlError([property: JsonPropertyName("type")] string? Type);

    private sealed record CreatedResponse([property: JsonPropertyName("id")] long? Id);
}
