// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.AI;

// ResolveChatRuntimeForUseAsync resolves a model that a client selected for a use, such as chat or fixes. For the use
// chat, ProPR needs the licensed capability ai-chat.
public sealed partial class AiRuntimeResolver
{
    /// <inheritdoc />
    public async Task<IResolvedAiChatRuntime> ResolveChatRuntimeForUseAsync(
        Guid clientId,
        Guid configuredModelId,
        ClientAiModelUse use,
        AiReasoningLevelOverride? reasoningLevel = null,
        CancellationToken ct = default)
    {
        // The host registers these four services only with a database. A resolver without one of them resolves no model
        // of a client use, so a composition without the licensing service cannot resolve a chat model past the license.
        if (clientModelUses is null || scopeGuard is null || clients is null || licensing is null)
        {
            throw new NotSupportedException("The models of client uses such as chat need the database.");
        }

        // The chat needs the licensed capability ai-chat. ProPR checks it before it reads the permission of the client, so
        // an installation without the capability resolves no chat model, also one that a client selected while the
        // capability was available. The use Fix belongs to change jobs, which are not part of the capability.
        if (use == ClientAiModelUse.Chat
            && await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.AiChat, ct) is { } capability)
        {
            throw new ChatUnlicensedException(capability.Message ?? $"Capability '{capability.Key}' is unavailable.");
        }

        var useName = use == ClientAiModelUse.Fix ? "fixes" : "chat";
        var row = await clientModelUses.GetModelUseAsync(clientId, configuredModelId, use, ct)
                  ?? throw new ChatModelNotAllowedException(configuredModelId, $"The client does not allow this model for {useName}.");

        // The connection is loaded by its identifier, because a tenant connection belongs to no client; the rules below
        // decide whether this client can use it.
        var connection = await aiConnectionRepository.GetByIdAsync(row.ConnectionId, ct);
        var model = connection?.ConfiguredModels.FirstOrDefault(candidate => candidate.Id == configuredModelId);
        var tenantId = await clients.GetTenantIdAsync(clientId, ct);
        if (connection is null || model is null || tenantId is not { } owner || owner == Guid.Empty)
        {
            throw new ChatModelNotAllowedException(configuredModelId, $"The model is no longer available for {useName}.");
        }

        var refusal = await ChatModelRules.RefusalAsync(connection, model, clientId, owner, scopeGuard, ct);
        if (refusal is not null)
        {
            throw new ChatModelNotAllowedException(configuredModelId, refusal);
        }

        // The level of the permission takes the place of a logical model's level; without one, the default level of the
        // model applies. A caller that stored a level earlier, such as a queued chat turn, replaces the level of the
        // permission with it, after the permission itself was checked above.
        var level = reasoningLevel is null ? row.ReasoningLevel : reasoningLevel.Level;
        var binding = new AiPurposeBindingDto(
            Guid.NewGuid(),
            AiPurpose.ReviewDefault,
            model.Id,
            model.RemoteModelId,
            ProviderDeclaredProtocolModes.Auto,
            ReasoningLevel: level);
        var runtime = runtimeFactory.CreateChatRuntime(connection, model, binding);
        return WithPurposeLevel(
            runtime is ResolvedAiChatRuntime bound ? bound with { LogicalModelReasoningLevel = level } : runtime,
            assignmentLevel: null);
    }
}
