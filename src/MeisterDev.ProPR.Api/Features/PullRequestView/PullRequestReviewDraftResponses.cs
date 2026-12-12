// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>A new draft of the caller's review. The given fields decide what the draft writes.</summary>
/// <param name="Text">
///     The text, 1 to 8,000 characters. Alone, it is a general comment, with <paramref name="ThreadKey" /> a reply, and with
///     <paramref name="Anchor" /> a comment on lines.
/// </param>
/// <param name="ThreadKey">The key of the thread of a reply or a status change, as the conversation returns it in <c>threadId</c>.</param>
/// <param name="Status">
///     The new status of the thread <paramref name="ThreadKey" />, one of the statuses of the comment access. A draft holds a
///     text or a status.
/// </param>
/// <param name="Anchor">The lines of a changed file on which the comment starts a thread.</param>
/// <param name="ChatMessageId">
///     For a comment that the chat prepared, the id of its message. The draft gets this id, and the conversation then shows
///     whether the comment is in the review, posted or discarded. Null for a comment that the user wrote.
/// </param>
public sealed record PullRequestReviewDraftRequest(
    string? Text,
    string? ThreadKey = null,
    string? Status = null,
    PullRequestCommentAnchorRequest? Anchor = null,
    Guid? ChatMessageId = null);

/// <summary>The drafts that a submission of the review posts.</summary>
/// <param name="DraftIds">
///     The ids of the drafts that the user saw before the submission. ProPR posts them in the order of the review and leaves
///     out an id that the review does not hold.
/// </param>
public sealed record PullRequestReviewSubmitRequest(IReadOnlyList<Guid>? DraftIds);

/// <summary>A change of a draft.</summary>
/// <param name="Text">The new text of a comment or a reply, 1 to 8,000 characters, or null to keep it.</param>
/// <param name="Status">The new status of a status change, or null to keep it.</param>
/// <param name="General">
///     Whether a comment on lines becomes a general comment, for example because the lines no longer exist. It has no effect
///     on other drafts.
/// </param>
public sealed record PullRequestReviewDraftChangeRequest(string? Text = null, string? Status = null, bool General = false);

/// <summary>The drafts of the caller's review of a pull request.</summary>
/// <param name="Drafts">The drafts in the order in which the caller wrote them.</param>
public sealed record PullRequestReviewDraftsResponse(IReadOnlyList<PullRequestReviewDraftResponse> Drafts)
{
    internal static PullRequestReviewDraftsResponse From(IReadOnlyList<PullRequestReviewDraft> drafts) =>
        new([.. drafts.Select(PullRequestReviewDraftResponse.From)]);
}

/// <summary>A draft of the caller's review.</summary>
/// <param name="Id">The draft.</param>
/// <param name="Kind">What the draft writes: <c>comment</c>, <c>line</c>, <c>reply</c> or <c>status</c>.</param>
/// <param name="State">
///     <c>in_review</c> until the caller submits the review, <c>posting</c> while a request posts the draft, or
///     <c>unconfirmed</c> when the provider did not confirm the write, so the comment can exist already.
/// </param>
/// <param name="Text">The text of a comment or a reply, or null for a status change.</param>
/// <param name="ThreadKey">The key of the thread of a reply or a status change, or null.</param>
/// <param name="Status">The new status of a status change, or null.</param>
/// <param name="Anchor">The lines of a comment on lines, or null.</param>
/// <param name="RefusalCode">The code of the last refusal, as in the answers of the comment endpoints, or null.</param>
/// <param name="RefusalMessage">What the caller needs to know or do after the last refusal, or null.</param>
/// <param name="CreatedAt">When the caller wrote the draft.</param>
/// <param name="UpdatedAt">When the caller last changed the draft.</param>
public sealed record PullRequestReviewDraftResponse(
    Guid Id,
    string Kind,
    string State,
    string? Text,
    string? ThreadKey,
    string? Status,
    PullRequestCommentAnchorRequest? Anchor,
    string? RefusalCode,
    string? RefusalMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    internal static PullRequestReviewDraftResponse From(PullRequestReviewDraft draft) =>
        new(
            draft.Id,
            PullRequestReviewDrafts.KindOf(draft.Content.Action),
            draft.State switch
            {
                PullRequestReviewDraftState.Posting => "posting",
                PullRequestReviewDraftState.Unconfirmed => "unconfirmed",
                _ => "in_review",
            },
            draft.Content.Text,
            draft.Content.ThreadKey,
            draft.Content.Status,
            draft.Content.Anchor is { } anchor
                ? new PullRequestCommentAnchorRequest(
                    anchor.RevisionKey,
                    anchor.Path,
                    anchor.Side == PullRequestDiffSide.Old ? "old" : "new",
                    anchor.Line,
                    anchor.StartLine,
                    anchor.OldLine,
                    anchor.StartColumn,
                    anchor.EndColumn,
                    anchor.Quote)
                : null,
            draft.Content.Refusal?.Code,
            draft.Content.Refusal?.Message,
            draft.CreatedAt,
            draft.UpdatedAt);
}

/// <summary>The result of submitting a review.</summary>
/// <param name="Results">
///     The drafts that ProPR tried to post, in their order. After a refusal that concerns every draft, such as
///     <c>token_refused</c> or <c>throttled</c>, ProPR tries no further draft.
/// </param>
/// <param name="Drafts">The drafts that remain in the review: refused, unconfirmed and not tried ones.</param>
/// <param name="State">The state of the PR view after the writes, or null when ProPR wrote nothing or could not read it.</param>
public sealed record PullRequestReviewSubmissionResponse(
    IReadOnlyList<PullRequestReviewDraftResultResponse> Results,
    IReadOnlyList<PullRequestReviewDraftResponse> Drafts,
    PullRequestViewStateResponse? State)
{
    internal static PullRequestReviewSubmissionResponse From(PullRequestReviewSubmission submission) =>
        new(
            [
                .. submission.Results.Select(result => new PullRequestReviewDraftResultResponse(
                    result.DraftId,
                    result.Outcome.Succeeded ? PullRequestCommentWrittenResponse.From(result.Outcome) : null,
                    result.Outcome.Succeeded ? null : PullRequestCommentRefusedResponse.From(result.Outcome))),
            ],
            [.. submission.Remaining.Select(PullRequestReviewDraftResponse.From)],
            submission.State is { } state ? PullRequestViewStateResponse.From(state) : null);
}

/// <summary>The result of one draft of a submitted review.</summary>
/// <param name="DraftId">The draft.</param>
/// <param name="Written">The comment at the provider, or null when the draft was refused. Its state is null.</param>
/// <param name="Refused">Why the draft was not posted, or null when it was posted.</param>
public sealed record PullRequestReviewDraftResultResponse(
    Guid DraftId,
    PullRequestCommentWrittenResponse? Written,
    PullRequestCommentRefusedResponse? Refused);
