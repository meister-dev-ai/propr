// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The comment that a write created, edited or deleted.</summary>
/// <param name="CommentId">The provider identifier of the comment, or null when the provider answered with none.</param>
/// <param name="ThreadKey">
///     The key of the thread that holds the comment, as the conversation of the PR view names it, or null when the key is
///     known only after the next read of the conversation. After a deletion, the key of the thread that holds the other
///     comments of the thread in the conversation read again, which differs on Forgejo when the first comment was deleted,
///     or null when no comment of the thread remains.
/// </param>
public sealed record PullRequestCommentWritten(string? CommentId, string? ThreadKey);

/// <summary>The writes that a provider supports on a pull request.</summary>
/// <param name="Statuses">
///     The status names that a thread with a status accepts, in the names of <see cref="PullRequestThreadStatuses" />;
///     empty when the provider offers no API to change the status of a thread.
/// </param>
/// <param name="StatusNote">Why the provider offers no status change, or null when it offers one.</param>
public sealed record PullRequestCommentCapabilities(IReadOnlyList<string> Statuses, string? StatusNote = null)
{
    /// <summary>The kinds of thread in which the author of a comment can edit it through the API of the provider.</summary>
    public IReadOnlyList<PullRequestViewThreadKind> EditableKinds { get; init; } = [];

    /// <summary>The kinds of thread in which the author of a comment can delete it through the API of the provider.</summary>
    public IReadOnlyList<PullRequestViewThreadKind> DeletableKinds { get; init; } = [];

    /// <summary>General threads and threads on a file, in which every provider edits and deletes the comments of their authors.</summary>
    public static IReadOnlyList<PullRequestViewThreadKind> GeneralAndFileThreads { get; } = [PullRequestViewThreadKind.General, PullRequestViewThreadKind.File];
}

/// <summary>The status names that the PR view sends to change the status of a thread.</summary>
/// <remarks>
///     The names are the thread statuses of Azure DevOps. GitHub and GitLab only resolve and reopen a thread, so
///     <see cref="Active" /> and <see cref="Pending" /> reopen it there and every other name resolves it.
/// </remarks>
public static class PullRequestThreadStatuses
{
    /// <summary>The thread is open.</summary>
    public const string Active = "active";

    /// <summary>The thread is open and waits for an answer.</summary>
    public const string Pending = "pending";

    /// <summary>The thread is resolved.</summary>
    public const string Fixed = "fixed";

    /// <summary>The thread is resolved without a change.</summary>
    public const string WontFix = "wontFix";

    /// <summary>The thread is closed.</summary>
    public const string Closed = "closed";

    /// <summary>The thread describes the intended behaviour.</summary>
    public const string ByDesign = "byDesign";

    /// <summary>Every status name, in the order of the status menu of Azure DevOps.</summary>
    public static IReadOnlyList<string> All { get; } = [Active, Pending, Fixed, WontFix, Closed, ByDesign];

    /// <summary>The names that resolve or reopen a thread on a provider that knows no other statuses.</summary>
    public static IReadOnlyList<string> ResolveOrReopen { get; } = [Active, Fixed];

