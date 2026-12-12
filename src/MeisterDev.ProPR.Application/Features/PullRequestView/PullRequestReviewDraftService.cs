// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>Collects the comments, replies and status changes of a user as drafts of a review and posts them together.</summary>
/// <remarks>
///     <para>
///         Only the user reads the drafts, and ProPR sends nothing to the provider until the user posts a draft or submits the
///         review. Every draft goes through <see cref="PullRequestCommentService" />, so it passes the same checks, uses the
///         same personal token and leads to the same audit events as a comment that the user posts at once.
///     </para>
///     <para>
///         A request reserves a draft before it posts it. A draft whose write the provider did not confirm stays in the
///         review as unconfirmed, and submitting the review leaves it out, because the comment can exist already.
///     </para>
/// </remarks>
public sealed class PullRequestReviewDraftService(IPullRequestReviewDraftStore drafts, PullRequestCommentService comments, PullRequestWriteAccess access)
{
    // The refusals that every other draft of the review would get as well.
    private static readonly string[] EndsSubmission =
    [
        PullRequestCommentRefusals.CommentRole,
        PullRequestCommentRefusals.PersonalTokensDisabled,
        PullRequestCommentRefusals.NoCoveringToken,
        PullRequestCommentRefusals.TokenRefused,
        PullRequestCommentRefusals.SameAccountAsConnection,
        PullRequestCommentRefusals.NotLive,
        PullRequestCommentRefusals.Throttled,
        PullRequestCommentRefusals.ProviderUnavailable,
    ];

    /// <summary>Returns the drafts of the user on the pull request in the order in which the user wrote them.</summary>
    /// <param name="key">The review.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The drafts, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<IReadOnlyList<PullRequestReviewDraft>?> ListAsync(PullRequestReviewKey key, CancellationToken ct) =>
        await this.ReachesAsync(key, ct).ConfigureAwait(false) ? await drafts.ListAsync(key, ct).ConfigureAwait(false) : null;

    /// <summary>Adds a draft after a check of its thread or its lines.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="key">The review.</param>
    /// <param name="content">What the draft writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The draft or the refusal, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestReviewDraftResult?> AddAsync(
        PullRequestCommentCaller caller,
        PullRequestReviewKey key,
        PullRequestReviewDraftContent content,
        CancellationToken ct,
        Guid? chatMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (await comments.CheckDraftAsync(caller, key.ClientId, key.Identity, content, ct).ConfigureAwait(false) is not { } check)
        {
            return null;
        }

        if (check.Refusal is { } refusal)
        {
            return new PullRequestReviewDraftResult(null, refusal);
        }

