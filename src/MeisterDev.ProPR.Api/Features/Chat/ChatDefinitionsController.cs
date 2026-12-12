// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>Returns the texts of the instructions, skills and agents that apply to the chat of the caller.</summary>
/// <remarks>
///     A member who can chat in the client sees which texts ProPR sends to the model. The administrators manage the texts
///     through the endpoints for the definitions of the client and of the tenant.
/// </remarks>
[ApiController]
public sealed class ChatDefinitionsController(
    ChatConversationService? conversations = null,
    ChatDefinitionCatalog? definitions = null) : ControllerBase
{
    /// <summary>Reads an instruction, a skill or an agent that applies to the chat in the client.</summary>
    /// <remarks>
    ///     The availability of the chat lists the definitions with their ids. A definition that is disabled or switched off
    ///     for the client does not apply, and ProPR answers 404 for it. The checks of the caller are the ones of the
    ///     conversations.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The definition with the content of its newest version.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">
    ///     The caller has no role in the client, or one of the codes <c>chat_unlicensed</c>, <c>chat_disabled</c>,
    ///     <c>membership_required</c> or <c>chat_role</c>.
    /// </response>
    /// <response code="404">The client does not exist, or no such definition applies in the client.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("clients/{clientId:guid}/chat/definitions/{definitionId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(AiDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Get(Guid clientId, Guid definitionId, CancellationToken ct)
    {
        var userId = AuthHelpers.GetUserId(this.HttpContext);
        if (userId is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return this.Unauthorized();
        }

        if (AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer) is { } forbidden)
        {
            return forbidden;
        }

        if (conversations is null || definitions is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var access = await conversations.AuthorizeAsync(clientId, userId, ct);
        if (access.Refusal is { } refusal)
        {
            var body = new ChatErrorResponse(refusal.Message, refusal.Code);
            return refusal.Kind == ChatRefusalKind.NotFound ? this.NotFound(body) : this.StatusCode(StatusCodes.Status403Forbidden, body);
        }

        return await definitions.FindAsync(access.Value!.Access.Client, definitionId, ct) is { } definition
            ? this.Ok(definition)
            : this.NotFound(new ChatErrorResponse("No such definition applies in this client."));
    }
}
