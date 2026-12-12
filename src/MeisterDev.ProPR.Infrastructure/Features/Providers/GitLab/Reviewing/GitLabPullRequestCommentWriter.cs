// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>Writes, edits and deletes notes and resolves discussions on a GitLab merge request with a user's personal token.</summary>
/// <remarks>
///     A general comment starts a discussion without a diff position, a comment on lines starts a discussion with the
///     position of its last line, and a reply is a note in the discussion of the thread. GitLab resolves and reopens a
///     resolvable discussion; a discussion without a status has none to change. An edit and a deletion address the note by
///     its id.
/// </remarks>
internal sealed class GitLabPullRequestCommentWriter(GitLabConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestCommentWriter
{
    private const string ProviderName = "GitLab";

    private const string CommentAdvice =
        "Commenting on a merge request needs a token with the api scope and a project role that can comment, Guest or above.";

    private const string ResolveAdvice =
        "Resolving a merge request thread needs the Developer, Maintainer or Owner role on the project, or authorship of the merge request, and a token with the api scope.";

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitLab;

    /// <inheritdoc />
    public PullRequestCommentCapabilities Capabilities { get; } = new(PullRequestThreadStatuses.ResolveOrReopen)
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
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.PostDiscussionAsync(httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the comment", CommentAdvice);
        var discussion = await ReadAsync<DiscussionResponse>(response, ct).ConfigureAwait(false);
        var noteId = discussion?.Notes?.FirstOrDefault()?.Id;
        return !string.IsNullOrWhiteSpace(discussion?.Id) && noteId is > 0
            ? new PullRequestCommentWritten(noteId.Value.ToString(CultureInfo.InvariantCulture), discussion.Id)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The position needs the base and start commits of the diff, which only <c>diff_refs</c> of the merge request
    ///     hold, so the writer reads the merge request first and refuses the comment when its head commit is not the head
    ///     commit of the anchor. A range of lines needs a line code per end in <c>line_range</c>, so a range is a comment on
    ///     its last line, and the quote in the body shows the selection.
    /// </remarks>
    public async Task<PullRequestCommentWritten> PostFileThreadAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestLineAnchor anchor,
        string body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var refs = await this.ReadDiffRefsAsync(target, credential, host, ct).ConfigureAwait(false);
        if (!string.Equals(refs.HeadSha, anchor.Revision.HeadSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.RevisionChanged, "GitLab reports another head commit of the merge request than the revision of the comment.");
        }

        var oldSide = anchor.Side == PullRequestDiffSide.Old;
        var position = new GitLabCommentTransport.TextPosition(
            refs.BaseSha!,
            refs.StartSha!,
            refs.HeadSha!,
            anchor.BasePath,
            anchor.Path,
            oldSide ? anchor.Line : anchor.OldLine,
            oldSide ? null : anchor.Line);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.PostPositionedDiscussionAsync(
                    httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, body, position, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfLineCommentFailed(response, ProviderName, CommentAdvice);
        var discussion = await ReadAsync<DiscussionResponse>(response, ct).ConfigureAwait(false);
        var noteId = discussion?.Notes?.FirstOrDefault()?.Id;
        return !string.IsNullOrWhiteSpace(discussion?.Id) && noteId is > 0
            ? new PullRequestCommentWritten(noteId.Value.ToString(CultureInfo.InvariantCulture), discussion.Id)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> ReplyAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string body,
        CancellationToken ct)
    {
        var discussionId = RequireDiscussion(thread);
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.PostNoteAsync(
                    httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, discussionId, body, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "post the reply", CommentAdvice);
        var note = await ReadAsync<NoteResponse>(response, ct).ConfigureAwait(false);
        return note?.Id is { } id && id > 0
            ? new PullRequestCommentWritten(id.ToString(CultureInfo.InvariantCulture), thread.ThreadId)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <inheritdoc />
    public async Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string status,
        CancellationToken ct)
    {
        var discussionId = RequireDiscussion(thread);
        var resolve = PullRequestThreadStatuses.Resolves(status);
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.SetResolvedAsync(
                    httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, discussionId, resolve, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, resolve ? "resolve the thread" : "reopen the thread", ResolveAdvice);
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
        var noteId = NoteId(comment);
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.EditNoteAsync(httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, noteId, body, ct),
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
        var noteId = NoteId(comment);
        var host = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.DeleteNoteAsync(httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, noteId, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "delete the comment", CommentAdvice);
    }

    private static long NoteId(PullRequestViewComment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return long.TryParse(comment.CommentId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The comment has no GitLab note id.");
    }

    private static string RequireDiscussion(PullRequestViewThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.ProviderThreadId is { Length: > 0 } discussionId
            ? discussionId
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The thread has no GitLab discussion.");
    }

    // The commits of the current diff of the merge request, read with the personal token that writes the comment, so a
    // token that cannot reach the merge request fails here as it would fail the write.
    private async Task<DiffRefsResponse> ReadDiffRefsAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        ProviderHostRef host,
        CancellationToken ct)
    {
        using var response = await PullRequestWriteFailures.SendAsync(
                () => GitLabCommentTransport.ReadMergeRequestAsync(httpClientFactory, host, credential.Token, target.RepositoryId, target.Number, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "read the merge request", CommentAdvice);
        var mergeRequest = await ReadAsync<MergeRequestResponse>(response, ct).ConfigureAwait(false);
        return mergeRequest?.DiffRefs is { BaseSha.Length: > 0, StartSha.Length: > 0, HeadSha.Length: > 0 } refs
            ? refs
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "GitLab returned no diff of the merge request yet. Try again in a moment.");
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Verifies the connection and the personal token and refuses a token of the connection's account.
    /// <summary>
    ///     Verifies the connection of the client and the personal token and refuses a token of the connection's account.
    ///     The action writer opens its writes in the same way.
    /// </summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<ProviderHostRef> OpenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        var host = new ProviderHostRef(ScmProvider.GitLab, target.HostBaseUrl);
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
        return host;
    }

    private sealed record DiscussionResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("notes")] IReadOnlyList<NoteResponse>? Notes);

    private sealed record NoteResponse([property: JsonPropertyName("id")] long? Id);

    private sealed record MergeRequestResponse(
        [property: JsonPropertyName("diff_refs")]
        DiffRefsResponse? DiffRefs);

    private sealed record DiffRefsResponse(
        [property: JsonPropertyName("base_sha")]
        string? BaseSha,
        [property: JsonPropertyName("start_sha")]
        string? StartSha,
        [property: JsonPropertyName("head_sha")]
        string? HeadSha);
}
