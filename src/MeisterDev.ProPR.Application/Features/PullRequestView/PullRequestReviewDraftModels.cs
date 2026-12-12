// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>Where a draft of a review stands.</summary>
public enum PullRequestReviewDraftState
{
    /// <summary>The draft waits for the user to submit the review.</summary>
    InReview = 0,

    /// <summary>A request posts the draft now.</summary>
    Posting = 1,

    /// <summary>
    ///     The provider received the comment and did not confirm it, or the request that posted the draft ended without a
    ///     result. The comment can exist at the provider, so ProPR posts the draft only on a request for this draft.
    /// </summary>
    Unconfirmed = 2,
}

/// <summary>Why the last attempt to post a draft failed.</summary>
/// <param name="Code">A code of <see cref="PullRequestCommentRefusals" />.</param>
/// <param name="Message">What the user needs to know or do.</param>
public sealed record PullRequestReviewDraftRefusal(string Code, string Message);

/// <summary>What a draft writes. ProPR stores it encrypted.</summary>
/// <param name="Action">
///     The write: <see cref="PullRequestCommentAction.Post" />, <see cref="PullRequestCommentAction.PostLine" />,
///     <see cref="PullRequestCommentAction.Reply" /> or <see cref="PullRequestCommentAction.Status" />.
/// </param>
/// <param name="Text">The text of a comment or a reply, or null for a status change.</param>
/// <param name="ThreadKey">The key of the thread of a reply or a status change, as the conversation of the PR view names it.</param>
/// <param name="Status">A name of <see cref="PullRequestThreadStatuses" /> for a status change.</param>
/// <param name="Anchor">The lines of a comment on lines.</param>
/// <param name="AnchoredLines">
///     The text of the lines of <paramref name="Anchor" /> when the user wrote the draft. After a push, ProPR finds the
///     lines by this text.
/// </param>
/// <param name="Refusal">Why the last attempt to post the draft failed, or null.</param>
public sealed record PullRequestReviewDraftContent(
    PullRequestCommentAction Action,
    string? Text,
    string? ThreadKey = null,
    string? Status = null,
    PullRequestLineCommentRequest? Anchor = null,
    IReadOnlyList<string>? AnchoredLines = null,
    PullRequestReviewDraftRefusal? Refusal = null);

/// <summary>A comment, a reply or a status change that a user collected for a review of a pull request.</summary>
/// <param name="Id">The draft.</param>
/// <param name="State">Where the draft stands.</param>
/// <param name="Content">What the draft writes.</param>
/// <param name="CreatedAt">When the user wrote the draft. ProPR posts the drafts in this order.</param>
/// <param name="UpdatedAt">When the user last changed the draft.</param>
public sealed record PullRequestReviewDraft(
    Guid Id,
    PullRequestReviewDraftState State,
    PullRequestReviewDraftContent Content,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The answer to a request that adds or changes a draft.</summary>
/// <param name="Draft">The stored draft, or null when ProPR refused the request.</param>
/// <param name="Refusal">Why ProPR refused the request, or null.</param>
public sealed record PullRequestReviewDraftResult(PullRequestReviewDraft? Draft, PullRequestCommentOutcome? Refusal);

/// <summary>The answer to a change of a draft.</summary>
/// <param name="Draft">The changed draft, or null when ProPR did not change it.</param>
/// <param name="Error">Why the change does not fit the draft, or null.</param>
public sealed record PullRequestReviewDraftChanged(PullRequestReviewDraft? Draft, string? Error = null);

/// <summary>The result of posting one draft of a review.</summary>
/// <param name="DraftId">The draft.</param>
/// <param name="Outcome">The outcome of the write.</param>
public sealed record PullRequestReviewDraftPosted(Guid DraftId, PullRequestCommentOutcome Outcome);

/// <summary>The result of submitting a review.</summary>
/// <param name="Results">The drafts that ProPR tried to post, in their order.</param>
/// <param name="Remaining">The drafts of the user on the pull request afterwards.</param>
/// <param name="State">The state of the pull request after the writes, or null when ProPR wrote nothing or could not read it.</param>
public sealed record PullRequestReviewSubmission(
    IReadOnlyList<PullRequestReviewDraftPosted> Results,
    IReadOnlyList<PullRequestReviewDraft> Remaining,
    PullRequestViewState? State);

/// <summary>How long ProPR keeps the drafts of a review.</summary>
public static class PullRequestReviewDrafts
{
    /// <summary>The kind of a draft as the API names it: <c>comment</c>, <c>line</c>, <c>reply</c> or <c>status</c>.</summary>
    /// <param name="action">What the draft writes.</param>
    public static string KindOf(PullRequestCommentAction action) => action switch
    {
        PullRequestCommentAction.PostLine => "line",
        PullRequestCommentAction.Reply => "reply",
        PullRequestCommentAction.Status => "status",
        _ => "comment",
    };

    /// <summary>
    ///     How long ProPR keeps the drafts of a pull request after it was merged or closed, and a draft on a pull request
    ///     that the index of the client does not list. The reviewed marks have the same period.
    /// </summary>
    public static readonly TimeSpan Retention = PullRequestReviewMarks.Retention;

    /// <summary>
    ///     After this time without a result, a draft in the state <see cref="PullRequestReviewDraftState.Posting" /> counts
    ///     as <see cref="PullRequestReviewDraftState.Unconfirmed" />, for example after the instance that posted it stopped.
    ///     The time is longer than the timeouts of all provider requests of one write together.
    /// </summary>
    public static readonly TimeSpan PostingTimeout = TimeSpan.FromMinutes(10);
}
