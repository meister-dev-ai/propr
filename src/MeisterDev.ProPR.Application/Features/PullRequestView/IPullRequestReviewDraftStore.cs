// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The user, the client and the pull request of a review.</summary>
/// <param name="UserId">The user who writes the review.</param>
/// <param name="ClientId">The client.</param>
/// <param name="Identity">The pull request.</param>
public sealed record PullRequestReviewKey(Guid UserId, Guid ClientId, PullRequestIdentity Identity);

/// <summary>
///     The drafts of the reviews of users, with their content encrypted under a purpose of the user. Every call reads and
///     changes only drafts of the user, the client and the pull request of its key.
/// </summary>
public interface IPullRequestReviewDraftStore
{
    /// <summary>Reads the drafts in the order in which the user wrote them.</summary>
    /// <param name="key">The review.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<PullRequestReviewDraft>> ListAsync(PullRequestReviewKey key, CancellationToken ct);

    /// <summary>Adds a draft.</summary>
    /// <param name="key">The review.</param>
    /// <param name="content">What the draft writes.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestReviewDraft> AddAsync(PullRequestReviewKey key, PullRequestReviewDraftContent content, CancellationToken ct);

    /// <summary>
    ///     Adds a comment that the chat prepared. The draft has the identifier of the chat message, so the review holds the
    ///     comment once. When the draft is posted or removed, the chat message stores that decision.
    /// </summary>
    /// <param name="key">The review.</param>
    /// <param name="chatMessageId">The tool message of the conversation of the user that holds the comment.</param>
    /// <param name="content">What the draft writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The draft, or null when the user has no such message, when its comment belongs to another pull request, or when the
    ///     user already added, posted or discarded the comment.
    /// </returns>
    Task<PullRequestReviewDraft?> AddFromChatAsync(
        PullRequestReviewKey key,
        Guid chatMessageId,
        PullRequestReviewDraftContent content,
        CancellationToken ct);

    /// <summary>Replaces the content of a draft that no request posts and that nobody changed since the caller read it.</summary>
    /// <param name="key">The review.</param>
    /// <param name="read">The draft as the caller read it.</param>
    /// <param name="content">The new content.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when the draft does not exist, when a request posts it, or when another request changed it.</returns>
    Task<bool> UpdateAsync(PullRequestReviewKey key, PullRequestReviewDraft read, PullRequestReviewDraftContent content, CancellationToken ct);

    /// <summary>Deletes drafts that no request posts.</summary>
    /// <param name="key">The review.</param>
    /// <param name="draftId">The draft, or null for every draft of the review.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted drafts.</returns>
    Task<int> RemoveAsync(PullRequestReviewKey key, Guid? draftId, CancellationToken ct);

    /// <summary>Reserves a draft for the request that posts it, so no other request posts it at the same time.</summary>
    /// <param name="key">The review.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="unconfirmed">
    ///     Whether to reserve a draft in the state <see cref="PullRequestReviewDraftState.Unconfirmed" /> as well.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The reservation, or null when the draft does not exist or is in another state.</returns>
    Task<PullRequestReviewDraftClaim?> ClaimAsync(PullRequestReviewKey key, Guid draftId, bool unconfirmed, CancellationToken ct);

    /// <summary>Deletes a reserved draft after the provider confirmed the write.</summary>
    /// <param name="claim">The reservation.</param>
    /// <param name="ct">Cancellation token.</param>
    Task CompleteAsync(PullRequestReviewDraftClaim claim, CancellationToken ct);

    /// <summary>Ends the reservation of a draft that was not posted.</summary>
    /// <param name="claim">The reservation.</param>
    /// <param name="state">The state of the draft from now on.</param>
    /// <param name="refusal">Why the write failed, or null to keep the reason of an earlier attempt.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ReleaseAsync(PullRequestReviewDraftClaim claim, PullRequestReviewDraftState state, PullRequestReviewDraftRefusal? refusal, CancellationToken ct);

    /// <summary>
    ///     Deletes the drafts of the pull requests that were merged or closed before <paramref name="before" />, and the
    ///     drafts changed before <paramref name="before" /> on pull requests that the index of the client does not list.
    /// </summary>
    /// <param name="before">The time before which a close or a change counts as expired.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted drafts.</returns>
    Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>The reservation of a draft by the request that posts it.</summary>
/// <param name="UserId">The user of the draft.</param>
/// <param name="DraftId">The draft.</param>
/// <param name="ClaimId">The reservation, which a later reservation or a change of the same draft replaces.</param>
/// <param name="State">
///     The state before the reservation, <see cref="PullRequestReviewDraftState.InReview" /> or
///     <see cref="PullRequestReviewDraftState.Unconfirmed" />.
/// </param>
/// <param name="Content">What the draft writes.</param>
public sealed record PullRequestReviewDraftClaim(
    Guid UserId,
    Guid DraftId,
    Guid ClaimId,
    PullRequestReviewDraftState State,
    PullRequestReviewDraftContent Content);
