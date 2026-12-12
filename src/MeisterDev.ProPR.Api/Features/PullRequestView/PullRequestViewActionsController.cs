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
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>
///     Votes and actions of a user on a pull request in the PR view, with the user's personal source control token: merging,
///     closing, reopening, publishing and the conversion to a draft.
/// </summary>
/// <remarks>
///     ProPR casts a vote and takes an action with the personal token of the caller, never with the source control
///     connection of the client, so the vote and the action appear under the caller's account at the provider. The checks
///     before a write are those of the comments:
///     the role Client user in the client, a pull request that ProPR can read live with the connection of the client, a
///     tenant that permits personal tokens, and a personal token of the caller that covers the repository. ProPR reads the
///     readiness of the pull request with the connection of the client and applies the rules of the provider to each vote.
///     <para>
///         Every vote and every action needs the licensed capability <c>pull-request-actions</c>. Without it, ProPR answers
///         with 409 and <c>premium_feature_unavailable</c> before it looks for a token or addresses the provider, and the
///         action access answers <c>unlicensed</c> for every vote and action. The action access with the readiness of the
///         pull request stays available in every edition.
///     </para>
/// </remarks>
[ApiController]
public sealed partial class PullRequestViewActionsController(
    ILogger<PullRequestViewActionsController> logger,
    PullRequestActionService? actions = null,
    IUserRepository? users = null,
    // The host registers the licensing service and the action service only when the installation has a database, and
    // the controllers that check a capability take the licensing service as optional for that reason. Without a
    // database, every endpoint answers 503 before the check of the license, so in the API host the check does not run
    // without the licensing service.
    ILicensingCapabilityService? licensingCapabilityService = null) : ControllerBase
{
    private const string ReadinessResource = "the readiness of a pull request";
    private const string VoteResource = "a vote on a pull request";
    private const string MergeResource = "the merge of a pull request";
    private const string CloseResource = "the closing of a pull request";
    private const string ReopenResource = "the reopening of a pull request";
    private const string ReadyResource = "the publishing of a pull request";
    private const string DraftResource = "the conversion of a pull request to a draft";
    private const string NotReached = "ProPR does not know this pull request in this client.";
    private const string IdentityRequired = "provider, host, repository and number are required, and host must be an absolute address.";

    /// <summary>
    ///     Tells which votes the caller can cast and which actions the caller can take on the pull request in the client, and
    ///     returns the readiness of the pull request.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The answer lists the votes of the provider in the order of the vote menu, each with its availability and the
    ///         reason when it is unavailable, the personal token ProPR would use, the current vote of the account of that
    ///         token, and the readiness: the reviewers and their votes, whether the provider can merge the pull request now
    ///         and what blocks it, and the merge options of the repository. ProPR offers only the votes that the provider
    ///         has, and no reset on GitHub and Forgejo.
    ///     </para>
    ///     <para>
    ///         <c>actions</c> lists merge, close, reopen, ready and draft under the labels of the provider, each with
    ///         its availability: the state of the pull request decides, and a merge also needs no queued completion, no
    ///         conflicts and no blockers. On Azure DevOps, <c>bypass</c> holds whether ProPR offers the caller a
    ///         completion despite blocking branch policies: a blocking policy keeps the completion back, and the caller
    ///         holds a membership in the client with the role Client administrator. A completion that only blocking
    ///         policies keep back stays available to such a caller.
    ///     </para>
    ///     <para>
    ///         ProPR reads the readiness with the connection of the client and keeps it in the temporary copy for one
    ///         minute. With <c>fresh=true</c>, ProPR reads it again when it is older than ten seconds, as the vote menu
    ///         needs it.
    ///     </para>
    ///     <para>
    ///         An installation without the capability <c>pull-request-actions</c> answers with the readiness and with
    ///         <c>unlicensed</c> in <c>code</c>, in every vote, in every action and in <c>bypass</c>, with the message of
    ///         the capability.
    ///     </para>
    ///     <para>
    ///         The readiness is content of the tenant, because it can hold text of the provider such as a merge failure
    ///         message. A platform administrator without an elevation that covers the client gets <c>elevation_required</c>
    ///         and no readiness, and ProPR reads no provider. Under an elevation, ProPR records the read in the audit history
    ///         of the tenant before it answers, and answers 503 without the readiness when it cannot write the record.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="fresh">Whether the readiness has to be at most ten seconds old.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The votes of the caller and the readiness of the pull request.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">
    ///     The installation has no database, so there is no pull request list, or ProPR could not record the read of a
    ///     platform administrator under an elevation.
    /// </response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/action-access")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.Action, Resource = ReadinessResource)]
    [ProducesResponseType(typeof(PullRequestActionAccessResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ActionAccess(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromQuery] bool fresh,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        // The action decides itself what a platform administrator receives, because the answer without the readiness is
        // metadata: without an elevation that covers the client, ProPR reads nothing from the provider and answers with
        // elevation_required.
        var grant = PlatformAdminContent.AppliesTo(this.HttpContext)
            ? (await PlatformAdminContent.ResolveAsync(this.HttpContext, [clientId], ct)).FirstOrDefault(candidate => candidate.ClientId == clientId)
            : null;
        var elevationMissing = grant is { Kind: ContentAccessKind.Refused };
        var access = await actions!.GetAccessAsync(
            await this.CallerAsync(clientId, identity.Provider, false, ct),
            clientId,
            identity,
            fresh,
            readProvider: !elevationMissing,
            ct);
        if (access is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        if (elevationMissing)
        {
            const string message =
                "This pull request belongs to a tenant. A platform administrator votes on it only during an elevation that covers the client.";
            access = access with
            {
                Refusal = new PullRequestWriteRefusal(PlatformAdminContent.ElevationRequiredCode, message),
                Votes = PullRequestVoteCatalog.Unavailable(access.Provider, PlatformAdminContent.ElevationRequiredCode, message),
                Actions = PullRequestActionCatalog.Unavailable(access.Provider, PlatformAdminContent.ElevationRequiredCode, message),
                Bypass = access.Bypass is null ? null : new PullRequestBypassOffer(false, PlatformAdminContent.ElevationRequiredCode, message),
            };
        }

        // The license applies to every caller of the installation, and no elevation, role or token makes up for it, so its
        // code replaces every other refusal. The readiness stays, because reading the pull request is not licensed.
        if (await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensingCapabilityService, PremiumCapabilityKey.PullRequestActions, ct) is
            { } capability)
        {
            var message = capability.Message ?? $"Capability '{capability.Key}' is unavailable.";
            access = access with
            {
                Refusal = new PullRequestWriteRefusal(PullRequestActionRefusals.Unlicensed, message),
                Votes = PullRequestVoteCatalog.Unavailable(access.Provider, PullRequestActionRefusals.Unlicensed, message),
                Actions = PullRequestActionCatalog.Unavailable(access.Provider, PullRequestActionRefusals.Unlicensed, message),
                Bypass = access.Bypass is null ? null : new PullRequestBypassOffer(false, PullRequestActionRefusals.Unlicensed, message),
            };
        }

        // A readiness under an elevation counts as a content read. The content filter records it after the action and
        // withholds the answer when the record fails.
        if (grant is not null && access.Readiness is not null)
        {
            PlatformAdminContent.Use(this.HttpContext, grant, ReadinessResource);
        }

        return this.Ok(PullRequestActionAccessResponse.From(access));
    }

    /// <summary>Casts or withdraws the caller's vote on the pull request with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         ProPR checks the request before it looks for a token: an unknown vote, a vote other than <c>reset</c>
    ///         without the full head commit in <c>headSha</c>, a text of more than 8,000 characters, a missing text where
    ///         the provider requires one (a change request on GitHub and Forgejo), and a text where the provider takes none
    ///         answer 400. The token is the one that <c>action-access</c> names. ProPR then applies the rules of the vote
    ///         menu to a readiness that is at most ten seconds old, and for a vote other than <c>reset</c> it reads the head
    ///         commit from the provider and answers 409 with <c>revision_changed</c> and the current revision when it is not
    ///         <c>headSha</c>.
    ///     </para>
    ///     <para>
    ///         After the vote, ProPR reads the state of the PR view and the readiness again, writes the reviewers into the
    ///         pull request list of the client, and answers with both. When a read after the vote fails, the answer is still
    ///         200, without the state or the access. A platform administrator votes only under an elevation that covers the
    ///         client; ProPR records the write before it calls the provider, and the read of the readiness in the answer
    ///         after it. When the elevation ends during the vote, the access carries <c>elevation_required</c> and no
    ///         readiness, and when ProPR cannot record the read, it answers 503 although the provider recorded the vote.
    ///     </para>
    ///     <para>
    ///         GitHub and Forgejo bind the vote to <c>headSha</c>, and so does GitLab for an approval. Azure DevOps votes and
    ///         GitLab change requests carry no commit, so a commit that arrives between the check of the head and the write
    ///         can still be covered by the vote. After an answer that leaves open whether the provider recorded the vote,
    ///         the caller reads the current vote from <c>action-access</c> before it votes again.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The vote, the head commit that the caller saw and the text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider recorded the vote.</response>
    /// <response code="400">A part of the identity is missing, or the vote, the head commit or the text is not valid for the provider.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not vote: the role in the client, the tenant switch for personal tokens, a missing or refused
    ///     token, a token without the permission, or a token of the connection's account. A platform administrator has no
    ///     elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the head commit changed, the pull request is not open, the provider
    ///     refuses the vote to the author, or the provider has no such vote. An installation without the capability
    ///     <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the vote, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the write or the read of a platform administrator. A
    ///     failed record of the read follows the vote, so the provider recorded the vote.
    /// </response>
    [HttpPut("clients/{clientId:guid}/pull-requests/view/vote")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = VoteResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Vote(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestVoteCastRequest request,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        // A vote uses the personal token of a user, which a machine caller does not have.
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (await this.RequirePullRequestActionsAsync(ct) is { } unlicensed)
        {
            return unlicensed;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var (vote, problem) = PullRequestActionService.ValidateVote(identity.Provider, request?.Vote, request?.HeadSha, request?.Text);
        if (problem is not null)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(problem));
        }

        // The role check happens in the action service, so a client viewer gets the refusal action_role with its message.
        // A platform administrator passes the role check; the content filter requires the elevation.
        var caller = await this.CallerAsync(clientId, identity.Provider, false, ct);
        var outcome = await actions!.VoteAsync(caller, clientId, identity, vote!, ct);
        if (outcome is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        if (!outcome.Succeeded)
        {
            return this.Refused(outcome);
        }

        outcome = await this.WithReadinessGrantAsync(
            clientId,
            outcome,
            "ProPR recorded your vote. Your elevation for this client ended during the vote, so the answer holds no readiness of the pull request.",
            ct);
        return this.Ok(PullRequestActionResultResponse.From(outcome));
    }

    /// <summary>Merges or completes the pull request with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         ProPR checks the request before it looks for a token: a missing or shortened <c>headSha</c>, a strategy that
    ///         the provider does not have, <c>squash</c> outside GitLab, <c>transitionWorkItems</c> outside Azure DevOps, a
    ///         message of more than 8,000 characters, and a bypass without a reason of 1 to 500 characters answer 400. An
    ///         option that the request leaves out takes the default of the repository from the merge options of
    ///         <c>action-access</c>.
    ///     </para>
    ///     <para>
    ///         The token is the one that <c>action-access</c> names. ProPR then reads the readiness again when it is older
    ///         than ten seconds, refuses a pull request that is not open with <c>state_changed</c>, a queued Azure DevOps
    ///         completion with <c>completion_queued</c>, and options that the repository does not allow with
    ///         <c>strategy_not_allowed</c>. It reads the head commit from the provider and answers <c>revision_changed</c>
    ///         with the current revision when it is not <c>headSha</c>, and passes <c>headSha</c> to the provider, which
    ///         refuses the merge when a push arrives after the check.
    ///     </para>
    ///     <para>
    ///         A bypass of Azure DevOps branch policies needs a membership of the caller in the client with the role Client
    ///         administrator. A client user, a tenant administrator without such a membership and a platform administrator,
    ///         also with a membership and under an elevation, receive <c>bypass_role</c>, and a bypass on another provider
    ///         receives <c>action_unsupported</c>. ProPR records the
    ///         bypass with its reason in the audit history of the tenant before it sends the completion, and answers 503 with
    ///         <c>audit_unavailable</c> and sends nothing when it cannot write the record.
    ///     </para>
    ///     <para>
    ///         The answer is 200 with <c>merged</c>, or 202 with <c>queued</c> when Azure DevOps completes the pull request
    ///         later. After a merge, ProPR writes the state into the pull request list of the client. A refusal of the
    ///         provider because of a policy, an approval, a check or a discussion answers <c>merge_blocked</c> with the
    ///         reasons of a new readiness read, and conflicts answer <c>merge_conflict</c>. For a platform administrator these
    ///         reasons are a content read: ProPR checks the elevation again and records the read before it answers, and
    ///         leaves the reasons out when the elevation ended during the merge or the record fails.
    ///     </para>
    ///     <para>
    ///         GitLab takes no strategy at the merge and merges with the merge method of the project. A strategy for
    ///         GitLab other than the method that ProPR read, or any strategy when ProPR could not read the method, answers
    ///         <c>strategy_not_allowed</c>.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The head commit that the caller saw and the options of the merge.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider merged the pull request.</response>
    /// <response code="202">Azure DevOps queued the completion and completes the pull request later.</response>
    /// <response code="400">A part of the identity is missing, or an option of the merge is not valid for the provider.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not merge: the role in the client, the role for a bypass, the tenant switch for personal tokens,
    ///     a missing or refused token, a token without the permission, or a token of the connection's account. A platform
    ///     administrator has no elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the provider has no bypass of branch policies, the head commit
    ///     changed, the pull request is not open, a completion is queued, the repository does not allow the options, or
    ///     the provider refused the merge because of a policy or conflicts. An installation without the capability
    ///     <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the merge for another reason, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the bypass, the write or the read of a platform
    ///     administrator. A failed record of the read follows the merge, so the provider merged the pull request.
    /// </response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/merge")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = MergeResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Merge(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestMergeActionRequest request,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        // A merge uses the personal token of a user, which a machine caller does not have.
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (await this.RequirePullRequestActionsAsync(ct) is { } unlicensed)
        {
            return unlicensed;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var (merge, problem) = PullRequestActionService.ValidateMerge(
            identity.Provider,
            request?.HeadSha,
            request?.Strategy,
            request?.Squash,
            request?.DeleteSourceBranch,
            request?.Message,
            request?.TransitionWorkItems,
            request?.BypassPolicies == true,
            request?.BypassReason);
        if (problem is not null)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(problem));
        }

        var caller = await this.CallerAsync(clientId, identity.Provider, merge!.BypassPolicies, ct);
        var outcome = await actions!.MergeAsync(caller, caller.MayBypass, clientId, identity, merge, ct);
        if (outcome is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        if (!outcome.Succeeded)
        {
            return this.Refused(await this.WithBlockersGrantAsync(clientId, outcome, ct));
        }

        outcome = await this.WithReadinessGrantAsync(
            clientId,
            outcome,
            "ProPR sent your merge. Your elevation for this client ended during the merge, so the answer holds no readiness of the pull request.",
            ct);
        var status = outcome.Outcome == PullRequestActionOutcome.Queued ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
        return this.StatusCode(status, PullRequestActionResultResponse.From(outcome));
    }

    /// <summary>Closes the pull request without a merge, or abandons it on Azure DevOps, with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         The token is the one that <c>action-access</c> names. ProPR reads the pull request from the provider and
    ///         answers <c>state_changed</c> with the current state when it is merged or already closed. A close carries no
    ///         head commit, because it does not depend on the code. After the close, ProPR writes the state and the closing
    ///         time into the pull request list of the client, and answers with the state of the PR view and the access.
    ///     </para>
    ///     <para>
    ///         A platform administrator closes only under an elevation that covers the client; ProPR records the write
    ///         before it calls the provider, and the read of the readiness in the answer after it.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider closed the pull request.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not close the pull request: the role in the client, the tenant switch for personal tokens, a
    ///     missing or refused token, a token without the permission, or a token of the connection's account. A platform
    ///     administrator has no elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the pull request is merged or already closed, or ProPR does not
    ///     close pull requests on the provider. An installation without the capability <c>pull-request-actions</c> answers
    ///     <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the close, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the write or the read of a platform administrator. A
    ///     failed record of the read follows the close, so the provider closed the pull request.
    /// </response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/close")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = CloseResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Close(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.ChangeStateAsync(clientId, query, PullRequestActions.Close, "ProPR closed the pull request", ct);

    /// <summary>Reopens a closed pull request, or reactivates it on Azure DevOps, with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         The token is the one that <c>action-access</c> names. ProPR reads the pull request from the provider and
    ///         answers <c>state_changed</c> with the current state when it is open or merged, because no provider reopens a
    ///         merged pull request. After the reopening, ProPR writes the state into the pull request list of the client,
    ///         and answers with the state of the PR view and the access.
    ///     </para>
    ///     <para>
    ///         A platform administrator reopens only under an elevation that covers the client; ProPR records the write
    ///         before it calls the provider, and the read of the readiness in the answer after it.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider reopened the pull request.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not reopen the pull request: the role in the client, the tenant switch for personal tokens, a
    ///     missing or refused token, a token without the permission, or a token of the connection's account. A platform
    ///     administrator has no elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the pull request is open or merged, the provider refuses to reopen
    ///     it, or ProPR does not reopen pull requests on the provider. An installation without the capability
    ///     <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the reopening, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the write or the read of a platform administrator. A
    ///     failed record of the read follows the reopening, so the provider reopened the pull request.
    /// </response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/reopen")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = ReopenResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Reopen(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.ChangeStateAsync(clientId, query, PullRequestActions.Reopen, "ProPR reopened the pull request", ct);

    /// <summary>Publishes a draft, or marks it as ready for review, with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         The token is the one that <c>action-access</c> names. ProPR reads the pull request from the provider and
    ///         answers <c>state_changed</c> with the current state when it is not a draft. Forgejo marks a draft by the
    ///         prefix <c>WIP:</c> or <c>[WIP]</c> of its title, so ProPR removes the prefix there, and answers
    ///         <c>action_unsupported</c> for a draft whose title starts with another prefix. After the publishing, ProPR
    ///         writes the open state into the pull request list of the client, and answers with the state of the PR view
    ///         and the access.
    ///     </para>
    ///     <para>
    ///         A platform administrator publishes only under an elevation that covers the client; ProPR records the write
    ///         before it calls the provider, and the read of the readiness in the answer after it.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider published the pull request.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not publish the pull request: the role in the client, the tenant switch for personal tokens, a
    ///     missing or refused token, a token without the permission, or a token of the connection's account. A platform
    ///     administrator has no elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the pull request is not a draft, or ProPR cannot publish it on the
    ///     provider, such as a Forgejo draft with a title prefix that ProPR does not know. An installation without the
    ///     capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the publishing, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the write or the read of a platform administrator. A
    ///     failed record of the read follows the publishing, so the provider published the pull request.
    /// </response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/ready")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = ReadyResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Ready(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.ChangeStateAsync(clientId, query, PullRequestActions.Ready, "ProPR published the pull request", ct);

    /// <summary>Converts an open pull request to a draft with the caller's personal token.</summary>
    /// <remarks>
    ///     <para>
    ///         The token is the one that <c>action-access</c> names. ProPR reads the pull request from the provider and
    ///         answers <c>state_changed</c> with the current state when it is a draft, closed or merged. Azure DevOps removes
    ///         all votes of the pull request with the conversion. On Forgejo, ProPR puts the prefix <c>WIP:</c> before the
    ///         title, and when the instance does not treat that prefix as a draft, ProPR changes the title back and answers
    ///         <c>action_unsupported</c>. After the conversion, ProPR writes the draft state into the pull request list of
    ///         the client, and answers with the state of the PR view and the access.
    ///     </para>
    ///     <para>
    ///         A platform administrator converts a pull request only under an elevation that covers the client; ProPR
    ///         records the write before it calls the provider, and the read of the readiness in the answer after it.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The provider converted the pull request to a draft.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">
    ///     The caller may not convert the pull request: the role in the client, the tenant switch for personal tokens, a
    ///     missing or refused token, a token without the permission, or a token of the connection's account. A platform
    ///     administrator has no elevation that covers the client.
    /// </response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="409">
    ///     ProPR cannot read the pull request live now, the pull request is a draft, closed or merged, or ProPR cannot
    ///     convert it on the provider, such as on a Forgejo instance that does not treat the prefix WIP: as a draft. An
    ///     installation without the capability <c>pull-request-actions</c> answers <c>premium_feature_unavailable</c>.
    /// </response>
    /// <response code="429">The provider limits the requests of the caller's account; the Retry-After header gives the seconds to wait.</response>
    /// <response code="502">The provider refused the conversion, did not confirm it, or could not be reached.</response>
    /// <response code="503">
    ///     The installation has no database, or ProPR could not record the write or the read of a platform administrator. A
    ///     failed record of the read follows the conversion, so the provider converted the pull request.
    /// </response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/draft")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = DraftResource, Writes = true)]
    [ProducesResponseType(typeof(PullRequestActionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(PullRequestActionRefusedResponse), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Draft(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct) =>
        this.ChangeStateAsync(clientId, query, PullRequestActions.Draft, "ProPR converted the pull request to a draft", ct);

    private async Task<IActionResult> ChangeStateAsync(
        Guid clientId,
        PullRequestViewIdentityQuery query,
        string action,
        string done,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        // A change of the state uses the personal token of a user, which a machine caller does not have.
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (await this.RequirePullRequestActionsAsync(ct) is { } unlicensed)
        {
            return unlicensed;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var outcome = await actions!.ChangeStateAsync(await this.CallerAsync(clientId, identity.Provider, false, ct), clientId, identity, action, ct);
        if (outcome is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        if (!outcome.Succeeded)
        {
            return this.Refused(outcome);
        }

        outcome = await this.WithReadinessGrantAsync(
            clientId,
            outcome,
            $"{done}. Your elevation for this client ended during the change, so the answer holds no readiness of the pull request.",
            ct);
        return this.Ok(PullRequestActionResultResponse.From(outcome));
    }

    // The caller of the action service: the user, whether the role in the client allows writing, and whether the user may
    // bypass branch policies. The role check of writing happens in the action service, so a client viewer gets the
    // refusal action_role with its message, and a platform administrator passes it; the content filter requires the
    // elevation. ProPR reads the memberships of the user for the bypass only where the provider has one or the request
    // asks for one.
    private async Task<PullRequestCommentCaller> CallerAsync(Guid clientId, ScmProvider provider, bool asksForBypass, CancellationToken ct)
    {
        var userId = AuthHelpers.GetUserId(this.HttpContext);
        var mayBypass = userId is { } user && (asksForBypass || actions!.OffersBypass(provider)) &&
                        await this.HoldsAdministratorMembershipAsync(user, clientId, ct);
        return new PullRequestCommentCaller(userId, AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientUser) is null)
        {
            MayBypass = mayBypass,
        };
    }

    // A bypass of branch policies needs a membership of the caller in the client with the role Client administrator. The
    // client roles of a request also hold the role that a tenant administrator has in every client of the tenant, so ProPR
    // reads the memberships of the caller. A platform administrator passes every role check of ProPR and never bypasses,
    // also with a membership and under an elevation.
    private async Task<bool> HoldsAdministratorMembershipAsync(Guid userId, Guid clientId, CancellationToken ct)
    {
        if (AuthHelpers.IsAdmin(this.HttpContext) || users is null || !AuthHelpers.GetClientRoles(this.HttpContext).ContainsKey(clientId))
        {
            return false;
        }

        var memberships = await users.GetUserClientRolesAsync(userId, ct);
        return memberships.TryGetValue(clientId, out var role) && role >= ClientRole.ClientAdministrator;
    }

    // The readiness in the answer to a write is a content read of its own, which the content filter records after the
    // action. The elevation can end while the write runs; the answer then holds no readiness, because no grant covers its
    // record.
    private async Task<PullRequestActionOutcome> WithReadinessGrantAsync(
        Guid clientId,
        PullRequestActionOutcome outcome,
        string elevationEnded,
        CancellationToken ct)
    {
        if (outcome.Access is not { Readiness: not null } after || !PlatformAdminContent.AppliesTo(this.HttpContext))
        {
            return outcome;
        }

        var grant = (await PlatformAdminContent.ResolveAsync(this.HttpContext, [clientId], ct)).FirstOrDefault(candidate => candidate.ClientId == clientId);
        if (grant is { Kind: ContentAccessKind.Installation } or { Kind: ContentAccessKind.Elevation, Elevation: not null })
        {
            PlatformAdminContent.Use(this.HttpContext, grant, ReadinessResource);
            return outcome;
        }

        return outcome with { Access = WithoutReadiness(after, elevationEnded) };
    }

    // The blockers of a refused merge come from a readiness that ProPR read after the refusal, which is a content read of
    // its own. The content filter records reads only for a successful answer, so for a platform administrator the
    // controller checks the grant again and records the read before it answers. When the elevation ended during the merge,
    // or the record fails, the answer holds no blockers.
    private async Task<PullRequestActionOutcome> WithBlockersGrantAsync(Guid clientId, PullRequestActionOutcome outcome, CancellationToken ct)
    {
        if (outcome.Blockers is not { Count: > 0 } || !PlatformAdminContent.AppliesTo(this.HttpContext))
        {
            return outcome;
        }

        var grant = (await PlatformAdminContent.ResolveAsync(this.HttpContext, [clientId], ct)).FirstOrDefault(candidate => candidate.ClientId == clientId);
        if (grant is not ({ Kind: ContentAccessKind.Installation } or { Kind: ContentAccessKind.Elevation, Elevation: not null }))
        {
            return outcome with
            {
                Message = $"{outcome.Message} Your elevation for this client ended during the merge, so the answer holds no blockers.",
                Blockers = null,
            };
        }

        PlatformAdminContent.Use(this.HttpContext, grant, ReadinessResource);
        try
        {
            await PlatformAdminContent.RecordPendingReadsAsync(this.HttpContext, ct);
            return outcome;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogBlockerReadNotRecorded(logger, exception);
            return outcome with
            {
                Message =
                $"{outcome.Message} ProPR could not record the read of the blockers in the audit history of the tenant, so the answer holds no blockers.",
                Blockers = null,
            };
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "ProPR could not record the read of the blockers of a refused merge for a platform administrator; the blockers were withheld")]
    private static partial void LogBlockerReadNotRecorded(ILogger logger, Exception exception);

    // The answer after a write whose elevation ended during the write: the change stays at the provider, and the access
    // carries the code of a missing elevation in place of the readiness and of what ProPR derives from it.
    private static PullRequestActionAccess WithoutReadiness(PullRequestActionAccess access, string message)
    {
        return access with
        {
            Refusal = new PullRequestWriteRefusal(PlatformAdminContent.ElevationRequiredCode, message),
            Votes = PullRequestVoteCatalog.Unavailable(access.Provider, PlatformAdminContent.ElevationRequiredCode, message),
            Actions = PullRequestActionCatalog.Unavailable(access.Provider, PlatformAdminContent.ElevationRequiredCode, message),
            Bypass = access.Bypass is null ? null : new PullRequestBypassOffer(false, PlatformAdminContent.ElevationRequiredCode, message),
            Readiness = null,
            ReadinessReadAt = null,
            ReadinessFailure = null,
            IsAuthor = false,
            CurrentVote = null,
        };
    }

    private static int StatusOf(string code) => code switch
    {
        PullRequestActionRefusals.NotLive or PullRequestActionRefusals.RevisionChanged or PullRequestActionRefusals.StateChanged or
            PullRequestActionRefusals.OwnPullRequest or PullRequestActionRefusals.ActionUnsupported or PullRequestActionRefusals.MergeBlocked or
            PullRequestActionRefusals.MergeConflict or PullRequestActionRefusals.StrategyNotAllowed or
            PullRequestActionRefusals.CompletionQueued => StatusCodes.Status409Conflict,
        PullRequestActionRefusals.AuditUnavailable => StatusCodes.Status503ServiceUnavailable,
        PullRequestActionRefusals.Throttled => StatusCodes.Status429TooManyRequests,
        PullRequestActionRefusals.WriteRefused or PullRequestActionRefusals.WriteUnconfirmed or PullRequestActionRefusals.ProviderUnavailable =>
            StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status403Forbidden,
    };

    private ObjectResult Refused(PullRequestActionOutcome outcome)
    {
        int? retryAfter = null;
        if (outcome.RetryAfter is { } wait)
        {
            retryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
            this.Response.Headers.RetryAfter = retryAfter.Value.ToString(CultureInfo.InvariantCulture);
        }

        return this.StatusCode(
            StatusOf(outcome.Refusal!),
            new PullRequestActionRefusedResponse(
                outcome.Message!,
                outcome.Refusal!,
                retryAfter,
                outcome.ProviderStatus,
                outcome.Revision is { } revision ? PullRequestViewRevisionResponse.From(revision) : null,
                outcome.PullRequestState,
                outcome.Blockers?.Select(PullRequestReadinessBlockerResponse.From).ToList()));
    }

    // A vote and an action need the capability pull-request-actions. ProPR checks it before it looks for a token or
    // addresses the provider, and answers as for every licensed capability.
    private async Task<IActionResult?> RequirePullRequestActionsAsync(CancellationToken ct)
    {
        var capability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(
            licensingCapabilityService,
            PremiumCapabilityKey.PullRequestActions,
            ct);
        return capability is null ? null : new PremiumFeatureUnavailableResult(capability);
    }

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

        return actions is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null;
    }
}
