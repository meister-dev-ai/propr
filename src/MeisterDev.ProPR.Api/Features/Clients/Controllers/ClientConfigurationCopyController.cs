// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Api.Features.ProCursor;
using MeisterDev.ProPR.Application.Features.Clients.Contracts;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Copies selected configuration between clients administered by the caller.</summary>
[ApiController]
[Route("clients/{clientId:guid}/configuration-copy")]
[TenantData(TenantDataAccess.Metadata)]
public sealed class ClientConfigurationCopyController(
    IClientConfigurationCopyService copyService,
    ILicensingCapabilityService licensing,
    IProCursorGateway proCursor) : ControllerBase
{
    /// <summary>Lists the other clients whose configuration the caller can copy.</summary>
    /// <param name="clientId">Destination client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Eligible source clients.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">The caller lacks the required administration rights.</response>
    /// <response code="404">The destination is unavailable.</response>
    [HttpGet("sources")]
    [ProducesResponseType(typeof(IReadOnlyList<ClientConfigurationSource>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListSources(Guid clientId, CancellationToken ct)
    {
        if (this.RequireDestinationAccess(clientId) is { } denied)
        {
            return denied;
        }

        var sources = await copyService.ListSourcesAsync(clientId, this.GetCopyAccess(), ct);
        return sources is null ? this.NotFound() : this.Ok(sources);
    }

    /// <summary>Lists the source client's SCM and AI connections without credentials.</summary>
    /// <param name="clientId">Destination client identifier.</param>
    /// <param name="sourceClientId">Source client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The source's selectable connections.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">The caller lacks the required administration rights.</response>
    /// <response code="404">The source or destination is unavailable.</response>
    [HttpGet("sources/{sourceClientId:guid}")]
    [ProducesResponseType(typeof(ClientConfigurationSourceConnections), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListSourceConnections(Guid clientId, Guid sourceClientId, CancellationToken ct)
    {
        if (this.RequireDestinationAccess(clientId) is { } denied)
        {
            return denied;
        }

        var connections = await copyService.GetSourceConnectionsAsync(clientId, sourceClientId, this.GetCopyAccess(), ct);
        return connections is null ? this.NotFound() : this.Ok(connections);
    }

    /// <summary>Applies the selected categories and adds the selected connections without credentials.</summary>
    /// <param name="clientId">Destination client identifier.</param>
    /// <param name="request">Source client, categories, and selected source connection identifiers.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The selected configuration was copied.</response>
    /// <response code="400">The selection is invalid.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">The caller lacks administration rights.</response>
    /// <response code="404">The source, destination, or ProCursor service is unavailable.</response>
    /// <response code="409">The selection conflicts with the destination or requires an unavailable capability.</response>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Copy(Guid clientId, [FromBody] ClientConfigurationCopyRequest request, CancellationToken ct)
    {
        if (this.RequireDestinationAccess(clientId) is { } denied)
        {
            return denied;
        }

        if (request.BudgetSettings && await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.Budgeting, ct) is
                { } budgeting)
        {
            return new PremiumFeatureUnavailableResult(budgeting);
        }

        if (request.CodeInsightsSettings && await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.CodeInsights, ct) is
                { } codeInsights)
        {
            return new PremiumFeatureUnavailableResult(codeInsights);
        }

        if (request.AiDefinitions && await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.AiChat, ct) is
                { } aiChat)
        {
            return new PremiumFeatureUnavailableResult(aiChat);
        }

        if (request.ProCursorSettings && !proCursor.IsConfigured)
        {
            return ProCursorNotConfigured.Answer(this);
        }

        var result = await copyService.CopyAsync(clientId, request, this.GetCopyAccess(), ct);
        return result.Error switch
        {
            ClientConfigurationCopyError.None => this.NoContent(),
            ClientConfigurationCopyError.NotFound => this.NotFound(),
            ClientConfigurationCopyError.InvalidSelection => this.Problem(result.Message, statusCode: StatusCodes.Status400BadRequest),
            ClientConfigurationCopyError.Conflict => this.Problem(result.Message, statusCode: StatusCodes.Status409Conflict),
            _ => throw new InvalidOperationException("Unknown configuration copy result."),
        };
    }

    private IActionResult? RequireDestinationAccess(Guid clientId) =>
        AuthHelpers.RequireAnyTenantRole(this.HttpContext, TenantRole.TenantAdministrator)
        ?? AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientAdministrator);

    private ClientConfigurationCopyAccess GetCopyAccess() => new(
        AuthHelpers.IsAdmin(this.HttpContext),
        AuthHelpers.GetTenantRoles(this.HttpContext)
            .Where(role => role.Value >= TenantRole.TenantAdministrator).Select(role => role.Key).ToArray(),
        AuthHelpers.GetClientRoles(this.HttpContext)
            .Where(role => role.Value >= ClientRole.ClientAdministrator).Select(role => role.Key).ToArray(),
        AuthHelpers.GetUserId(this.HttpContext));
}
