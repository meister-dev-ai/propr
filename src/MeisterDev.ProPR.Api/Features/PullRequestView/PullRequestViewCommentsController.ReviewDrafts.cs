// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

public sealed partial class PullRequestViewCommentsController
{
    private const string DraftListResource = "the drafts of a review of a pull request";
    private const string DraftWriteResource = "a draft of a review of a pull request";
    private const string ReviewResource = "a review of a pull request";
    private const string DraftUnavailableCode = "draft_unavailable";

    private const string DraftUnavailable =
        "ProPR cannot use this draft. It was already posted, changed or deleted, or another request posts it now. Load the review again.";

    private const string DraftIdsRequired = "The request lists the ids of the drafts to post in draftIds.";

    private const string ChatCommentDecided =
        "You already added, posted or discarded this comment of the chat, or its conversation was deleted.";

    private const string DraftFields =
        "A draft holds a text, a text with a threadKey, a text with an anchor, or a status with a threadKey.";

    /// <summary>Returns the drafts of the caller's review of a pull request.</summary>
    /// <remarks>Only the user who wrote a draft reads it. The answer lists drafts of no other user, also for an administrator.</remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The drafts in the order in which the caller wrote them.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/review-drafts")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DraftListResource)]
    [ProducesResponseType(typeof(PullRequestReviewDraftsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ListDrafts(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.RefuseDrafts(clientId, query, out var review) is { } refusal)
        {
            return refusal;
        }

        return await drafts!.ListAsync(review!, ct) is { } list
            ? this.Ok(PullRequestReviewDraftsResponse.From(list))
            : this.NotFound(new PullRequestViewErrorResponse(NotReached));
    }

    /// <summary>Adds a comment, a reply or a status change to the caller's review without sending it to the provider.</summary>
    /// <remarks>
    ///     ProPR checks the thread or the lines of the draft against the pull request as it is now. The personal token is
    ///     checked when the caller posts the draft. ProPR stores the draft encrypted until the caller posts or deletes it, and
    ///     deletes it at the latest 30 days after the pull request was merged or closed.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">What the draft writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The stored draft.</response>
    /// <response code="400">A part of the identity is missing, or the fields of the draft do not fit together or are out of range.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The role of the caller does not allow comments, or a platform administrator has no elevation that covers the client.</response>
    /// <response code="404">The client does not reach the pull request, or the thread no longer exists.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the thread takes no reply or no status, the revision changed, or the
    ///     lines are not part of the diff. An installation without the capability <c>pull-request-actions</c> answers
    ///     <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="502">The provider could not be reached for the check.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/review-drafts")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DraftWriteResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestReviewDraftResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> AddDraft(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestReviewDraftRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadDraft(request, out var content) is { } error)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(error));
        }

        var result = await drafts!.AddAsync(this.Caller(clientId), this.ReviewOf(clientId, identity!), content!, ct, request.ChatMessageId);
        return result switch
        {
            null => this.NotFound(new PullRequestViewErrorResponse(NotReached)),
            { Refusal: { } refused } => this.Refused(refused),
            { Draft: null } => this.Conflict(new PullRequestCommentRefusedResponse(ChatCommentDecided, DraftUnavailableCode, null, null)),
            _ => this.StatusCode(StatusCodes.Status201Created, PullRequestReviewDraftResponse.From(result.Draft!)),
        };
    }

