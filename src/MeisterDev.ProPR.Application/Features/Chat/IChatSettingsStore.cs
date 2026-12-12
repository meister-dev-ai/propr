// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Reads and writes the chat settings of clients and the chat permission of tenant AI connections.</summary>
public interface IChatSettingsStore
{
    /// <summary>Returns the client with the chat policy and retention period of its tenant, or null when the client does not exist.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatClientContext?> GetClientAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns the stored chat models and the chat scope of the client.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatStoredSettings> GetSettingsAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns the stored permission of the client to use the configured model for the use, or null.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="configuredModelId">The configured model.</param>
    /// <param name="use">The use.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatModelUseRow?> GetModelUseAsync(Guid clientId, Guid configuredModelId, ClientAiModelUse use, CancellationToken ct = default);

    /// <summary>
    ///     Returns the enabled SCM scopes of the client's active SCM connections, each with the repositories that the pull
    ///     request index lists under it.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ChatScopeCandidate>> ListScopeCandidatesAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>Returns the enabled ProCursor sources of the client.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ChatProCursorSourceCandidate>> ListProCursorSourcesAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>
    ///     Replaces the chat models and the chat scope of the client and writes the entry
    ///     <c>client.chat_settings.updated</c> into the audit history of the tenant, in one transaction. The models of
    ///     other uses stay.
    /// </summary>
    /// <remarks>
    ///     The store reads the chat policy of the tenant again inside the transaction, under a lock that a change of the
    ///     tenant waits for. When the policy forbids chat at that moment, the store writes nothing and returns
    ///     <see cref="ChatSettingsWriteOutcome.ChatDisabled" />. When a model, a connection, an SCM scope or a ProCursor
    ///     source of the replacement was deleted after the caller validated it, the store rolls the replacement back and
    ///     returns <see cref="ChatSettingsWriteOutcome.Invalid" />. Otherwise it returns
    ///     <see cref="ChatSettingsWriteOutcome.Saved" />.
    /// </remarks>
    /// <param name="replacement">The new settings.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ChatSettingsWriteOutcome> ReplaceAsync(ChatSettingsReplacement replacement, CancellationToken ct = default);

    /// <summary>
    ///     Allows or forbids chat on a connection of the tenant and writes the entry <c>ai.connection.chat_use_updated</c>
    ///     into the audit history of the tenant when the value changes. Returns null when the tenant owns no connection
    ///     with this identifier.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="connectionId">The tenant connection.</param>
    /// <param name="allowed">Whether the clients of the tenant can use the connection for chat.</param>
    /// <param name="actorUserId">The user who changes the permission, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ConnectionChatUse?> SetConnectionChatUseAsync(
        Guid tenantId,
        Guid connectionId,
        bool allowed,
        Guid? actorUserId,
        CancellationToken ct = default);
}
