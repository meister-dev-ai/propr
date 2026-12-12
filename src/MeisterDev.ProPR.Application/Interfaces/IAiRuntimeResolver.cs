// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Resolves provider-neutral AI runtimes for product-owned purposes.
/// </summary>
public interface IAiRuntimeResolver
{
    /// <summary>
    ///     Resolves a chat runtime for the given client and purpose.
    /// </summary>
    Task<IResolvedAiChatRuntime> ResolveChatRuntimeAsync(
        Guid clientId,
        AiPurpose purpose,
        CancellationToken ct = default);

    /// <summary>
    ///     Resolves a chat runtime for the given client and configured model identifier (the model's connection is
    ///     implied). Used by production multi-pass review to bind each additional pass to its own configured model.
    /// </summary>
    Task<IResolvedAiChatRuntime> ResolveChatRuntimeForModelAsync(
        Guid clientId,
        Guid configuredModelId,
        CancellationToken ct = default);

    /// <summary>
    ///     Resolves a chat runtime for a configured model that the client allows for the use, such as chat. The resolver
    ///     reads the stored permission of the client, loads the connection of the model whether the client or its tenant
    ///     owns it, applies the rules of chat models and the scope guard again, and creates the runtime with the protocol
    ///     mode Auto and the reasoning level of the permission or the default level of the model.
    /// </summary>
    /// <remarks>
    ///     A model that lost its permission, its verification or the permission of its connection after a user selected it
    ///     is refused with <c>ChatModelNotAllowedException</c>. Without the licensed capability <c>ai-chat</c>, the resolver
    ///     refuses every chat model with <c>ChatUnlicensedException</c> before it reads the permission. Only the control
    ///     plane resolves these runtimes, so the resolvers of offline runs and runners keep this default, which refuses the
    ///     call.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="configuredModelId">The configured model that the client allows for the use.</param>
    /// <param name="use">The use, such as chat.</param>
    /// <param name="reasoningLevel">
    ///     The reasoning level that replaces the level of the stored permission, such as the level that a chat turn stored
    ///     when it was queued, or null for the level of the permission.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<IResolvedAiChatRuntime> ResolveChatRuntimeForUseAsync(
        Guid clientId,
        Guid configuredModelId,
        ClientAiModelUse use,
        AiReasoningLevelOverride? reasoningLevel = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException("This resolver does not resolve the models of client uses such as chat.");

    /// <summary>
    ///     Resolves an embedding runtime for the given client and purpose.
    /// </summary>
    Task<IResolvedAiEmbeddingRuntime> ResolveEmbeddingRuntimeAsync(
        Guid clientId,
        AiPurpose purpose,
        int? expectedDimensions = null,
        CancellationToken ct = default);
}

/// <summary>A reasoning level that replaces the level of the stored permission of a client use.</summary>
/// <param name="Level">The level, or null for the default level of the model.</param>
public sealed record AiReasoningLevelOverride(string? Level);