    /// <summary>Changes the text or the status of a draft, or makes a comment on lines a general comment.</summary>
    /// <remarks>A change removes the reason of the last refusal. An unconfirmed draft stays unconfirmed.</remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="request">The change.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The changed draft.</response>
    /// <response code="400">
    ///     A part of the identity is missing, the text is empty or too long, the status is unknown, or the change does not fit
    ///     the draft, such as a text for a status change.
    /// </response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers the client.</response>
    /// <response code="409">
    ///     The draft does not exist any more, a request posts it now, or another request changed it at the same time
    ///     (<c>draft_unavailable</c>). An installation without the
    ///     capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPut("clients/{clientId:guid}/pull-requests/view/review-drafts/{draftId:guid}")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DraftWriteResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestReviewDraftResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ChangeDraft(
        Guid clientId,
        Guid draftId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestReviewDraftChangeRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (request.Text is not null && ReadText(request.Text) is null)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(TextRequired));
        }

        var status = PullRequestThreadStatuses.Canonical(request.Status);
        if (request.Status is not null && status is null)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(UnknownStatus));
        }

        return await drafts!.UpdateAsync(this.ReviewOf(clientId, identity!), draftId, request.Text, status, request.General, ct) switch
        {
            { Error: { } error } => this.BadRequest(new PullRequestViewErrorResponse(error)),
            { Draft: { } draft } => this.Ok(PullRequestReviewDraftResponse.From(draft)),
            _ => this.DraftConflict(),
        };
    }

    /// <summary>Deletes a draft. A draft that a request posts now stays.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The draft is not part of the review any more.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpDelete("clients/{clientId:guid}/pull-requests/view/review-drafts/{draftId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> DeleteDraft(Guid clientId, Guid draftId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.DeleteAsync(clientId, draftId, query, ct);

    /// <summary>Deletes every draft of the caller's review. A draft that a request posts now stays.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The drafts were deleted.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpDelete("clients/{clientId:guid}/pull-requests/view/review-drafts")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> DiscardReview(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.DeleteAsync(clientId, null, query, ct);

    /// <summary>Posts one draft now with the caller's personal token.</summary>
    /// <remarks>
    ///     ProPR also posts a draft whose earlier write the provider did not confirm, so the caller looks at the conversation
    ///     first. A comment on lines follows its lines when the pull request has a new revision that contains the lines with
    ///     the same text once. A posted draft leaves the review. A refused draft stays in the review with the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="draftId">The draft.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider confirmed the write.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller may not comment, as for a comment without a draft.</response>
    /// <response code="404">The thread no longer exists, or the client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR refused the draft for the reasons of a comment without a draft, the draft does not exist any more, or another
    ///     request posts it now (<c>draft_unavailable</c>). An installation without the capability <c>pull-request-actions</c>
    ///     answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the comment, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/review-drafts/{draftId:guid}/post")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DraftWriteResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestCommentWrittenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PostDraft(
        Guid clientId,
        Guid draftId,
        [FromQuery] PullRequestViewIdentityQuery query,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var review = this.ReviewOf(clientId, identity!);
        if (await drafts!.PostAsync(this.Caller(clientId), review, draftId, ct) is { } outcome)
        {
            return this.Answer(outcome, StatusCodes.Status200OK);
        }

        return await drafts.ListAsync(review, ct) is null ? this.NotFound(new PullRequestViewErrorResponse(NotReached)) : this.DraftConflict();
    }

    /// <summary>Posts the given drafts of the caller's review one after the other with the caller's personal token.</summary>
    /// <remarks>
    ///     Each draft has its own result. A draft that the request does not list stays in the review. ProPR leaves out unconfirmed drafts, because their comments can exist already. A
    ///     refused draft stays in the review with the reason, and ProPR goes on with the next one. After a refusal that
    ///     concerns every draft, ProPR stops, and the other drafts stay in the review.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The drafts to post.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The result of every draft that ProPR tried to post, also when ProPR or the provider refused some or all of them.</response>
    /// <response code="400">A part of the identity is missing, or the request lists no draft.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">An installation without the capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/review-drafts/submit")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = ReviewResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestReviewSubmissionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SubmitReview(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestReviewSubmitRequest? request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (request?.DraftIds is not { Count: > 0 } draftIds)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(DraftIdsRequired));
        }

        return await drafts!.SubmitAsync(this.Caller(clientId), this.ReviewOf(clientId, identity!), draftIds, ct) is { } submission
            ? this.Ok(PullRequestReviewSubmissionResponse.From(submission))
            : this.NotFound(new PullRequestViewErrorResponse(NotReached));
    }

    // Reads the kind of a draft from the given fields and returns the reason of a refusal, or null with the content.
    private static string? ReadDraft(PullRequestReviewDraftRequest? request, out PullRequestReviewDraftContent? content)
    {
        content = null;
        if (request?.ThreadKey is not null && ReadThreadKey(request.ThreadKey) is null)
        {
            return ThreadKeyRequired;
        }

        switch (request)
        {
            case { Status: not null, ThreadKey: { } threadKey, Text: null, Anchor: null }:
                if (PullRequestThreadStatuses.Canonical(request.Status) is not { } status)
                {
                    return UnknownStatus;
                }

                content = new PullRequestReviewDraftContent(PullRequestCommentAction.Status, null, threadKey, status);
                return null;
            case null or { Status: not null } or { ThreadKey: not null, Anchor: not null }:
                return DraftFields;
        }

        if (ReadText(request.Text) is not { } text)
        {
            return TextRequired;
        }

        if (request.Anchor is null)
        {
            var action = request.ThreadKey is null ? PullRequestCommentAction.Post : PullRequestCommentAction.Reply;
            content = new PullRequestReviewDraftContent(action, text, request.ThreadKey);
            return null;
        }

        if (ReadAnchor(request.Anchor, text, out var anchor) is { } error)
        {
            return error;
        }

        content = new PullRequestReviewDraftContent(PullRequestCommentAction.PostLine, text, Anchor: anchor);
        return null;
    }

    private async Task<IActionResult> DeleteAsync(Guid clientId, Guid? draftId, PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.RefuseDrafts(clientId, query, out var review) is { } refusal)
        {
            return refusal;
        }

        await drafts!.RemoveAsync(review!, draftId, ct);
        return this.NoContent();
    }

    // Reading and deleting drafts needs a user, a role in the client and the identity of the pull request. Both stay
    // available without the license, so a user can remove the own texts after the license ended.
    private IActionResult? RefuseDrafts(Guid clientId, PullRequestViewIdentityQuery query, out PullRequestReviewKey? review)
    {
        review = null;
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        review = this.ReviewOf(clientId, identity);
        return null;
    }

    private PullRequestReviewKey ReviewOf(Guid clientId, PullRequestIdentity identity) =>
        new(AuthHelpers.GetUserId(this.HttpContext)!.Value, clientId, identity);

    private ObjectResult DraftConflict() =>
        this.Conflict(new PullRequestCommentRefusedResponse(DraftUnavailable, DraftUnavailableCode, null, null));
}
