// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>
///     The part that the endpoints for the definitions of a tenant and of a client share: the checks of the license and of the
///     body, and the answers.
/// </summary>
/// <remarks>
///     Every write needs the licensed capability <c>ai-chat</c>, and the creation or replacement of an agent needs
///     <c>ai-tasks</c> in addition. The deletion of an agent needs <c>ai-chat</c> only, so an installation whose license does
///     not cover agents any more can remove them. A read needs no capability.
/// </remarks>
public abstract class AiDefinitionsControllerBase(AiDefinitionService? definitions, ILicensingCapabilityService? licensing) : ControllerBase
{
    /// <summary>The service, or null in an installation without a database.</summary>
    protected AiDefinitionService? Definitions => definitions;

    /// <summary>Answers a list.</summary>
    protected async Task<IActionResult> ListAsync(AiDefinitionOwner owner, CancellationToken ct) => this.Ok(await definitions!.ListAsync(owner, ct));

    /// <summary>Answers one definition with its newest content.</summary>
    protected async Task<IActionResult> ReadAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct) =>
        this.Found(await definitions!.FindAsync(owner, definitionId, ct));

    /// <summary>Answers the saved versions of a definition.</summary>
    protected async Task<IActionResult> ReadVersionsAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct) =>
        this.Found(await definitions!.ListVersionsAsync(owner, definitionId, ct));

    /// <summary>Answers the content of a saved version.</summary>
    protected async Task<IActionResult> ReadVersionAsync(AiDefinitionOwner owner, Guid definitionId, int version, CancellationToken ct) =>
        this.Found(await definitions!.FindVersionAsync(owner, definitionId, version, ct));

    /// <summary>Creates a definition.</summary>
    protected async Task<IActionResult> CreateAsync(AiDefinitionOwner owner, CreateAiDefinitionRequest? request, CancellationToken ct)
    {
        if (await this.RefuseWriteAsync(ct) is { } refused)
        {
            return refused;
        }

        if (request?.Kind is not { } kind || !Enum.IsDefined(kind))
        {
            return this.BadRequest(new ChatErrorResponse("kind is required: instruction, skill or agent."));
        }

        return await this.RequireAgentsAsync(kind, ct)
               ?? this.Answer(await definitions!.CreateAsync(owner, kind, request.Enabled, request.Content, this.UserId, ct));
    }

    /// <summary>Replaces a definition.</summary>
    protected async Task<IActionResult> ReplaceAsync(
        AiDefinitionOwner owner,
        Guid definitionId,
        ReplaceAiDefinitionRequest? request,
        CancellationToken ct)
    {
        if (await this.RefuseWriteAsync(ct) is { } refused)
        {
            return refused;
        }

        if (request?.Version is not { } version)
        {
            return this.BadRequest(new ChatErrorResponse("version is required."));
        }

        var stored = await definitions!.FindAsync(owner, definitionId, ct);
        return stored is not null && await this.RequireAgentsAsync(stored.Definition.Kind, ct) is { } unlicensed
            ? unlicensed
            : this.Answer(await definitions.ReplaceAsync(owner, definitionId, version, request.Enabled, request.Content, this.UserId, ct));
    }

    /// <summary>Deletes a definition.</summary>
    protected async Task<IActionResult> DeleteAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct)
    {
        if (await this.RequireAsync(PremiumCapabilityKey.AiChat, ct) is { } unlicensed)
        {
            return unlicensed;
        }

        var result = await definitions!.DeleteAsync(owner, definitionId, this.UserId, ct);
        return result.Outcome == AiDefinitionWriteOutcome.Saved ? this.NoContent() : this.Answer(result);
    }

    /// <summary>Sets the order of the definitions of one kind.</summary>
    protected async Task<IActionResult> SetOrderAsync(AiDefinitionOwner owner, SetAiDefinitionOrderRequest? request, CancellationToken ct)
    {
        if (await this.RefuseWriteAsync(ct) is { } refused)
        {
            return refused;
        }

        if (request?.Kind is not { } kind || !Enum.IsDefined(kind) || request.DefinitionIds is not { } definitionIds)
        {
            return this.BadRequest(new ChatErrorResponse("kind and definitionIds are required."));
        }

        var result = await definitions!.SetOrderAsync(owner, kind, definitionIds, this.UserId, ct);
        return result.Outcome == AiDefinitionWriteOutcome.Saved
            ? this.Ok(result.List)
            : this.Conflict(new ChatErrorResponse(result.Error!, ChatCodes.DefinitionChanged));
    }

    /// <summary>Returns the answer for a write that the license or an unreadable body refuses, or null.</summary>
    protected async Task<IActionResult?> RefuseWriteAsync(CancellationToken ct) =>
        await this.RequireAsync(PremiumCapabilityKey.AiChat, ct) ?? ChatRequestBindingErrorAttribute.UnreadableBody(this.HttpContext);

    /// <summary>Returns the answer for the outcome of a write.</summary>
    protected IActionResult Answer(AiDefinitionWriteResult result) => result.Outcome switch
    {
        AiDefinitionWriteOutcome.Saved => this.Ok(result.Definition),
        AiDefinitionWriteOutcome.NotFound => this.NotFound(new ChatErrorResponse("The definition does not exist.")),
        AiDefinitionWriteOutcome.ReadOnly => this.StatusCode(StatusCodes.Status403Forbidden, new ChatErrorResponse(result.Error!)),
        AiDefinitionWriteOutcome.Changed => this.Conflict(new ChatErrorResponse(result.Error!, ChatCodes.DefinitionChanged)),
        AiDefinitionWriteOutcome.NameTaken => this.BadRequest(new ChatErrorResponse(result.Error!, ChatCodes.DefinitionNameTaken)),
        _ => this.BadRequest(new ChatErrorResponse(result.Error!)),
    };

    /// <summary>The calling user, or null for a caller without a user.</summary>
    protected Guid? UserId => AuthHelpers.GetUserId(this.HttpContext);

    /// <summary>Returns 503 in an installation without a database, or null.</summary>
    protected IActionResult? RefuseWithoutDatabase() => definitions is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null;

    private IActionResult Found(object? answer) =>
        answer is null ? this.NotFound(new ChatErrorResponse("The definition or the version does not exist.")) : this.Ok(answer);

    private async Task<IActionResult?> RequireAgentsAsync(AiDefinitionKind kind, CancellationToken ct) =>
        kind == AiDefinitionKind.Agent ? await this.RequireAsync(PremiumCapabilityKey.AiTasks, ct) : null;

    private async Task<IActionResult?> RequireAsync(string capabilityKey, CancellationToken ct) =>
        await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, capabilityKey, ct) is { } capability
            ? new PremiumFeatureUnavailableResult(capability)
            : null;
}