    /// <summary>Returns the status name in its canonical spelling, or null for an unknown name.</summary>
    /// <param name="status">The name that the caller sent, compared without case.</param>
    public static string? Canonical(string? status) =>
        string.IsNullOrWhiteSpace(status) ? null : All.FirstOrDefault(name => string.Equals(name, status.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the status resolves a thread on a provider that only resolves and reopens threads.</summary>
    /// <param name="status">A canonical status name.</param>
    public static bool Resolves(string status) => status is not (Active or Pending);
}

/// <summary>The codes with which ProPR refuses a comment, a reply, a status change, or the edit or deletion of a comment.</summary>
public static class PullRequestCommentRefusals
{
    /// <summary>The caller's role in the client does not allow writing.</summary>
    public const string CommentRole = "comment_role";

    /// <summary>The tenant of the client does not permit personal tokens.</summary>
    public const string PersonalTokensDisabled = PullRequestWriteRefusals.PersonalTokensDisabled;

    /// <summary>No personal token of the caller covers the repository of the pull request.</summary>
    public const string NoCoveringToken = PullRequestWriteRefusals.NoCoveringToken;

    /// <summary>The provider refused the covering token at its last check or at this write.</summary>
    public const string TokenRefused = PullRequestWriteRefusals.TokenRefused;

    /// <summary>The covering token lacks a permission that the write needs.</summary>
    public const string TokenPermission = "token_permission";

    /// <summary>The covering token belongs to the account of the client's connection.</summary>
    public const string SameAccountAsConnection = PullRequestWriteRefusals.SameAccountAsConnection;

    /// <summary>ProPR cannot read the pull request live with a connection of the client.</summary>
    public const string NotLive = PullRequestWriteRefusals.NotLive;

    /// <summary>The installation has no license for pull request actions.</summary>
    public const string Unlicensed = PullRequestWriteRefusals.Unlicensed;

    /// <summary>The conversation of the pull request holds no thread with the key of the request.</summary>
    public const string ThreadNotFound = "thread_not_found";

    /// <summary>The provider or the thread does not support the requested write.</summary>
    public const string ActionUnsupported = "action_unsupported";

    /// <summary>The provider limited the rate of requests.</summary>
    public const string Throttled = "throttled";

    /// <summary>The provider refused the request.</summary>
    public const string WriteRefused = "write_refused";

    /// <summary>The request reached the provider, but no answer confirmed the write.</summary>
    public const string WriteUnconfirmed = "write_unconfirmed";

    /// <summary>The provider could not be reached before ProPR sent the write.</summary>
    public const string ProviderUnavailable = "provider_unavailable";

    /// <summary>The pull request has another revision than the one whose diff the caller commented on.</summary>
    public const string RevisionChanged = "revision_changed";

    /// <summary>The file or the lines of a comment are not part of the diff of the pull request.</summary>
    public const string LineOutsideDiff = "line_outside_diff";

    /// <summary>The provider refused the position of a comment on lines of a file.</summary>
    public const string AnchorRefused = "anchor_refused";

    /// <summary>The thread of the request holds no comment with the identifier of the request, or the provider no longer has it.</summary>
    public const string CommentNotFound = "comment_not_found";

    /// <summary>The comment to edit or delete was not written by the account of the covering token.</summary>
    public const string NotOwnComment = "not_own_comment";
}

/// <summary>The kind of a write with a personal token.</summary>
public enum PullRequestCommentAction
{
    /// <summary>A general comment on the pull request.</summary>
    Post = 0,

    /// <summary>A reply to a thread.</summary>
    Reply = 1,

    /// <summary>A change of the status of a thread.</summary>
    Status = 2,

    /// <summary>A new thread on lines of a changed file.</summary>
    PostLine = 3,

    /// <summary>A change of the text of a comment of the user.</summary>
    Edit = 4,

    /// <summary>The deletion of a comment of the user.</summary>
    Delete = 5,
}

/// <summary>The user who writes and whether the role in the client allows writing.</summary>
/// <param name="UserId">The user, or null for a caller without a user account, which holds no personal tokens.</param>
/// <param name="MayWrite">Whether the caller holds Client user or Client administrator in the client.</param>
public sealed record PullRequestCommentCaller(Guid? UserId, bool MayWrite)
{
    /// <summary>
    ///     Whether the user holds a membership in the client with the role Client administrator, which a bypass of branch
    ///     policies needs. False for a tenant administrator without such a membership and for a platform administrator.
    /// </summary>
    public bool MayBypass { get; init; }
}

/// <summary>The personal token that ProPR uses for the writes of a user on a pull request.</summary>
/// <param name="CredentialId">The stored token.</param>
/// <param name="DisplayName">The label that the user gave the token.</param>
/// <param name="AccountLogin">The account of the token at its last verification.</param>
public sealed record PullRequestCommentToken(Guid CredentialId, string DisplayName, string AccountLogin);

/// <summary>Whether a user can write on a pull request in a client, and with which token.</summary>
/// <param name="CanComment">Whether the user can post comments, replies and status changes, and edit and delete own comments.</param>
/// <param name="Refusal">The code of <see cref="PullRequestCommentRefusals" /> when the user cannot write; otherwise null.</param>
/// <param name="Message">Why the user cannot write and what to do, or null.</param>
/// <param name="Provider">The provider of the pull request.</param>
/// <param name="Token">The covering token, when one covers the pull request.</param>
/// <param name="Capabilities">The writes that the provider supports.</param>
public sealed record PullRequestCommentAccess(
    bool CanComment,
    string? Refusal,
    string? Message,
    ScmProvider Provider,
    PullRequestCommentToken? Token,
    PullRequestCommentCapabilities Capabilities);

/// <summary>The outcome of a comment, a reply, a status change, or the edit or deletion of a comment.</summary>
/// <param name="Refusal">The code of <see cref="PullRequestCommentRefusals" /> when ProPR did not write; otherwise null.</param>
/// <param name="Message">Why ProPR did not write, or null.</param>
/// <param name="Written">The created comment of a comment or a reply, and the edited or deleted comment with the key of its thread afterwards.</param>
/// <param name="State">The state of the pull request after the write, read again from the provider.</param>
/// <param name="RetryAfter">For a throttled write, how long to wait before the next attempt.</param>
/// <param name="ProviderStatus">The HTTP status of a refusing provider answer, when there was one.</param>
/// <param name="Revision">
///     For <see cref="PullRequestCommentRefusals.RevisionChanged" />, the current revision of the pull request, or
///     <see cref="PullRequestViewRevision.None" /> when ProPR could not read it; null for every other outcome.
/// </param>
public sealed record PullRequestCommentOutcome(
    string? Refusal,
    string? Message,
    PullRequestCommentWritten? Written,
    PullRequestViewState? State,
    TimeSpan? RetryAfter = null,
    int? ProviderStatus = null,
    PullRequestViewRevision? Revision = null)
{
    /// <summary>Whether ProPR carried out the write.</summary>
    public bool Succeeded => this.Refusal is null;

    /// <summary>A refusal with a code and a message.</summary>
    public static PullRequestCommentOutcome Refused(
        string refusal,
        string message,
        TimeSpan? retryAfter = null,
        int? providerStatus = null,
        PullRequestViewRevision? revision = null) =>
        new(refusal, message, null, null, retryAfter, providerStatus, revision);
}

/// <summary>The side of the diff of a file that a comment on lines refers to.</summary>
public enum PullRequestDiffSide
{
    /// <summary>The file at the head: added lines and context lines.</summary>
    New = 0,

    /// <summary>The file at the base: removed lines and context lines.</summary>
    Old = 1,
}

/// <summary>The lines of a changed file on which a user starts a thread, as the Changes tab of the PR view sends them.</summary>
/// <param name="RevisionKey">The <see cref="PullRequestViewRevision.Key" /> of the revision whose diff the user saw.</param>
/// <param name="Path">The path of the file as the file list gives it: the path at the head, and for a deleted file the path at the base.</param>
/// <param name="Side">The side of the diff of the lines.</param>
/// <param name="Line">The line on that side, from 1; for a range of lines, its last line.</param>
/// <param name="StartLine">The first line of a range on the same side, or null for one line.</param>
/// <param name="OldLine">For a context line on the new side, its line on the old side, or null. Only GitLab uses it.</param>
/// <param name="StartColumn">The column of the first selected character, from 1, or null. Only Azure DevOps uses it.</param>
/// <param name="EndColumn">The column after the last selected character, from 1, or null. Only Azure DevOps uses it.</param>
/// <param name="Quote">The selected text, which ProPR appends to the comment as a quote, or null.</param>
public sealed record PullRequestLineCommentRequest(
    string RevisionKey,
    string Path,
    PullRequestDiffSide Side,
    int Line,
    int? StartLine = null,
    int? OldLine = null,
    int? StartColumn = null,
    int? EndColumn = null,
    string? Quote = null);

/// <summary>The lines of a changed file that a new thread is anchored to, after ProPR checked them against the diff.</summary>
/// <param name="Revision">The revision of the diff that the user saw, which the writer names to the provider.</param>
/// <param name="Path">The path of the file at the head; for a deleted file, the path at the base.</param>
/// <param name="OriginalPath">The path of a renamed file at the base, from the file list of the revision, or null.</param>
/// <param name="ChangeType">Whether the pull request adds, edits, deletes or renames the file.</param>
/// <param name="Side">The side of the diff of the lines.</param>
/// <param name="Line">The line on that side; for a range of lines, its last line.</param>
/// <param name="StartLine">The first line of a range on the same side, or null for one line.</param>
/// <param name="OldLine">For a context line on the new side, its line on the old side, or null.</param>
/// <param name="StartColumn">The column of the first selected character, from 1, or null.</param>
/// <param name="EndColumn">The column after the last selected character, from 1, or null.</param>
public sealed record PullRequestLineAnchor(
    PullRequestViewRevision Revision,
    string Path,
    string? OriginalPath,
    ChangeType ChangeType,
    PullRequestDiffSide Side,
    int Line,
    int? StartLine,
    int? OldLine,
    int? StartColumn,
    int? EndColumn)
{
    /// <summary>The path of the file on the side of the lines: the path at the base for the old side of a renamed file.</summary>
    public string SidePath => this.Side == PullRequestDiffSide.Old ? this.OriginalPath ?? this.Path : this.Path;

    /// <summary>The path of the file at the base: the original path of a renamed file, otherwise the path.</summary>
    public string BasePath => this.OriginalPath ?? this.Path;
}
