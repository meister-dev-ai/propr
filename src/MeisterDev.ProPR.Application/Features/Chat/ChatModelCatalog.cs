// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>
///     Lists the configured models that a client can consider for chat: the chat models of the client's connections and of
///     its tenant's connections, and every stored chat model, each with whether the client can use it now.
/// </summary>
public sealed class ChatModelCatalog(IAiConnectionRepository connections, IAiConnectionScopeGuard scopeGuard)
{
    /// <summary>Returns the candidate models of the client, the client's connections first.</summary>
    /// <param name="client">The client and its tenant.</param>
    /// <param name="stored">The stored chat models of the client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<ChatModelCandidate>> ListAsync(
        ChatClientContext client,
        IReadOnlyList<ChatModelUseRow> stored,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(stored);

        var rows = stored.ToDictionary(row => row.ConfiguredModelId);
        var owned = await connections.GetByClientAsync(client.ClientId, ct).ConfigureAwait(false);
        var inherited = await connections.GetByTenantAsync(client.TenantId, ct).ConfigureAwait(false);
        var listed = Ordered(owned).Concat(Ordered(inherited))
            .Where(connection => connection.ConfiguredModels.Any(model => model.SupportsChat || rows.ContainsKey(model.Id)))
            .ToList();

        // The scope guard checks the whole list with one read of the tenant's provider policy. Only a connection that it
        // refuses is asked again, for the reason that the settings show.
        var accepted = listed.Count == 0
            ? new HashSet<Guid>()
            : await scopeGuard.ValidateManyAsync(listed, client.TenantId, ct).ConfigureAwait(false);
        var candidates = new List<ChatModelCandidate>();
        foreach (var connection in listed)
        {
            var guardRefusal = accepted.Contains(connection.Id)
                ? null
                : await scopeGuard.ValidateAsync(connection, client.TenantId, ct).ConfigureAwait(false);
            foreach (var model in connection.ConfiguredModels.OrderBy(model => model.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                rows.TryGetValue(model.Id, out var row);
                if (!model.SupportsChat && row is null)
                {
                    continue;
                }

                var reason = ChatModelRules.Refusal(connection, model, client.ClientId, client.TenantId, guardRefusal);
                candidates.Add(
                    new ChatModelCandidate(
                        model.Id,
                        model.DisplayName,
                        model.RemoteModelId,
                        connection.Id,
                        connection.DisplayName,
                        connection.ProviderKind,
                        connection.TenantId is { } tenantId && tenantId != Guid.Empty,
                        reason is null,
                        reason,
                        row is not null,
                        row?.IsDefault ?? false,
                        row?.ReasoningLevel,
                        model.DefaultReasoningLevel,
                        model.ReasoningLevels,
                        ChatPrompt.ContextTokens(model.MaxInputTokens, model.MaxContextTokens)));
            }
        }

        return candidates;
    }

    /// <summary>Returns the stored chat models that the client can use now, as the availability reports them.</summary>
    /// <param name="client">The client and its tenant.</param>
    /// <param name="stored">The stored chat models of the client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<ChatAvailableModel>> ListUsableAsync(
        ChatClientContext client,
        IReadOnlyList<ChatModelUseRow> stored,
        CancellationToken ct = default)
    {
        if (stored.Count == 0)
        {
            return [];
        }

        var candidates = await this.ListAsync(client, stored, ct).ConfigureAwait(false);
        return
        [
            .. candidates.Where(candidate => candidate is { Selected: true, Selectable: true })
                .OrderByDescending(candidate => candidate.IsDefault)
                .Select(candidate => new ChatAvailableModel(
                    candidate.ConfiguredModelId,
                    candidate.Name,
                    candidate.ProviderFamily,
                    candidate.IsDefault,
                    candidate.ConnectionId,
                    candidate.ConnectionName,
                    candidate.ContextTokens)),
        ];
    }

    private static IEnumerable<AiConnectionDto> Ordered(IReadOnlyList<AiConnectionDto> list) =>
        list.OrderBy(connection => connection.DisplayName, StringComparer.OrdinalIgnoreCase);
}
