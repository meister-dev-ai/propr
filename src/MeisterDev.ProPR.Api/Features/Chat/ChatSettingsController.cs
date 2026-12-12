// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>
///     The chat availability of a client, the chat models and chat scope of a client, and the chat permission of tenant AI
///     connections.
/// </summary>
/// <remarks>
///     <para>
///         None of these endpoints reads or writes content of a provider, so they are metadata. A tenant machine credential
///         reaches none of them, because its allow-list holds no chat operation.
///     </para>
///     <para>
///         Every write needs the licensed capability <c>ai-chat</c>. Without it, ProPR answers a write with 409 and
///         <c>premium_feature_unavailable</c> before it checks the content of the body, and it answers a request for the
///         availability with <c>chat_unlicensed</c>. Reading the chat settings stays available in every edition, so an
///         administrator sees the stored settings.
///     </para>
/// </remarks>
[ApiController]
public sealed class ChatSettingsController(
    ChatAvailabilityService? availability = null,
    ChatSettingsService? settings = null,
    // The host registers the licensing service and the chat services only when the installation has a database, and the
    // controllers that check a capability take the licensing service as optional for that reason. Without a database,
    // every endpoint answers 503 before the check of the license, so in the API host the check does not run without the
    // licensing service.
    ILicensingCapabilityService? licensingCapabilityService = null) : ControllerBase
{
    private const string ClientNotFound = "The client does not exist.";

    /// <summary>Tells whether the caller can chat in the client.</summary>
    /// <remarks>
    ///     <para>
    ///         ProPR checks in this order and answers with the code of the first check that fails: the licensed capability
    ///         <c>ai-chat</c> (<c>chat_unlicensed</c>, with the message of the capability), the chat policy of the tenant
    ///         (<c>chat_disabled</c>), a membership of the caller in the client (<c>membership_required</c>), the role Client
    ///         user or Client administrator of that membership (<c>chat_role</c>), a chat model that the client can use now
    ///         (<c>no_chat_model</c>), and a chat scope with at least one SCM scope or ProCursor source
    ///         (<c>scope_empty</c>).
    ///     </para>
    ///     <para>
    ///         A platform administrator and a tenant administrator chat only through an own membership of the client. The
    ///         answer lists the models, the extent of the scope and the instructions, skills and agents that apply once the
    ///         caller passes the role checks. It lists agents only with the licensed capability <c>ai-tasks</c>.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Whether the caller can chat, with the code and message when not.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not exist.</response>
    /// <response code="503">The installation has no database, so there are no chat settings.</response>
    [HttpGet("clients/{clientId:guid}/chat/availability")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(ChatAvailability), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetAvailability(Guid clientId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId, ClientRole.ClientViewer, availability) is { } refusal)
        {
            return refusal;
        }

        var answer = await availability!.GetAsync(clientId, AuthHelpers.GetUserId(this.HttpContext), ct);
        return answer is null ? this.NotFound(new ChatErrorResponse(ClientNotFound)) : this.Ok(answer);
    }

    /// <summary>Reads the chat models and the chat scope of the client.</summary>
    /// <remarks>
    ///     The answer lists the chat models of the client's AI connections and of the tenant's AI connections, each with
    ///     whether a client administrator can select it and the reason when not, and the SCM scopes, repositories and
    ///     ProCursor sources that the chat scope can contain. While the tenant forbids chat, the answer holds the policy
    ///     and no models and no scope. The read needs no licensed capability, so an installation without <c>ai-chat</c>
    ///     shows the stored settings.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The chat settings of the client.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Client administrator of the client.</response>
    /// <response code="404">The client does not exist.</response>
    /// <response code="503">The installation has no database, so there are no chat settings.</response>
    [HttpGet("clients/{clientId:guid}/chat/settings")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(ChatSettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetSettings(Guid clientId, CancellationToken ct)
    {
        if (this.RefuseClient(clientId, ClientRole.ClientAdministrator, settings) is { } refusal)
        {
            return refusal;
        }

        var answer = await settings!.GetAsync(clientId, ct);
        return answer is null ? this.NotFound(new ChatErrorResponse(ClientNotFound)) : this.Ok(answer);
    }

    /// <summary>Replaces the chat models and the chat scope of the client.</summary>
    /// <remarks>
    ///     <para>
    ///         The body replaces the chat models and leaves the models of other uses. Each model meets the rules of chat
    ///         models: the operation kind Chat, tool calls, a verified connection that is an active connection of the
    ///         client or a tenant connection with chat allowed, and the tenant's provider list. A reasoning level is one of
    ///         the levels of the model. Exactly one model is the default when the list is not empty.
    ///     </para>
    ///     <para>
    ///         The scope states both <c>scmScopeMode</c> and <c>proCursorSourceMode</c>. It lists SCM scopes only with
    ///         <c>scmScopeMode</c> <c>selected</c>, repositories only for an organization scope and only as the pull request
    ///         index lists them under the scope, and ProCursor sources only with <c>proCursorSourceMode</c>
    ///         <c>selected</c>. ProPR writes <c>client.chat_settings.updated</c> into the audit history of the tenant.
    ///     </para>
    ///     <para>
    ///         Every invalid request, including a body that cannot be read, is answered with <c>400</c> and an
    ///         <c>error</c> that states what to correct. Without the licensed capability <c>ai-chat</c>, ProPR answers
    ///         <c>409</c> with <c>premium_feature_unavailable</c> before it checks the content of the body.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="request">The new chat models and chat scope.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The chat settings after the replacement.</response>
    /// <response code="400">The body breaks a rule; the answer names it.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller is no Client administrator of the client, or the tenant forbids chat (<c>chat_disabled</c>), also
    ///     when the tenant forbade it while ProPR checked the settings.
    /// </response>
    /// <response code="404">The client does not exist.</response>
    /// <response code="409">
    ///     The installation lacks the licensed capability <c>ai-chat</c> (<c>premium_feature_unavailable</c>).
    /// </response>
    /// <response code="503">The installation has no database, so there are no chat settings.</response>
    [HttpPut("clients/{clientId:guid}/chat/settings")]
    [TenantData(TenantDataAccess.Metadata)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(ChatSettings), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ReplaceSettings(Guid clientId, [FromBody] ReplaceChatSettingsRequest? request, CancellationToken ct)
    {
        if (this.RefuseClient(clientId, ClientRole.ClientAdministrator, settings) is { } refusal)
        {
            return refusal;
        }

        if (await this.RequireAiChatAsync(ct) is { } unlicensed)
        {
            return unlicensed;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        var result = await settings!.ReplaceAsync(
            clientId,
            request?.Models,
            request?.Scope,
            AuthHelpers.GetUserId(this.HttpContext),
            ct);
        return result.Outcome switch
        {
            ChatSettingsWriteOutcome.Saved => this.Ok(result.Settings),
            ChatSettingsWriteOutcome.ClientNotFound => this.NotFound(new ChatErrorResponse(ClientNotFound)),
            ChatSettingsWriteOutcome.ChatDisabled => this.StatusCode(
                StatusCodes.Status403Forbidden,
                new ChatErrorResponse(result.Error!, ChatCodes.ChatDisabled)),
            _ => this.BadRequest(new ChatErrorResponse(result.Error!)),
        };
    }

    /// <summary>Allows or forbids chat on a tenant AI connection.</summary>
    /// <remarks>
    ///     The clients of the tenant can mark a model of the connection as a chat model only while chat is allowed on it.
    ///     A model that a client marked before stays stored and is refused until chat is allowed again. ProPR writes
    ///     <c>ai.connection.chat_use_updated</c> into the audit history of the tenant when the value changes. Without the
    ///     licensed capability <c>ai-chat</c>, ProPR answers <c>409</c> with <c>premium_feature_unavailable</c> before it
    ///     checks the content of the body, and the connection keeps its value.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="connectionId">The tenant connection.</param>
    /// <param name="request">Whether chat is allowed on the connection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The chat permission of the connection.</response>
    /// <response code="400"><c>allowed</c> is missing, or the body cannot be read.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="404">The tenant owns no AI connection with this identifier.</response>
    /// <response code="409">
    ///     The installation lacks the licensed capability <c>ai-chat</c> (<c>premium_feature_unavailable</c>).
    /// </response>
    /// <response code="503">The installation has no database, so there are no chat settings.</response>
    [HttpPut("tenants/{tenantId:guid}/ai-connections/{connectionId:guid}/chat-use")]
    [TenantData(TenantDataAccess.Metadata)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(ConnectionChatUse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SetConnectionChatUse(
        Guid tenantId,
        Guid connectionId,
        [FromBody] SetConnectionChatUseRequest? request,
        CancellationToken ct)
    {
        if (AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator) is { } forbidden)
        {
            return forbidden;
        }

        if (settings is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (await this.RequireAiChatAsync(ct) is { } unlicensed)
        {
            return unlicensed;
        }

        if (ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext) is { } unreadable)
        {
            return unreadable;
        }

        if (request?.Allowed is not { } allowed)
        {
            return this.BadRequest(new ChatErrorResponse("allowed is required."));
        }

        var answer = await settings.SetConnectionChatUseAsync(tenantId, connectionId, allowed, AuthHelpers.GetUserId(this.HttpContext), ct);
        return answer is null
            ? this.NotFound(new ChatErrorResponse("The tenant owns no AI connection with this identifier."))
            : this.Ok(answer);
    }

    // A write of the chat settings needs the capability ai-chat. ProPR checks it after the role and before the content of
    // the body, and answers as for every licensed capability.
    private async Task<IActionResult?> RequireAiChatAsync(CancellationToken ct)
    {
        var capability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(
            licensingCapabilityService,
            PremiumCapabilityKey.AiChat,
            ct);
        return capability is null ? null : new PremiumFeatureUnavailableResult(capability);
    }

    private IActionResult? RefuseClient(Guid clientId, ClientRole role, object? service)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return this.Unauthorized();
        }

        if (AuthHelpers.RequireClientRole(this.HttpContext, clientId, role) is { } forbidden)
        {
            return forbidden;
        }

        return service is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null;
    }
}
