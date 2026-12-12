// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>Whether the caller can comment on the pull request in the client, and with which personal token.</summary>
/// <param name="CanComment">True when ProPR would accept a comment of the caller now.</param>
/// <param name="Code">
///     Why the caller cannot comment: <c>unlicensed</c> when the installation has no license for pull request actions,
///     <c>comment_role</c>, <c>elevation_required</c>, <c>not_live</c>, <c>personal_tokens_disabled</c>,
///     <c>no_covering_token</c> or <c>token_refused</c>; null when the caller can comment.
/// </param>
/// <param name="Message">What the caller needs to know or do, when the caller cannot comment.</param>
/// <param name="Provider">The provider family of the pull request.</param>
/// <param name="Token">The personal token ProPR would use; null when the caller has none that covers the pull request.</param>
/// <param name="Statuses">
///     The thread statuses the caller can set on this provider: every Azure DevOps status, <c>active</c> and <c>fixed</c>
///     on GitHub and GitLab for a thread that has a status, and none on Forgejo.
/// </param>
/// <param name="StatusNote">Why the caller cannot set a status on this provider, when the provider offers none.</param>
/// <param name="EditableThreadKinds">
///     The kinds of thread in which the caller can edit the comments of the account of <c>token</c>: <c>general</c> and
///     <c>file</c> on every provider, and <c>reviewSummary</c> on GitHub.
/// </param>
/// <param name="DeletableThreadKinds">
///     The kinds of thread in which the caller can delete the comments of the account of <c>token</c>: <c>general</c> and
///     <c>file</c> on every provider. No provider deletes a review summary.
/// </param>
public sealed record PullRequestCommentAccessResponse(
    bool CanComment,
    string? Code,
    string? Message,
    ScmProvider Provider,
    PullRequestCommentTokenResponse? Token,
    IReadOnlyList<string> Statuses,
    string? StatusNote,
    IReadOnlyList<PullRequestViewThreadKind> EditableThreadKinds,
    IReadOnlyList<PullRequestViewThreadKind> DeletableThreadKinds)
{
    internal static PullRequestCommentAccessResponse From(PullRequestCommentAccess access) =>
        new(
            access.CanComment,
            access.Refusal,
            access.Message,
            access.Provider,
            access.Token is { } token ? new PullRequestCommentTokenResponse(token.CredentialId, token.DisplayName, token.AccountLogin) : null,
            access.Capabilities.Statuses,
            access.Capabilities.StatusNote,
            access.Capabilities.EditableKinds,
            access.Capabilities.DeletableKinds);
}

/// <summary>The personal token ProPR uses for the caller's comments on a pull request.</summary>
/// <param name="CredentialId">The identifier of the stored token.</param>
/// <param name="DisplayName">The label the user gave the token.</param>
/// <param name="AccountLogin">The account of the token at the provider, under which the comments appear.</param>
public sealed record PullRequestCommentTokenResponse(Guid CredentialId, string DisplayName, string AccountLogin);

/// <summary>A comment to post on a pull request: a general comment, or with <c>anchor</c> a new thread on lines of a changed file.</summary>
/// <param name="Text">
///     The text, 1 to 8,000 characters, which ProPR posts unchanged. With a quote, the text and the quote together hold
///     at most 8,000 characters.
/// </param>
/// <param name="Anchor">The lines of a changed file on which the comment starts a thread, or null for a general comment.</param>
public sealed record PullRequestCommentRequest(string? Text, PullRequestCommentAnchorRequest? Anchor = null);

/// <summary>The lines of a changed file on which a comment starts a thread.</summary>
/// <param name="RevisionKey">The key of the revision whose diff the user saw, as the file list gives it in <c>revisionKey</c>.</param>
/// <param name="Path">The path of the file as the file list gives it in <c>filePath</c>.</param>
/// <param name="Side">
///     <c>new</c> for a line of the file at the head, an added line or a context line, and <c>old</c> for a line of the
///     file at the base, a removed line or a context line.
/// </param>
/// <param name="Line">The line on that side, from 1; for a range of lines, its last line.</param>
/// <param name="StartLine">The first line of a range on the same side, or null for one line.</param>
/// <param name="OldLine">For a context line on the side <c>new</c>, its line on the old side, or null. GitLab anchors a context line on both lines.</param>
/// <param name="StartColumn">The column of the first selected character, from 1, or null. Azure DevOps anchors the thread on the selection.</param>
/// <param name="EndColumn">The column after the last selected character, from 1, or null.</param>
/// <param name="Quote">The selected text, at most 1,500 characters, which ProPR appends to the text as a quote, or null.</param>
public sealed record PullRequestCommentAnchorRequest(
    string? RevisionKey,
    string? Path,
    string? Side,
    int? Line,
    int? StartLine,
    int? OldLine,
    int? StartColumn,
    int? EndColumn,
    string? Quote);

