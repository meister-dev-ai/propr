// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Api.OpenApi;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>The instructions, skills and agents of a tenant for the chat.</summary>
[ApiController]
public sealed class TenantAiDefinitionsController(
    AiDefinitionService? definitions = null,
    // The host registers both services only when the installation has a database; without one, every endpoint answers 503.
    ILicensingCapabilityService? licensingCapabilityService = null)
    : AiDefinitionsControllerBase(definitions, licensingCapabilityService)
{
    /// <summary>Lists the instructions, skills and agents of the tenant.</summary>
    /// <remarks>
    ///     The list is ordered by kind and, within a kind, by the order that decides the order of the instructions in the chat.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The definitions without their texts.</response>
    /// <response code="404">The tenant does not exist.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("tenants/{tenantId:guid}/ai-definitions")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(AiDefinitionList), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(Guid tenantId, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.ListAsync(owner!, ct);
    }

    /// <summary>Reads an instruction, a skill or an agent with the content of its newest version.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The definition.</response>
    /// <response code="404">The tenant or the definition does not exist.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("tenants/{tenantId:guid}/ai-definitions/{definitionId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(AiDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Get(Guid tenantId, Guid definitionId, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.ReadAsync(owner!, definitionId, ct);
    }

    /// <summary>Lists the saved versions of a definition, the newest first.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The versions.</response>
    /// <response code="404">The tenant or the definition does not exist.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("tenants/{tenantId:guid}/ai-definitions/{definitionId:guid}/versions")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(AiDefinitionVersionList), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ListVersions(Guid tenantId, Guid definitionId, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.ReadVersionsAsync(owner!, definitionId, ct);
    }

    /// <summary>Reads the content of a saved version.</summary>
    /// <remarks>
    ///     A replacement with this content saves it as the newest version.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="version">The number of the version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The content.</response>
    /// <response code="404">The tenant, the definition or the version does not exist.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("tenants/{tenantId:guid}/ai-definitions/{definitionId:guid}/versions/{version:int}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(AiDefinitionContent), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetVersion(Guid tenantId, Guid definitionId, int version, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.ReadVersionAsync(owner!, definitionId, version, ct);
    }

    /// <summary>Creates an instruction, a skill or an agent.</summary>
    /// <remarks>
    ///     ProPR stores the definition as the last of its kind and writes <c>ai.definition.created</c> into the audit history of the
    ///     tenant. The text must not contain secrets, because the model can repeat it in an answer.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="request">The kind and the content.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The stored definition.</response>
    /// <response code="400">The body breaks a rule, or another definition of the kind has the name (<c>definition_name_taken</c>).</response>
    /// <response code="404">The tenant does not exist.</response>
    /// <response code="409">The installation lacks the licensed capability <c>ai-chat</c>, or <c>ai-tasks</c> for an agent (<c>premium_feature_unavailable</c>).</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPost("tenants/{tenantId:guid}/ai-definitions")]
    [TenantData(TenantDataAccess.Metadata)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(AiDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Create(Guid tenantId, [FromBody] CreateAiDefinitionRequest? request, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.CreateAsync(owner!, request, ct);
    }

    /// <summary>Replaces an instruction, a skill or an agent.</summary>
    /// <remarks>
    ///     A changed content becomes a new version, and the earlier versions stay readable. A change of <c>enabled</c> alone adds no
    ///     version. ProPR writes <c>ai.definition.updated</c> into the audit history of the tenant.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="request">The version that the caller read and the new content.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The stored definition.</response>
    /// <response code="400">The body breaks a rule, or another definition of the kind has the name (<c>definition_name_taken</c>).</response>
    /// <response code="404">The tenant or the definition does not exist.</response>
    /// <response code="409">A newer version exists (<c>definition_changed</c>), or the installation lacks the licensed capability <c>ai-chat</c>, or <c>ai-tasks</c> for an agent.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPut("tenants/{tenantId:guid}/ai-definitions/{definitionId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(AiDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Replace(Guid tenantId, Guid definitionId, [FromBody] ReplaceAiDefinitionRequest? request, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.ReplaceAsync(owner!, definitionId, request, ct);
    }

    /// <summary>Deletes an instruction, a skill or an agent with its versions.</summary>
    /// <remarks>
    ///     ProPR writes <c>ai.definition.deleted</c> into the audit history of the tenant.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">ProPR deleted the definition.</response>
    /// <response code="404">The tenant or the definition does not exist.</response>
    /// <response code="409">The installation lacks the licensed capability <c>ai-chat</c> (<c>premium_feature_unavailable</c>).</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpDelete("tenants/{tenantId:guid}/ai-definitions/{definitionId:guid}")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(Guid tenantId, Guid definitionId, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.DeleteAsync(owner!, definitionId, ct);
    }

    /// <summary>Sets the order of the instructions, the skills or the agents.</summary>
    /// <remarks>
    ///     The list holds every definition of the kind that the tenant owns. ProPR writes <c>ai.definition.order_updated</c> into the
    ///     audit history of the tenant when the order changes.
    /// </remarks>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="request">The kind and the definitions in their new order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The definitions in their new order.</response>
    /// <response code="400">The body breaks a rule.</response>
    /// <response code="404">The tenant does not exist.</response>
    /// <response code="409">The list is not the stored list of the kind (<c>definition_changed</c>), or the installation lacks the licensed capability <c>ai-chat</c>.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller is no Tenant administrator of the tenant.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPut("tenants/{tenantId:guid}/ai-definitions/order")]
    [TenantData(TenantDataAccess.Metadata)]
    [ChatRequestBindingError]
    [ProducesResponseType(typeof(AiDefinitionList), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ChatErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesPremiumFeatureUnavailable]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SetOrder(Guid tenantId, [FromBody] SetAiDefinitionOrderRequest? request, CancellationToken ct)
    {
        var (owner, refusal) = await this.OwnerAsync(tenantId, ct);
        return refusal ?? await this.SetOrderAsync(owner!, request, ct);
    }

    private async Task<(AiDefinitionOwner? Owner, IActionResult? Refusal)> OwnerAsync(Guid tenantId, CancellationToken ct)
    {
        if (this.UserId is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return (null, this.Unauthorized());
        }

        if (AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator) is { } forbidden)
        {
            return (null, forbidden);
        }

        if (this.RefuseWithoutDatabase() is { } unavailable)
        {
            return (null, unavailable);
        }

        var owner = await this.Definitions!.FindTenantAsync(tenantId, ct);
        return owner is null ? (null, this.NotFound(new ChatErrorResponse("The tenant does not exist."))) : (owner, null);
    }
}
