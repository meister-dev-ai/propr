// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>
///     Comments of a user on a pull request in the PR view: general comments, replies to threads, thread statuses, and
///     edits and deletions of the user's own comments, written with the user's personal source control token.
/// </summary>
/// <remarks>
///     ProPR writes with the personal token of the caller, never with the source control connection of the client, so the
///     comment appears under the caller's account at the provider. Writing needs the role Client user in the client, a
///     pull request that ProPR can read live with the connection of the client, a tenant that permits personal tokens,
///     and a personal token of the caller that covers the repository. A platform administrator writes only during an
///     elevation that covers the client and with an own personal token; ProPR records the request in the audit history
///     of the tenant before it writes. The request names a thread by the key of the conversation, and ProPR takes the
///     provider identifiers of the thread from the conversation it reads with the connection of the client.
///     <para>
///         Every write needs the licensed capability <c>pull-request-actions</c>. Without it, ProPR answers a write with
///         409 and <c>premium_feature_unavailable</c> before it looks for a token or addresses the provider, and the
///         comment access answers <c>unlicensed</c>. Reading the comment access stays available in every edition.
///     </para>
/// </remarks>
[ApiController]
public sealed partial class PullRequestViewCommentsController(
    PullRequestCommentService? comments = null,
    // The host registers the licensing service and the comment service only when the installation has a database, and
    // the controllers that check a capability take the licensing service as optional for that reason. Without a
    // database, every endpoint answers 503 before the check of the license, so in the API host the check does not run
    // without the licensing service.
    ILicensingCapabilityService? licensingCapabilityService = null,
    PullRequestReviewDraftService? drafts = null) : ControllerBase
{
    private const string CommentResource = "a new comment on a pull request";
    private const string ReplyResource = "a reply on a pull request";
    private const string StatusResource = "a status change of a thread on a pull request";
    private const string EditResource = "an edit of a comment on a pull request";
    private const string DeleteResource = "the deletion of a comment on a pull request";
    private const string NotReached = "ProPR does not know this pull request in this client.";
    private const string IdentityRequired = "provider, host, repository and number are required, and host must be an absolute address.";
    private const int MaxThreadKeyLength = 1024;
    private const int MaxRevisionKeyLength = 256;
    private const int MaxPathLength = 1024;
    private const int MaxCommentIdLength = 128;

    private static readonly string TextRequired =
        $"text is required and holds at most {PullRequestCommentService.MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} characters.";

    private static readonly string ThreadKeyRequired =
        $"threadKey is required and holds at most {MaxThreadKeyLength.ToString("N0", CultureInfo.InvariantCulture)} characters.";

    private static readonly string CommentIdRequired =
        $"commentId is required and holds at most {MaxCommentIdLength.ToString("N0", CultureInfo.InvariantCulture)} characters.";

    private static readonly string UnknownStatus =
        $"status must be one of {string.Join(", ", PullRequestThreadStatuses.All)}.";

    /// <summary>Tells whether the caller can comment on the pull request in the client, and with which personal token.</summary>
    /// <remarks>
    ///     The answer contains the reason when the caller cannot comment, the label and account of the token ProPR would use,
    ///     and the thread statuses the provider accepts. A platform administrator without an elevation that covers the
    ///     client gets <c>elevation_required</c>. An installation without the capability <c>pull-request-actions</c>
    ///     answers <c>unlicensed</c> for every caller, with the message of the capability.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The comment access of the caller.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/comment-access")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestCommentAccessResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> CommentAccess(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var access = await comments!.GetAccessAsync(this.Caller(clientId), clientId, identity, ct);
        if (access is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        // A platform administrator passes the role check, and the elevation comes next in the order of the checks.
        if (PlatformAdminContent.AppliesTo(this.HttpContext) &&
            (await PlatformAdminContent.ResolveAsync(this.HttpContext, [clientId], ct)).FirstOrDefault(grant => grant.ClientId == clientId) is
            { Kind: ContentAccessKind.Refused })
        {
            access = access with
            {
                CanComment = false,
                Refusal = PlatformAdminContent.ElevationRequiredCode,
                Message = "This pull request belongs to a tenant. A platform administrator comments on it only during an elevation that covers the client.",
            };
        }

        // The license applies to every caller of the installation, and no elevation, role or token makes up for it, so its
        // code replaces every other refusal.
        if (await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensingCapabilityService, PremiumCapabilityKey.PullRequestActions, ct) is
            { } capability)
        {
            access = access with { CanComment = false, Refusal = PullRequestCommentRefusals.Unlicensed, Message = MessageOf(capability) };
        }

        return this.Ok(PullRequestCommentAccessResponse.From(access));
    }

    /// <summary>Posts a general comment, or a new thread on lines of a changed file, with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         Without an anchor, the comment has no file and no line: an issue comment on GitHub and Forgejo, a discussion
    ///         on GitLab and a thread without a file on Azure DevOps. ProPR posts the text unchanged, reads the conversation
    ///         again and returns the new state of the PR view.
    ///     </para>
    ///     <para>
    ///         With an anchor, the comment starts a thread on lines of a file: a review comment on GitHub and Forgejo, a
    ///         discussion with a position on GitLab and a thread with a file context on Azure DevOps. Before the write,
    ///         ProPR reads the revision of the pull request from the provider and answers 409 with
    ///         <c>revision_changed</c> and the current revision when it differs from <c>anchor.revisionKey</c>, and 409
    ///         with <c>line_outside_diff</c> when the revision does not change the file, ProPR has no diff of it, or the
    ///         lines do not lie in one hunk of the diff on their side. A provider that refuses the position answers 409
    ///         with <c>anchor_refused</c>. GitLab and Forgejo have no ranges, so a range is a comment on its last line.
    ///         ProPR appends the quote to the text as a quoted fence. The key of a new thread on GitHub and Forgejo comes
    ///         from the conversation that ProPR reads after the write, and it is null when that read does not list the
    ///         comment yet.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The text of the comment and, for a thread on lines, its anchor.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The provider created the comment.</response>
    /// <response code="400">
    ///     A part of the identity is missing, the text is empty or longer than 8,000 characters, or a field of the anchor is
    ///     missing or out of range.
    /// </response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not comment: the role in the client, the tenant switch for personal tokens, a missing or refused
    ///     token, a token without the permission, or a token of the connection's account. A platform administrator has no
    ///     elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, or for a comment on lines the revision changed, the lines are not
    ///     part of the diff, or the provider refused the position. An installation without the capability
    ///     <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the comment, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/comments")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = CommentResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestCommentWrittenResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Post(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestCommentRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadText(request?.Text) is not { } text)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(TextRequired));
        }

        if (request!.Anchor is null)
        {
            return this.Answer(await comments!.PostAsync(this.Caller(clientId), clientId, identity!, text, ct), StatusCodes.Status201Created);
        }

        // The form of the anchor is checked before ProPR looks for a token, so a malformed request costs no provider read.
        if (ReadAnchor(request.Anchor, text, out var anchor) is { } problem)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(problem));
        }

        return this.Answer(await comments!.PostLineAsync(this.Caller(clientId), clientId, identity!, anchor!, text, ct), StatusCodes.Status201Created);
    }

    /// <summary>Posts a reply to a thread of the pull request with the caller's personal token.</summary>
    /// <remarks>
    ///     The reply joins the thread on Azure DevOps and GitLab and the review thread on GitHub. On Forgejo, a reply to a
    ///     thread on a line is a new review comment on the same path, side and line, which the conversation lists in the
    ///     same thread. A GitHub issue comment, a GitHub review summary and a Forgejo comment without a line have no
    ///     thread, so the reply there is a new comment or review that opens with a quote of the answered comment.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The thread and the text of the reply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The provider created the reply.</response>
    /// <response code="400">A part of the identity is missing, the thread key is missing, or the text is empty or too long.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller may not comment, as for a general comment.</response>
    /// <response code="404">The client does not reach the pull request, or the thread no longer exists.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, or the thread is an entry that takes no reply. An installation
    ///     without the capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the reply, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/comments/replies")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = ReplyResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestCommentWrittenResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestCommentRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Reply(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestCommentReplyRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadThreadKey(request?.ThreadKey) is not { } threadKey)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(ThreadKeyRequired));
        }

        if (ReadText(request?.Text) is not { } text)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(TextRequired));
        }

        return this.Answer(await comments!.ReplyAsync(this.Caller(clientId), clientId, identity!, threadKey, text, ct), StatusCodes.Status201Created);
    }

    /// <summary>Changes the status of a thread of the pull request with the caller's personal token.</summary>
    /// <remarks>
    ///     Azure DevOps accepts every status. GitHub and GitLab resolve a thread for <c>fixed</c>, <c>wontFix</c>,
    ///     <c>closed</c> and <c>byDesign</c>, and reopen it for <c>active</c> and <c>pending</c>; a GitHub issue comment, a
    ///     review summary and a GitLab comment without a resolvable discussion have no status. Forgejo offers no status
    ///     change through its API.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The thread and the new status.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider changed the status.</response>
    /// <response code="400">A part of the identity is missing, the thread key is missing, or the status name is unknown.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller may not comment, as for a general comment.</response>
    /// <response code="404">The client does not reach the pull request, or the thread no longer exists.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, or the thread or the provider has no status to change. An
    ///     installation without the capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the change, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPut("clients/{clientId:guid}/pull-requests/view/comments/status")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = StatusResource, Writes = true)]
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
    public async Task<IActionResult> SetStatus(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestThreadStatusRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadThreadKey(request?.ThreadKey) is not { } threadKey)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(ThreadKeyRequired));
        }

        // An unknown name is refused before ProPR looks for a token, so a typing error costs no provider request.
        if (PullRequestThreadStatuses.Canonical(request?.Status) is not { } status)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(UnknownStatus));
        }

        return this.Answer(await comments!.SetStatusAsync(this.Caller(clientId), clientId, identity!, threadKey, status, ct), StatusCodes.Status200OK);
    }

    /// <summary>Replaces the text of a comment of the account of the caller's personal token.</summary>
    /// <remarks>
    ///     ProPR looks up the thread and the comment in the conversation that it reads with the connection of the client,
    ///     and edits the comment only when its author is the account of the covering token at the last verification of the
    ///     token, compared without case. The kinds of thread in which the provider allows the edit are listed in
    ///     <c>editableThreadKinds</c> of the comment access: general comments and comments in threads on files on every
    ///     provider, and review summaries on GitHub. ProPR sends the text unchanged, reads the conversation again and
    ///     answers with the new state.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The thread, the comment and the new text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider changed the comment.</response>
    /// <response code="400">A part of the identity, the thread key or the comment id is missing, or the text is empty or too long.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not comment, as for a general comment, or the comment belongs to another account
    ///     (<c>not_own_comment</c>).
    /// </response>
    /// <response code="404">The client does not reach the pull request, or the thread or the comment no longer exists.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, or the provider cannot edit this kind of comment
    ///     (<c>action_unsupported</c>). An installation without the capability <c>pull-request-actions</c> answers
    ///     <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the change, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpPut("clients/{clientId:guid}/pull-requests/view/comments/own")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = EditResource, Writes = true)]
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
    public async Task<IActionResult> EditOwn(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestOwnCommentEditRequest request,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadThreadKey(request?.ThreadKey) is not { } threadKey)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(ThreadKeyRequired));
        }

        if (ReadCommentId(request?.CommentId) is not { } commentId)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(CommentIdRequired));
        }

        if (ReadText(request?.Text) is not { } text)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(TextRequired));
        }

        return this.Answer(
            await comments!.EditOwnAsync(this.Caller(clientId), clientId, identity!, threadKey, commentId, text, ct),
            StatusCodes.Status200OK);
    }

    /// <summary>Deletes a comment of the account of the caller's personal token.</summary>
    /// <remarks>
    ///     The thread key and the comment id come in the query, because a request body on a DELETE has no defined meaning.
    ///     ProPR checks the comment as for an edit; the kinds of thread in which the provider allows the deletion are listed
    ///     in <c>deletableThreadKinds</c> of the comment access, and no provider deletes a review summary. After the
    ///     deletion, ProPR reads the conversation again and answers with the key of the thread that holds the other
    ///     comments of the thread. On Forgejo the key of a thread on a line holds its first comment, so the key changes
    ///     when the first comment is deleted.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="threadKey">The key of the thread of the comment, as the conversation returns it in <c>threadId</c>.</param>
    /// <param name="commentId">The identifier of the comment, as the conversation returns it in <c>commentId</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider deleted the comment.</response>
    /// <response code="400">A part of the identity, the thread key or the comment id is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not comment, as for a general comment, or the comment belongs to another account
    ///     (<c>not_own_comment</c>).
    /// </response>
    /// <response code="404">The client does not reach the pull request, or the thread or the comment no longer exists.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, or the provider cannot delete this kind of comment
    ///     (<c>action_unsupported</c>). An installation without the capability <c>pull-request-actions</c> answers
    ///     <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the deletion, did not confirm it, or could not be reached.</response>
    /// <response code="503">The installation has no database, or ProPR could not record the write of a platform administrator.</response>
    [HttpDelete("clients/{clientId:guid}/pull-requests/view/comments/own")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DeleteResource, Writes = true)]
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
    public async Task<IActionResult> DeleteOwn(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromQuery] string? threadKey,
        [FromQuery] string? commentId,
        CancellationToken ct)
    {
        var (refusal, identity) = await this.RefuseWriteAsync(clientId, query, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        if (ReadThreadKey(threadKey) is not { } thread)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(ThreadKeyRequired));
        }

        if (ReadCommentId(commentId) is not { } comment)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(CommentIdRequired));
        }

        return this.Answer(await comments!.DeleteOwnAsync(this.Caller(clientId), clientId, identity!, thread, comment, ct), StatusCodes.Status200OK);
    }

    private static string? ReadText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= PullRequestCommentService.MaxTextLength ? text : null;

    private static string? ReadThreadKey(string? threadKey) =>
        !string.IsNullOrWhiteSpace(threadKey) && threadKey.Length <= MaxThreadKeyLength ? threadKey : null;

    private static string? ReadCommentId(string? commentId) =>
        !string.IsNullOrWhiteSpace(commentId) && commentId.Length <= MaxCommentIdLength ? commentId.Trim() : null;

    // Checks the form of an anchor and returns the reason of a refusal, or null with the anchor of the comment service.
    // Whether the lines lie in the diff is checked by the comment service against the current diff.
    private static string? ReadAnchor(PullRequestCommentAnchorRequest request, string text, out PullRequestLineCommentRequest? anchor)
    {
        anchor = null;
        if (string.IsNullOrWhiteSpace(request.RevisionKey) || request.RevisionKey.Length > MaxRevisionKeyLength ||
            string.IsNullOrEmpty(request.Path) || request.Path.Length > MaxPathLength)
        {
            return "anchor.revisionKey and anchor.path are required, as the file list gives them in revisionKey and filePath.";
        }

        PullRequestDiffSide side;
        switch (request.Side?.Trim().ToLowerInvariant())
        {
            case "new":
                side = PullRequestDiffSide.New;
                break;
            case "old":
                side = PullRequestDiffSide.Old;
                break;
            default:
                return "anchor.side must be new or old.";
        }

        if (request.Line is not { } line || line < 1)
        {
            return "anchor.line is required and starts at 1.";
        }

        if (request.StartLine is { } startLine && (startLine < 1 || startLine > line))
        {
            return "anchor.startLine starts at 1 and is not greater than anchor.line.";
        }

        if (request.OldLine is { } oldLine && (oldLine < 1 || side == PullRequestDiffSide.Old))
        {
            return "anchor.oldLine starts at 1 and is allowed only on the side new.";
        }

        if (request.StartColumn.HasValue != request.EndColumn.HasValue ||
            request.StartColumn < 1 || request.EndColumn < 1 ||
            ((request.StartLine ?? line) == line && request.StartColumn >= request.EndColumn))
        {
            return "anchor.startColumn and anchor.endColumn are given together, start at 1, and on one line the end column is greater than the start column.";
        }

        if (request.Quote is { Length: > PullRequestCommentService.MaxQuoteLength })
        {
            return $"anchor.quote holds at most {PullRequestCommentService.MaxQuoteLength.ToString("N0", CultureInfo.InvariantCulture)} characters.";
        }

        if (PullRequestCommentService.LineBodyError(text, request.Quote) is { } tooLong)
        {
            return tooLong;
        }

        anchor = new PullRequestLineCommentRequest(
            request.RevisionKey, request.Path, side, line, request.StartLine, request.OldLine, request.StartColumn, request.EndColumn, request.Quote);
        return null;
    }

    private static int StatusOf(string code) => code switch
    {
        PullRequestCommentRefusals.ThreadNotFound or PullRequestCommentRefusals.CommentNotFound => StatusCodes.Status404NotFound,
        PullRequestCommentRefusals.NotLive or PullRequestCommentRefusals.ActionUnsupported or PullRequestCommentRefusals.RevisionChanged or
            PullRequestCommentRefusals.LineOutsideDiff or PullRequestCommentRefusals.AnchorRefused => StatusCodes.Status409Conflict,
        PullRequestCommentRefusals.Throttled => StatusCodes.Status429TooManyRequests,
        PullRequestCommentRefusals.WriteRefused or PullRequestCommentRefusals.WriteUnconfirmed or PullRequestCommentRefusals.ProviderUnavailable =>
            StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status403Forbidden,
    };

    private IActionResult Answer(PullRequestCommentOutcome? outcome, int successStatus)
    {
        if (outcome is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        return outcome.Succeeded ? this.StatusCode(successStatus, PullRequestCommentWrittenResponse.From(outcome)) : this.Refused(outcome);
    }

    private ObjectResult Refused(PullRequestCommentOutcome outcome)
    {
        var response = PullRequestCommentRefusedResponse.From(outcome);
        if (response.RetryAfterSeconds is { } retryAfter)
        {
            this.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        }

        return this.StatusCode(StatusOf(outcome.Refusal!), response);
    }

    // The role check of a write happens in the comment service, so a client viewer gets the refusal comment_role with its
    // message. A platform administrator passes the role check; the content filter requires the elevation.
    private PullRequestCommentCaller Caller(Guid clientId) =>
        new(AuthHelpers.GetUserId(this.HttpContext), AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientUser) is null);

    // The checks of every write before its own: the role and the database, a user, the license, and the identity of the
    // pull request. ProPR checks the license before it looks for a token or addresses the provider, and answers as for
    // every licensed capability.
    private async Task<(IActionResult? Refusal, PullRequestIdentity? Identity)> RefuseWriteAsync(
        Guid clientId,
        PullRequestViewIdentityQuery query,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return (refusal, null);
        }

        // A write uses the personal token of a user, which a machine caller does not have.
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return (this.Unauthorized(), null);
        }

        if (await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensingCapabilityService, PremiumCapabilityKey.PullRequestActions, ct) is
            { } capability)
        {
            return (new PremiumFeatureUnavailableResult(capability), null);
        }

        var identity = query.ToIdentity();
        return identity is null ? (this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired)), null) : (null, identity);
    }

    private static string MessageOf(CapabilitySnapshot capability) =>
        capability.Message ?? $"Capability '{capability.Key}' is unavailable.";

    // Every endpoint needs a signed-in user or a platform administrator, a role in the client and the database.
    private IActionResult? Refuse(Guid clientId)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return this.Unauthorized();
        }

        if (AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer) is { } forbidden)
        {
            return forbidden;
        }

        return comments is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null;
    }
}