/// <summary>A reply to a thread of a pull request.</summary>
/// <param name="ThreadKey">The key of the thread, as the conversation returns it in <c>threadId</c>.</param>
/// <param name="Text">The text, 1 to 8,000 characters, which ProPR posts unchanged.</param>
public sealed record PullRequestCommentReplyRequest(string? ThreadKey, string? Text);

/// <summary>A new text for a comment of the account of the caller's personal token.</summary>
/// <param name="ThreadKey">The key of the thread of the comment, as the conversation returns it in <c>threadId</c>.</param>
/// <param name="CommentId">The identifier of the comment, as the conversation returns it in <c>commentId</c>.</param>
/// <param name="Text">The new text, 1 to 8,000 characters, which ProPR sends unchanged.</param>
public sealed record PullRequestOwnCommentEditRequest(string? ThreadKey, string? CommentId, string? Text);

/// <summary>A new status for a thread of a pull request.</summary>
/// <param name="ThreadKey">The key of the thread, as the conversation returns it in <c>threadId</c>.</param>
/// <param name="Status">
///     <c>active</c>, <c>pending</c>, <c>fixed</c>, <c>wontFix</c>, <c>closed</c> or <c>byDesign</c>, of which the
///     provider accepts the names in <c>statuses</c> of the comment access.
/// </param>
public sealed record PullRequestThreadStatusRequest(string? ThreadKey, string? Status);

/// <summary>The result of a write on a pull request.</summary>
/// <param name="CommentId">The provider identifier of the created, edited or deleted comment; null for a status change.</param>
/// <param name="ThreadKey">
///     The key of the thread that holds the comment or whose status changed. After a deletion, the key of the thread that
///     holds the other comments of the thread, which differs on Forgejo when the first comment was deleted, or null when no
///     comment of the thread remains or the conversation could not be read again.
/// </param>
/// <param name="State">The state of the PR view after the write, for the next poll.</param>
public sealed record PullRequestCommentWrittenResponse(string? CommentId, string? ThreadKey, PullRequestViewStateResponse? State)
{
    internal static PullRequestCommentWrittenResponse From(PullRequestCommentOutcome outcome) =>
        new(
            outcome.Written?.CommentId,
            outcome.Written?.ThreadKey,
            outcome.State is { } state ? PullRequestViewStateResponse.From(state) : null);
}

/// <summary>The answer when ProPR did not write, or the provider did not confirm the write.</summary>
/// <param name="Error">What the caller needs to know or do.</param>
/// <param name="Code">
///     <c>comment_role</c>, <c>personal_tokens_disabled</c>, <c>no_covering_token</c>, <c>token_refused</c>,
///     <c>token_permission</c>, <c>same_account_as_connection</c>, <c>not_live</c>, <c>thread_not_found</c>,
///     <c>action_unsupported</c>, <c>throttled</c>, <c>write_refused</c>, <c>write_unconfirmed</c>,
///     <c>provider_unavailable</c>, for a comment on lines <c>revision_changed</c>, <c>line_outside_diff</c> or
///     <c>anchor_refused</c>, and for an edit or a deletion <c>comment_not_found</c> or <c>not_own_comment</c>.
/// </param>
/// <param name="RetryAfterSeconds">For <c>throttled</c>, the seconds after which the caller tries again, as in the Retry-After header.</param>
/// <param name="ProviderStatus">The HTTP status of the provider's answer, when the provider answered.</param>
/// <param name="Revision">
///     For <c>revision_changed</c>, the current revision of the pull request, whose file list the caller loads again; its
///     head commit is null when ProPR could not read it. Null for every other code.
/// </param>
public sealed record PullRequestCommentRefusedResponse(
    string Error,
    string Code,
    int? RetryAfterSeconds,
    int? ProviderStatus,
    PullRequestViewRevisionResponse? Revision = null)
{
    internal static PullRequestCommentRefusedResponse From(PullRequestCommentOutcome outcome) =>
        new(
            outcome.Message!,
            outcome.Refusal!,
            outcome.RetryAfter is { } wait ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : null,
            outcome.ProviderStatus,
            outcome.Revision is { } revision ? PullRequestViewRevisionResponse.From(revision) : null);
}