        return new PullRequestReviewDraftResult(
            chatMessageId is { } message
                ? await drafts.AddFromChatAsync(key, message, check.Draft, ct).ConfigureAwait(false)
                : await drafts.AddAsync(key, check.Draft, ct).ConfigureAwait(false),
            null);
    }

    /// <summary>Changes the text or the status of a draft.</summary>
    /// <param name="key">The review.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="text">The new text of a comment or a reply.</param>
    /// <param name="status">The new status of a status change, a name of <see cref="PullRequestThreadStatuses" />.</param>
    /// <param name="general">Whether a comment on lines becomes a general comment.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The changed draft, or why the change does not fit the draft. Neither of them when the draft does not exist, when a
    ///     request posts it, or when another request changed it at the same time.
    /// </returns>
    public async Task<PullRequestReviewDraftChanged> UpdateAsync(
        PullRequestReviewKey key,
        Guid draftId,
        string? text,
        string? status,
        bool general,
        CancellationToken ct)
    {
        if (await this.FindAsync(key, draftId, ct).ConfigureAwait(false) is not { State: not PullRequestReviewDraftState.Posting } draft)
        {
            return new PullRequestReviewDraftChanged(null);
        }

        if (RefuseChange(draft.Content, text, status, general) is { } error)
        {
            return new PullRequestReviewDraftChanged(null, error);
        }

        var content = general
            ? new PullRequestReviewDraftContent(PullRequestCommentAction.Post, text ?? draft.Content.Text)
            : draft.Content with { Text = text ?? draft.Content.Text, Status = status ?? draft.Content.Status };
        return new PullRequestReviewDraftChanged(
            await drafts.UpdateAsync(key, draft, content with { Refusal = null }, ct).ConfigureAwait(false)
                ? await this.FindAsync(key, draftId, ct).ConfigureAwait(false)
                : null);
    }

    private static string? RefuseChange(PullRequestReviewDraftContent draft, string? text, string? status, bool general) =>
        draft.Action switch
        {
            PullRequestCommentAction.Status when text is not null || general => "The draft changes the status of a thread, so a change holds status alone.",
            PullRequestCommentAction.Status => null,
            _ when status is not null => "The draft is a comment, so a change holds no status.",
            PullRequestCommentAction.PostLine when !general && text is not null =>
                PullRequestCommentService.LineBodyError(text, draft.Anchor?.Quote),
            PullRequestCommentAction.Reply when general => "Only a comment on lines can become a general comment.",
            _ => null,
        };

    /// <summary>Deletes one draft, or the whole review.</summary>
    /// <param name="key">The review.</param>
    /// <param name="draftId">The draft, or null for every draft of the review.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of deleted drafts. A draft that a request posts stays.</returns>
    public Task<int> RemoveAsync(PullRequestReviewKey key, Guid? draftId, CancellationToken ct) => drafts.RemoveAsync(key, draftId, ct);

    /// <summary>Posts one draft at once, also one whose earlier write the provider did not confirm.</summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="key">The review.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="ct">Cancellation token of the request. It does not end a write that has started.</param>
    /// <returns>
    ///     The outcome; null when the draft does not exist, when another request posts it, or when the client does not reach
    ///     the pull request.
    /// </returns>
    public async Task<PullRequestCommentOutcome?> PostAsync(PullRequestCommentCaller caller, PullRequestReviewKey key, Guid draftId, CancellationToken ct) =>
        await drafts.ClaimAsync(key, draftId, true, ct).ConfigureAwait(false) is { } claim
            ? await this.PostAsync(caller, key, claim, true).ConfigureAwait(false)
            : null;

    /// <summary>
    ///     Posts the given drafts of the review in their order. A refused draft stays in the review with the reason, and ProPR
    ///     goes on with the next one unless the refusal concerns every draft, such as a refused token.
    /// </summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="key">The review.</param>
    /// <param name="draftIds">
    ///     The drafts that the user saw. A draft that is not among them, such as one from another window, stays in the review.
    /// </param>
    /// <param name="ct">Cancellation token of the request. It does not end a submission that has started.</param>
    /// <returns>The results, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestReviewSubmission?> SubmitAsync(
        PullRequestCommentCaller caller,
        PullRequestReviewKey key,
        IReadOnlyCollection<Guid> draftIds,
        CancellationToken ct)
    {
        if (await this.ListAsync(key, ct).ConfigureAwait(false) is not { } review)
        {
            return null;
        }

        List<PullRequestReviewDraftPosted> results = [];
        foreach (var draft in review.Where(draft => draft.State != PullRequestReviewDraftState.Unconfirmed && draftIds.Contains(draft.Id)))
        {
            // When another request posts this draft now, it also posts the ones after it. A second request that went on with
            // the next draft would change the order of the comments.
            if (await drafts.ClaimAsync(key, draft.Id, false, CancellationToken.None).ConfigureAwait(false) is not { } claim)
            {
                break;
            }

            if (await this.PostAsync(caller, key, claim, false).ConfigureAwait(false) is not { } outcome)
            {
                break;
            }

            results.Add(new PullRequestReviewDraftPosted(draft.Id, outcome));
            if (EndsSubmission.Contains(outcome.Refusal))
            {
                break;
            }
        }

        var state = results.Any(result => result.Outcome.Succeeded)
            ? await comments.ReadAfterDraftsAsync(key.ClientId, key.Identity, CancellationToken.None).ConfigureAwait(false)
            : null;
        return new PullRequestReviewSubmission(results, await drafts.ListAsync(key, CancellationToken.None).ConfigureAwait(false), state);
    }

    // The write runs to its end also when the user closes the page, so a draft does not stay reserved without a result.
    private async Task<PullRequestCommentOutcome?> PostAsync(
        PullRequestCommentCaller caller,
        PullRequestReviewKey key,
        PullRequestReviewDraftClaim claim,
        bool readAgain)
    {
        PullRequestCommentOutcome? outcome;
        try
        {
            outcome = await comments.PostDraftAsync(caller, key.ClientId, key.Identity, claim.Content, readAgain, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The failure can have happened before or after the request to the provider.
            await drafts.ReleaseAsync(claim, PullRequestReviewDraftState.Unconfirmed, null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (outcome is { Succeeded: true })
        {
            await drafts.CompleteAsync(claim, CancellationToken.None).ConfigureAwait(false);
            return outcome;
        }

        // The refusal of a second attempt does not tell whether the first one created the comment.
        var state = outcome?.Refusal == PullRequestCommentRefusals.WriteUnconfirmed ? PullRequestReviewDraftState.Unconfirmed : claim.State;
        var refusal = outcome is null ? null : new PullRequestReviewDraftRefusal(outcome.Refusal!, outcome.Message!);
        await drafts.ReleaseAsync(claim, state, refusal, CancellationToken.None).ConfigureAwait(false);
        return outcome;
    }

    private async Task<PullRequestReviewDraft?> FindAsync(PullRequestReviewKey key, Guid draftId, CancellationToken ct) =>
        (await drafts.ListAsync(key, ct).ConfigureAwait(false)).FirstOrDefault(draft => draft.Id == draftId);

    private async Task<bool> ReachesAsync(PullRequestReviewKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await access.LocateAsync(key.ClientId, key.Identity, ct).ConfigureAwait(false) is not null;
    }
}
