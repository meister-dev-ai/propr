// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.RegularExpressions;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Posts general comments, replies and status changes of a user on a pull request with the user's personal token,
///     edits and deletes the comments of the token's account, and tells the PR view whether the user can write.
/// </summary>
/// <remarks>
///     <para>
///         ProPR checks every write in this order, and the first failing step decides the answer: the role of the user in
///         the client, the coverage of the pull request by the client and a connection for a live read, the switch for
///         personal tokens of the tenant that owns the client, a personal token of the user that covers the repository,
///         for a reply or a status change the thread in the current conversation, for an edit or a deletion the thread, the
///         comment in it, the kind of the thread and the author of the comment, and for a comment on lines the revision,
///         the file and the lines in the current diff. The provider identifiers of a thread and a comment come from the
///         conversation that ProPR read with the connection of the client, never from the request, so a request cannot
///         make the user's token address a thread of another pull request.
///     </para>
///     <para>
///         A user edits and deletes only comments of the account of the covering token: the login of the author in the
///         conversation equals the account of the token at its last verification, compared without case. GitHub, GitLab
///         and Forgejo also let accounts with write access change the comments of other accounts, so this check, and not
///         the check of the provider, keeps the user to own comments.
///     </para>
///     <para>
///         <see cref="PullRequestWriteAccess" /> runs the checks that do not depend on a thread and chooses the covering
///         token, so comments and pull request actions use the same token.
///     </para>
///     <para>
///         Every write and every refusal after the role check is recorded as an audit event without the text and without
///         the token. When the provider refuses the token, ProPR records the refusal on the stored token, so the settings
///         show it and the next write skips the token.
///     </para>
/// </remarks>
public sealed partial class PullRequestCommentService(
    PullRequestViewContentService content,
    PullRequestWriteAccess access,
    IEnumerable<IPullRequestCommentWriter> writers,
    IUserAccountAuditLog auditLog,
    ILogger<PullRequestCommentService> logger)
{
    /// <summary>The longest text of a comment or a reply, in characters, together with the quote of a selection.</summary>
    public const int MaxTextLength = 8000;

    /// <summary>The longest quote of a selection, in characters.</summary>
    public const int MaxQuoteLength = 1500;

    private static readonly PullRequestCommentCapabilities NoCapabilities = new([], "ProPR cannot write to this provider.");

    /// <summary>Tells whether the user can write on the pull request in the client, and with which token.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The access, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestCommentAccess?> GetAccessAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var writer = this.WriterFor(identity.Provider);
        var check = await this.CheckAsync(caller, scope, writer, ct).ConfigureAwait(false);
        var token = check.Token is { } chosen ? new PullRequestCommentToken(chosen.Id, chosen.DisplayName, chosen.AccountLogin) : null;
        return new PullRequestCommentAccess(
            check.Refusal is null,
            check.Refusal?.Code,
            check.Refusal?.Message,
            identity.Provider,
            token,
            writer?.Capabilities ?? NoCapabilities);
    }

    /// <summary>Posts a general comment on the pull request.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="text">The text of the comment, which ProPR sends unchanged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> PostAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string text,
        CancellationToken ct) =>
        this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.Post,
            null,
            async (writer, input, token) => await writer.PostGeneralAsync(input.Target, input.Credential, text, token).ConfigureAwait(false),
            ct);

    /// <summary>Starts a thread on lines of a changed file of the pull request.</summary>
    /// <remarks>
    ///     Before the write, ProPR reads the revision of the pull request from the provider and refuses the comment when
    ///     the revision is not the one of the request, when the revision does not change the file or ProPR has no diff of
    ///     it, and when the lines do not lie in one hunk of the diff on their side.
    /// </remarks>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="anchor">The lines, which the caller checked for their form.</param>
    /// <param name="text">The text of the comment, which ProPR sends with the quote of the selection appended.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> PostLineAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestLineCommentRequest anchor,
        string text,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var body = BuildLineBody(text, anchor.Quote);
        return this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.PostLine,
            null,
            async (writer, input, token) => await writer.PostFileThreadAsync(input.Target, input.Credential, input.Anchor!, body, token).ConfigureAwait(false),
            ct,
            lineRequest: anchor);
    }

    /// <summary>
    ///     The text of a comment on lines with the quote of the selection appended as a quoted fence of tildes, one tilde
    ///     longer than the longest run of tildes in the quote and at least three, so the quote cannot end the fence.
    /// </summary>
    /// <param name="text">The text of the user.</param>
    /// <param name="quote">The selected text, or null.</param>
    public static string BuildLineBody(string text, string? quote)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(quote))
        {
            return text;
        }

        var longest = TildeRun().Matches(quote).Select(run => run.Length).DefaultIfEmpty(2).Max();
        var fence = new string('~', Math.Max(3, longest + 1));
        var lines = quote.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => "> " + line);
        return $"{text}\n\n> {fence}\n{string.Join('\n', lines)}\n> {fence}";
    }

    /// <summary>Why the text of a comment on lines is too long together with its quote, or null.</summary>
    /// <param name="text">The text of the user.</param>
    /// <param name="quote">The selected text, or null.</param>
    public static string? LineBodyError(string text, string? quote) =>
        BuildLineBody(text, quote).Length > MaxTextLength
            ? $"The text and the quote together hold at most {MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} characters."
            : null;

    /// <summary>Answers a thread of the conversation of the pull request.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="threadKey">The key of the thread, as the conversation of the PR view names it.</param>
    /// <param name="text">The text of the reply, which ProPR sends unchanged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> ReplyAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string threadKey,
        string text,
        CancellationToken ct) =>
        this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.Reply,
            threadKey,
            async (writer, input, token) => await writer.ReplyAsync(input.Target, input.Credential, input.Thread!, text, token).ConfigureAwait(false),
            ct);

    /// <summary>Changes the status of a thread of the conversation of the pull request.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="threadKey">The key of the thread, as the conversation of the PR view names it.</param>
    /// <param name="status">A name of <see cref="PullRequestThreadStatuses" />, which the caller checked.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> SetStatusAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string threadKey,
        string status,
        CancellationToken ct) =>
        this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.Status,
            threadKey,
            async (writer, input, token) =>
            {
                await writer.SetStatusAsync(input.Target, input.Credential, input.Thread!, status, token).ConfigureAwait(false);
                return new PullRequestCommentWritten(null, input.Thread!.ThreadId);
            },
            ct,
            status);

    /// <summary>Replaces the text of a comment of the account of the covering token.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="threadKey">The key of the thread of the comment, as the conversation of the PR view names it.</param>
    /// <param name="commentId">The provider identifier of the comment, as the conversation of the PR view gives it.</param>
    /// <param name="text">The new text, which ProPR sends unchanged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> EditOwnAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string threadKey,
        string commentId,
        string text,
        CancellationToken ct) =>
        this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.Edit,
            threadKey,
            async (writer, input, token) =>
            {
                await writer.EditAsync(input.Target, input.Credential, input.Thread!, input.Comment!, text, token).ConfigureAwait(false);
                return new PullRequestCommentWritten(input.Comment!.CommentId, input.Thread!.ThreadId);
            },
            ct,
            commentId: commentId);

    /// <summary>Deletes a comment of the account of the covering token.</summary>
    /// <remarks>
    ///     After the deletion, ProPR reads the conversation again and answers with the key of the thread that holds the other
    ///     comments of the thread. On Forgejo the key of a thread on a line holds its first comment, so the key changes when
    ///     the first comment is deleted.
    /// </remarks>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="threadKey">The key of the thread of the comment, as the conversation of the PR view names it.</param>
    /// <param name="commentId">The provider identifier of the comment, as the conversation of the PR view gives it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> DeleteOwnAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        string threadKey,
        string commentId,
        CancellationToken ct) =>
        this.WriteAsync(
            caller,
            clientId,
            identity,
            PullRequestCommentAction.Delete,
            threadKey,
            async (writer, input, token) =>
            {
                await writer.DeleteAsync(input.Target, input.Credential, input.Thread!, input.Comment!, token).ConfigureAwait(false);
                return new PullRequestCommentWritten(input.Comment!.CommentId, null);
            },
            ct,
            commentId: commentId);

    private async Task<PullRequestCommentOutcome?> WriteAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestCommentAction action,
        string? threadKey,
        Func<IPullRequestCommentWriter, WriteInput, CancellationToken, Task<PullRequestCommentWritten>> write,
        CancellationToken ct,
        string? status = null,
        PullRequestLineCommentRequest? lineRequest = null,
        string? commentId = null,
        IReadOnlyList<string>? anchoredLines = null,
        bool readAgain = true)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var writer = this.WriterFor(identity.Provider);
        var check = await this.CheckAsync(caller, scope, writer, ct).ConfigureAwait(false);
        var audit = Audit(caller, scope, check.Token?.Id);
        if (check.Refusal is { } refused)
        {
            return this.Refuse(audit, action, new Refusal(refused.Code, refused.Message));
        }

        PullRequestViewThread? thread = null;
        PullRequestViewComment? comment = null;
        if (threadKey is not null)
        {
            var located = await this.LocateThreadAsync(scope, writer!, action, threadKey, ct).ConfigureAwait(false);
            if (located.Refusal is { } threadRefusal)
            {
                return this.Refuse(audit with { ProviderThreadId = threadKey, CommentId = commentId }, action, threadRefusal);
            }

            thread = located.Thread;
            audit = audit with { ProviderThreadId = thread!.ThreadId };
            if (commentId is not null)
            {
                var own = LocateOwnComment(scope, writer!, action, thread, commentId, check.Token!);
                if (own.Refusal is { } commentRefusal)
                {
                    return this.Refuse(audit with { CommentId = commentId }, action, commentRefusal);
                }

                comment = own.Comment;
                audit = audit with { CommentId = commentId };
            }
        }

        PullRequestLineAnchor? anchor = null;
        if (lineRequest is not null)
        {
            var checkedAnchor = await this.CheckAnchorAsync(scope, lineRequest, anchoredLines, ct).ConfigureAwait(false);
            if (checkedAnchor.Refusal is { } anchorRefusal)
            {
                return this.Refuse(audit, action, anchorRefusal);
            }

            anchor = checkedAnchor.Anchor;
        }

        var opened = await access.OpenAsync(caller.UserId!.Value, check.Token!.Id, ct).ConfigureAwait(false);
        if (opened is null)
        {
            // The user deleted the token between the check and the write.
            var noToken = PullRequestWriteAccess.NoTokenRefusal(scope, PullRequestWritePurpose.Comment);
            return this.Refuse(audit, action, new Refusal(noToken.Code, noToken.Message));
        }

        PullRequestCommentWritten written;
        try
        {
            written = await write(writer!, new WriteInput(scope.Target!, opened.Credential, thread, anchor, comment), ct).ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception)
        {
            return await this.FailedAsync(audit, action, scope, opened.Stored, exception, ct).ConfigureAwait(false);
        }

        // The provider confirmed the write. When the read afterwards fails, the answer stays a success without a state,
        // so the caller does not post the comment a second time. The audit event is written in any case, after the read,
        // because the key of a new thread on GitHub and Forgejo is known only from the conversation read again.
        PullRequestViewState? state = null;
        if (!readAgain)
        {
            this.RecordWritten(audit, action, written, status);
            return new PullRequestCommentOutcome(null, null, written, null);
        }

        try
        {
            state = await content.AfterWriteAsync(scope, ct).ConfigureAwait(false);
            if (action == PullRequestCommentAction.PostLine && written.ThreadKey is null && written.CommentId is { } created)
            {
                written = written with { ThreadKey = await this.FindLineThreadKeyAsync(scope, created, ct).ConfigureAwait(false) };
            }
            else if (action == PullRequestCommentAction.Delete)
            {
                written = written with { ThreadKey = await this.ThreadKeyAfterDeletionAsync(scope, thread!, comment!, ct).ConfigureAwait(false) };
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, exception);
        }
        finally
        {
            this.RecordWritten(audit, action, written, status);
        }

        return new PullRequestCommentOutcome(null, null, written, state);
    }

    private void RecordWritten(PullRequestCommentAudit? audit, PullRequestCommentAction action, PullRequestCommentWritten written, string? status)
    {
        if (audit is null)
        {
            return;
        }

        audit = action is PullRequestCommentAction.Post or PullRequestCommentAction.PostLine && written.ThreadKey is { Length: > 0 } createdThread
            ? audit with { CommentId = written.CommentId, ProviderThreadId = createdThread }
            : audit with { CommentId = written.CommentId };
        switch (action)
        {
            case PullRequestCommentAction.Post or PullRequestCommentAction.PostLine:
                auditLog.PullRequestCommentPosted(audit);
                break;
            case PullRequestCommentAction.Reply:
                auditLog.PullRequestCommentReplied(audit);
                break;
            case PullRequestCommentAction.Edit:
                auditLog.PullRequestCommentEdited(audit);
                break;
            case PullRequestCommentAction.Delete:
                auditLog.PullRequestCommentDeleted(audit);
                break;
            default:
                auditLog.PullRequestThreadStatusChanged(audit, status!);
                break;
        }
    }

    // The key of the thread that holds one of the comments, in the conversation that ProPR read again after the write, or
    // null when no thread holds one of them.
    // The key of the thread on a file that holds a comment on lines that the provider just created. Only threads on files
    // are searched, because Forgejo numbers reviews and review comments separately, so a review summary can carry the
    // same identifier as the new comment.
    private async Task<string?> FindLineThreadKeyAsync(PullRequestViewWriteScope scope, string commentId, CancellationToken ct)
    {
        var conversation = await content.ReadConversationForWriteAsync(scope, ct).ConfigureAwait(false);
        return conversation.Threads?
            .FirstOrDefault(thread => thread.Kind == PullRequestViewThreadKind.File &&
                                      thread.Comments.Any(comment => string.Equals(comment.CommentId, commentId, StringComparison.Ordinal)))?
            .ThreadId;
    }

    // The key of the thread that holds the other comments of a thread after one of its comments was deleted, or null when
    // no comment remains. A thread with a thread object at the provider, such as an Azure DevOps thread, a GitLab
    // discussion or a GitHub review thread, keeps its key. Forgejo has no thread object, and the key of a Forgejo thread
    // on a line holds its first comment, so ProPR looks for the thread of the same kind on the same path, side and line
    // that holds one of the other comments. A comment identifier is never looked up in the whole conversation, because
    // Azure DevOps numbers the comments of every thread from 1.
    private async Task<string?> ThreadKeyAfterDeletionAsync(
        PullRequestViewWriteScope scope,
        PullRequestViewThread thread,
        PullRequestViewComment deleted,
        CancellationToken ct)
    {
        var remaining = thread.Comments
            .Select(other => other.CommentId)
            .Where(other => !string.Equals(other, deleted.CommentId, StringComparison.Ordinal))
            .ToList();
        if (remaining.Count == 0)
        {
            return null;
        }

        if (thread.ProviderThreadId is not null)
        {
            return thread.ThreadId;
        }

        var conversation = await content.ReadConversationForWriteAsync(scope, ct).ConfigureAwait(false);
        return conversation.Threads?
            .FirstOrDefault(candidate => candidate.Kind == thread.Kind &&
                                         string.Equals(candidate.FilePath, thread.FilePath, StringComparison.Ordinal) &&
                                         candidate.Line == thread.Line &&
                                         candidate.OldLine == thread.OldLine &&
                                         candidate.Comments.Any(comment => remaining.Contains(comment.CommentId, StringComparer.Ordinal)))?
            .ThreadId;
    }

    // The revision, the file and the lines of a comment on lines, checked against the current diff of the pull request.
    // With the text of the lines, a comment that the user wrote on an earlier revision follows its lines to the current one.
    private async Task<AnchorCheck> CheckAnchorAsync(
        PullRequestViewWriteScope scope,
        PullRequestLineCommentRequest request,
        IReadOnlyList<string>? anchoredLines,
        CancellationToken ct)
    {
        var read = await content.ReadFileForWriteAsync(scope, request.RevisionKey, request.Path, ct).ConfigureAwait(false);
        if (read.Failure is not null)
        {
            return AnchorCheck.Refused(NotLiveRefusal());
        }

        switch (read.Outcome)
        {
            case PullRequestViewChangesOutcome.RevisionChanged when anchoredLines is not null:
                return await this.FollowLinesAsync(scope, request, anchoredLines, read.Revision, ct).ConfigureAwait(false);
            case PullRequestViewChangesOutcome.RevisionChanged:
                return AnchorCheck.Refused(
                    new Refusal(
                        PullRequestCommentRefusals.RevisionChanged,
                        "The pull request has a new revision. Load its changes again and choose the line.",
                        Revision: read.Revision));
            case PullRequestViewChangesOutcome.FileNotChanged:
                return AnchorCheck.Refused(
                    new Refusal(PullRequestCommentRefusals.LineOutsideDiff, "The file is not part of the changes of this pull request."));
        }

        if (read.Diff is not { Availability: FileDiffAvailability.Available, UnifiedDiff: { Length: > 0 } diff })
        {
            return AnchorCheck.Refused(
                new Refusal(PullRequestCommentRefusals.LineOutsideDiff, "ProPR has no diff of this file, so the comment cannot be placed on a line."));
        }

        var oldSide = request.Side == PullRequestDiffSide.Old;
        var first = request.StartLine ?? request.Line;
        if (!UnifiedDiffHunks.Covers(diff, oldSide, first, request.Line) ||
            (request.OldLine is { } oldLine && !UnifiedDiffHunks.Covers(diff, true, oldLine, oldLine)))
        {
            var lines = first < request.Line
                ? $"Lines {first.ToString(CultureInfo.InvariantCulture)} to {request.Line.ToString(CultureInfo.InvariantCulture)} of {request.Path} are not part of one hunk of the diff. Choose lines of the diff."
                : $"Line {request.Line.ToString(CultureInfo.InvariantCulture)} of {request.Path} is not part of the diff. Choose a line of the diff.";
            return AnchorCheck.Refused(new Refusal(PullRequestCommentRefusals.LineOutsideDiff, lines));
        }

        var file = read.File!;
        return new AnchorCheck(
            new PullRequestLineAnchor(
                read.Revision,
                file.Path,
                file.OriginalPath,
                file.ChangeType,
                request.Side,
                request.Line,
                first < request.Line ? first : null,
                request.OldLine,
                request.StartColumn,
                request.EndColumn), diff, null);
    }

    private static Refusal NotLiveRefusal() =>
        new(PullRequestCommentRefusals.NotLive, "ProPR cannot read the changes of this pull request live now, so commenting is not possible.");

    // The checks that do not depend on a thread: role, coverage and live read, tenant switch and covering token.
    private Task<PullRequestWriteCheck> CheckAsync(
        PullRequestCommentCaller caller,
        PullRequestViewWriteScope scope,
        IPullRequestCommentWriter? writer,
        CancellationToken ct) =>
        access.CheckAsync(caller.UserId, caller.MayWrite, scope, writer is not null, PullRequestWritePurpose.Comment, ct);

    // The thread of a reply or a status change in the current conversation, and whether the provider and the thread
    // allow the action.
    private async Task<(PullRequestViewThread? Thread, Refusal? Refusal)> LocateThreadAsync(
        PullRequestViewWriteScope scope,
        IPullRequestCommentWriter writer,
        PullRequestCommentAction action,
        string threadKey,
        CancellationToken ct)
    {
        var conversation = await content.ReadConversationForWriteAsync(scope, ct).ConfigureAwait(false);
        if (conversation.Threads is not { } threads)
        {
            return (null,
                new Refusal(
                    PullRequestCommentRefusals.NotLive, "ProPR cannot read the conversation of this pull request live now, so commenting is not possible."));
        }

        var thread = threads.FirstOrDefault(candidate => string.Equals(candidate.ThreadId, threadKey, StringComparison.Ordinal));
        if (thread is null)
        {
            return (null, new Refusal(PullRequestCommentRefusals.ThreadNotFound, "The thread no longer exists."));
        }

        if (thread.Kind == PullRequestViewThreadKind.Activity)
        {
            return (null, new Refusal(PullRequestCommentRefusals.ActionUnsupported, ProviderEntryMessage(action)));
        }

        if (action == PullRequestCommentAction.Status && !AcceptsStatus(thread, writer.Capabilities))
        {
            return (null, new Refusal(
                PullRequestCommentRefusals.ActionUnsupported,
                writer.Capabilities.StatusNote ?? $"{ProviderName(scope.Identity.Provider)} has no status for this thread."));
        }

        return (thread, null);
    }

    // The comment of an edit or a deletion in its thread, and whether the provider allows the action on the kind of the
    // thread and the comment belongs to the account of the token. The author comes from the conversation that ProPR read
    // with the connection of the client, and the account from the last verification of the token.
    private static (PullRequestViewComment? Comment, Refusal? Refusal) LocateOwnComment(
        PullRequestViewWriteScope scope,
        IPullRequestCommentWriter writer,
        PullRequestCommentAction action,
        PullRequestViewThread thread,
        string commentId,
        PersonalScmCredentialDto token)
    {
        var comment = thread.Comments.FirstOrDefault(candidate => string.Equals(candidate.CommentId, commentId, StringComparison.Ordinal));
        if (comment is null)
        {
            return (null, new Refusal(PullRequestCommentRefusals.CommentNotFound, "The comment no longer exists."));
        }

        if (comment.IsSystem)
        {
            return (null, new Refusal(PullRequestCommentRefusals.ActionUnsupported, ProviderEntryMessage(action)));
        }

        var kinds = action == PullRequestCommentAction.Edit ? writer.Capabilities.EditableKinds : writer.Capabilities.DeletableKinds;
        if (!kinds.Contains(thread.Kind))
        {
            return (null, new Refusal(
                PullRequestCommentRefusals.ActionUnsupported,
                $"ProPR cannot {(action == PullRequestCommentAction.Edit ? "edit" : "delete")} this kind of comment on {ProviderName(scope.Identity.Provider)}."));
        }

        var author = comment.AuthorLogin?.Trim();
        var account = token.AccountLogin.Trim();
        if (comment.IsAiAuthored || string.IsNullOrEmpty(author) || string.IsNullOrEmpty(account) ||
            !string.Equals(author, account, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new Refusal(
                PullRequestCommentRefusals.NotOwnComment,
                $"You can edit and delete only comments of the account {token.AccountLogin} of your token {token.DisplayName}."));
        }

        return (comment, null);
    }

    private async Task<PullRequestCommentOutcome> FailedAsync(
        PullRequestCommentAudit audit,
        PullRequestCommentAction action,
        PullRequestViewWriteScope scope,
        StoredPersonalScmCredential stored,
        PullRequestWriteException exception,
        CancellationToken ct)
    {
        var provider = ProviderName(scope.Identity.Provider);
        var token = stored.Credential;
        LogWriteFailed(logger, scope.Identity.Provider, action, exception.Failure, exception.ProviderStatus);
        Refusal refusal;
        switch (exception.Failure)
        {
            case PullRequestWriteFailure.TokenRefused:
                var message = await access.RecordRefusedAsync(stored, scope.Identity.Provider, ct).ConfigureAwait(false);
                refusal = new Refusal(PullRequestCommentRefusals.TokenRefused, message);
                break;
            case PullRequestWriteFailure.TokenPermission:
                refusal = new Refusal(PullRequestCommentRefusals.TokenPermission, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.Throttled:
                var wait = exception.RetryAfter is { } after && after > TimeSpan.Zero ? after : TimeSpan.FromMinutes(1);
                refusal = new Refusal(
                    PullRequestCommentRefusals.Throttled,
                    $"{provider} limits the requests of your account. Try again in {Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.",
                    exception.ProviderStatus,
                    wait);
                break;
            case PullRequestWriteFailure.NotFound when action is PullRequestCommentAction.Post or PullRequestCommentAction.PostLine:
                refusal = new Refusal(
                    PullRequestCommentRefusals.TokenPermission,
                    $"{provider} did not find the pull request with your token {token.DisplayName}. Check that the token reaches the repository.",
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.NotFound when action is PullRequestCommentAction.Edit or PullRequestCommentAction.Delete:
                await this.ReadAgainAsync(scope, ct).ConfigureAwait(false);
                refusal = new Refusal(
                    PullRequestCommentRefusals.CommentNotFound,
                    $"{provider} did not find the comment with your token {token.DisplayName}. Check that the token reaches the repository and that the comment still appears in the conversation.",
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.NotFound:
                await this.ReadAgainAsync(scope, ct).ConfigureAwait(false);
                refusal = new Refusal(
                    PullRequestCommentRefusals.ThreadNotFound,
                    $"{provider} did not find the thread with your token {token.DisplayName}. Check that the token reaches the repository and that the thread still appears in the conversation.",
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.SameAccountAsConnection:
                var sameAccount = PullRequestWriteAccess.SameAccountRefusal(token, scope, PullRequestWritePurpose.Comment);
                refusal = new Refusal(sameAccount.Code, sameAccount.Message);
                break;
            case PullRequestWriteFailure.Rejected:
                refusal = new Refusal(PullRequestCommentRefusals.WriteRefused, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.Unconfirmed:
                await this.ReadAgainAsync(scope, ct).ConfigureAwait(false);
                refusal = new Refusal(
                    PullRequestCommentRefusals.WriteUnconfirmed,
                    action switch
                    {
                        PullRequestCommentAction.Status => $"{provider} did not confirm the status change. Check the thread before you change it again.",
                        PullRequestCommentAction.Edit => $"{provider} did not confirm the change of the comment. Check the comment before you save it again.",
                        PullRequestCommentAction.Delete =>
                            $"{provider} did not confirm the deletion. Check whether the comment still appears before you delete it again.",
                        _ => $"{provider} did not confirm the comment. Check whether it appears before you post it again.",
                    },
                    exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.AnchorRefused:
                refusal = new Refusal(PullRequestCommentRefusals.AnchorRefused, exception.Message, exception.ProviderStatus);
                break;
            case PullRequestWriteFailure.RevisionChanged:
                refusal = new Refusal(
                    PullRequestCommentRefusals.RevisionChanged,
                    $"{provider} reports a new revision of the pull request. Load its changes again and choose the line.",
                    exception.ProviderStatus,
                    Revision: await this.CurrentRevisionAsync(scope, ct).ConfigureAwait(false));
                break;
            case PullRequestWriteFailure.ConnectionUnavailable:
                refusal = new Refusal(PullRequestCommentRefusals.NotLive, "ProPR cannot read this pull request live now, so commenting is not possible.");
                break;
            default:
                refusal = new Refusal(
                    PullRequestCommentRefusals.ProviderUnavailable,
                    $"ProPR could not reach {provider}, and nothing was written. Try again later.",
                    exception.ProviderStatus);
                break;
        }

        return this.Refuse(audit, action, refusal);
    }

    // The current revision after a provider refused a comment on lines because its head moved. A failed read answers
    // without a revision, and the caller loads the changes again.
    private async Task<PullRequestViewRevision> CurrentRevisionAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        try
        {
            return await content.ReadRevisionForWriteAsync(scope, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogReadAgainFailed(logger, exception);
            return PullRequestViewRevision.None;
        }
    }

    // Reads the conversation again after a write whose outcome is unknown or that found no thread, so the next poll shows
    // the conversation as it is. A failure of this read leaves the copy as it is and does not change the answer.
    private async Task ReadAgainAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        try
        {
            await content.AfterWriteAsync(scope, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogReadAgainFailed(logger, exception);
        }
    }

    private PullRequestCommentOutcome Refuse(PullRequestCommentAudit? audit, PullRequestCommentAction action, Refusal refusal)
    {
        if (audit is not null)
        {
            auditLog.PullRequestCommentRefused(audit, ActionName(action), refusal.Code);
        }

        return PullRequestCommentOutcome.Refused(refusal.Code, refusal.Message, refusal.RetryAfter, refusal.ProviderStatus, refusal.Revision);
    }

    private IPullRequestCommentWriter? WriterFor(ScmProvider provider) => writers.FirstOrDefault(writer => writer.Provider == provider);

    private static PullRequestCommentAudit? Audit(PullRequestCommentCaller caller, PullRequestViewWriteScope scope, Guid? credentialId) =>
        caller.UserId is { } userId
            ? new PullRequestCommentAudit(
                userId,
                scope.Location.ClientId,
                credentialId,
                scope.Identity.Provider.ToString(),
                scope.Identity.HostBaseUrl,
                scope.Identity.RepositoryId,
                scope.Identity.Number)
            : null;

    private static string ActionName(PullRequestCommentAction action) => action switch
    {
        PullRequestCommentAction.Post => "post",
        PullRequestCommentAction.Reply => "reply",
        PullRequestCommentAction.PostLine => "line_comment",
        PullRequestCommentAction.Edit => "edit",
        PullRequestCommentAction.Delete => "delete",
        _ => "status",
    };

    private static string ProviderEntryMessage(PullRequestCommentAction action) =>
        action is PullRequestCommentAction.Edit or PullRequestCommentAction.Delete
            ? "Entries that the provider wrote itself cannot be edited or deleted."
            : "Entries that the provider wrote itself take no replies and no status.";

    // A thread accepts a status when the provider offers status changes and the thread is a general or file thread with a
    // status and a provider thread: GitHub issue comments, review summaries and GitLab comments without a discussion
    // status have none.
    private static bool AcceptsStatus(PullRequestViewThread thread, PullRequestCommentCapabilities capabilities) =>
        capabilities.Statuses.Count > 0 &&
        thread.Kind is PullRequestViewThreadKind.General or PullRequestViewThreadKind.File &&
        thread.Status is not null &&
        thread.ProviderThreadId is not null;

    private static string ProviderName(ScmProvider provider) => PullRequestWriteAccess.ProviderName(provider);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A {Action} of a user on a {Provider} pull request failed: {Failure} (provider status {ProviderStatus}).")]
    private static partial void LogWriteFailed(
        ILogger logger,
        ScmProvider provider,
        PullRequestCommentAction action,
        PullRequestWriteFailure failure,
        int? providerStatus);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PR view could not read the conversation again after a write.")]
    private static partial void LogReadAgainFailed(ILogger logger, Exception exception);

    [GeneratedRegex("~{3,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TildeRun();

    private sealed record Refusal(
        string Code,
        string Message,
        int? ProviderStatus = null,
        TimeSpan? RetryAfter = null,
        PullRequestViewRevision? Revision = null);

    // The checked lines of a comment with the diff that holds them, or why they were refused.
    private sealed record AnchorCheck(PullRequestLineAnchor? Anchor, string? Diff, Refusal? Refusal)
    {
        public static AnchorCheck Refused(Refusal refusal) => new(null, null, refusal);
    }

    // What a write sends to the provider: the pull request, the token, the thread of a reply, a status change, an edit or
    // a deletion, the comment of an edit or a deletion, or the checked lines of a comment on lines.
    private sealed record WriteInput(
        PullRequestViewTarget Target,
        ProviderWriteCredential Credential,
        PullRequestViewThread? Thread,
        PullRequestLineAnchor? Anchor,
        PullRequestViewComment? Comment);
}
