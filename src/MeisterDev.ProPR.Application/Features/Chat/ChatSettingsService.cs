// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Reads and replaces the chat models and the chat scope of a client, and the chat permission of tenant connections.</summary>
/// <remarks>
///     A replacement checks every model against <see cref="ChatModelRules" />, every SCM scope against the enabled scopes of
///     the client's active connections, every repository against the pull request index and every ProCursor source against
///     the enabled sources of the client. ProPR stores nothing when one check fails, and it refuses every replacement while
///     the tenant forbids chat, so the stored settings stay as they were until chat is allowed again.
/// </remarks>
public sealed class ChatSettingsService(
    IChatSettingsStore store,
    ChatModelCatalog models,
    IOptions<ChatInstallationOptions> options,
    IProCursorGateway? proCursor = null)
{
    private const string OrganizationScope = "organization";

    private const string DeletedDuringSaveMessage =
        "A selected model, connection, SCM scope or ProCursor source was deleted while ProPR saved the chat settings. "
        + "Reload the chat settings and save them again.";

    /// <summary>Returns the chat settings of the client, or null when the client does not exist.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatSettings?> GetAsync(Guid clientId, CancellationToken ct = default)
    {
        var client = await store.GetClientAsync(clientId, ct).ConfigureAwait(false);
        return client is null ? null : await this.ReadAsync(client, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces the chat models and the chat scope of the client.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="selections">The chat models; null and a null entry are refused.</param>
    /// <param name="scope">The chat scope; null and a scope without both modes are refused.</param>
    /// <param name="actorUserId">The user who replaces the settings, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatSettingsWriteResult> ReplaceAsync(
        Guid clientId,
        IReadOnlyList<ChatModelSelection?>? selections,
        ChatScopeRequest? scope,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        var client = await store.GetClientAsync(clientId, ct).ConfigureAwait(false);
        if (client is null)
        {
            return new ChatSettingsWriteResult(ChatSettingsWriteOutcome.ClientNotFound, null, null);
        }

        if (!client.Policy.AllowsChat(options.Value.AllowedByDefault))
        {
            return new ChatSettingsWriteResult(ChatSettingsWriteOutcome.ChatDisabled, null, ChatCodes.ChatDisabledMessage);
        }

        if (selections is null || scope is null)
        {
            return Invalid("models and scope are required.");
        }

        if (selections.Any(selection => selection is null))
        {
            return Invalid("An entry of models is empty.");
        }

        if (RequiredModeError(scope) is { } modeError)
        {
            return Invalid(modeError);
        }

        var stored = await store.GetSettingsAsync(clientId, ct).ConfigureAwait(false);
        var candidates = await models.ListAsync(client, stored.Models, ct).ConfigureAwait(false);
        var (writes, modelError) = CheckModels([.. selections.OfType<ChatModelSelection>()], candidates);
        if (modelError is not null)
        {
            return Invalid(modelError);
        }

        var scopeCandidates = await store.ListScopeCandidatesAsync(clientId, ct).ConfigureAwait(false);
        var sources = await store.ListProCursorSourcesAsync(clientId, ct).ConfigureAwait(false);
        var (normalizedScope, scopeError) = CheckScope(scope, scopeCandidates, sources);
        if (scopeError is not null)
        {
            return Invalid(scopeError);
        }

        var outcome = await store.ReplaceAsync(
                new ChatSettingsReplacement(
                    client,
                    writes,
                    normalizedScope!,
                    actorUserId,
                    AuditDetail(client.ClientId, writes, candidates, normalizedScope!, scopeCandidates),
                    options.Value.AllowedByDefault),
                ct)
            .ConfigureAwait(false);

        // The tenant can forbid chat after the check above, and an administrator can delete a selected model, connection,
        // scope or source; the store checks both again when it writes.
        return outcome switch
        {
            ChatSettingsWriteOutcome.ChatDisabled => new ChatSettingsWriteResult(ChatSettingsWriteOutcome.ChatDisabled, null, ChatCodes.ChatDisabledMessage),
            ChatSettingsWriteOutcome.Invalid => Invalid(DeletedDuringSaveMessage),
            _ => new ChatSettingsWriteResult(ChatSettingsWriteOutcome.Saved, await this.ReadAsync(client, ct).ConfigureAwait(false), null),
        };
    }

    /// <summary>
    ///     Allows or forbids chat on a connection of the tenant. Returns null when the tenant owns no connection with this
    ///     identifier.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="connectionId">The tenant connection.</param>
    /// <param name="allowed">Whether the clients of the tenant can use the connection for chat.</param>
    /// <param name="actorUserId">The user who changes the permission, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ConnectionChatUse?> SetConnectionChatUseAsync(
        Guid tenantId,
        Guid connectionId,
        bool allowed,
        Guid? actorUserId,
        CancellationToken ct = default) =>
        store.SetConnectionChatUseAsync(tenantId, connectionId, allowed, actorUserId, ct);

    private async Task<ChatSettings> ReadAsync(ChatClientContext client, CancellationToken ct)
    {
        var allowed = client.Policy.AllowsChat(options.Value.AllowedByDefault);
        var retentionDays = client.RetentionDays ?? options.Value.RetentionDays;
        var proCursorAvailable = proCursor?.IsConfigured == true;
        if (!allowed)
        {
            return new ChatSettings(false, client.Policy, options.Value.AllowedByDefault, retentionDays, [], null, [], proCursorAvailable, [], null, null);
        }

        var stored = await store.GetSettingsAsync(client.ClientId, ct).ConfigureAwait(false);
        return new ChatSettings(
            true,
            client.Policy,
            options.Value.AllowedByDefault,
            retentionDays,
            await models.ListAsync(client, stored.Models, ct).ConfigureAwait(false),
            stored.Scope,
            await store.ListScopeCandidatesAsync(client.ClientId, ct).ConfigureAwait(false),
            proCursorAvailable,
            proCursorAvailable ? await store.ListProCursorSourcesAsync(client.ClientId, ct).ConfigureAwait(false) : [],
            stored.UpdatedAt,
            stored.UpdatedByUserId);
    }

    private static (IReadOnlyList<ChatModelUseWrite> Writes, string? Error) CheckModels(
        IReadOnlyList<ChatModelSelection> selections,
        IReadOnlyList<ChatModelCandidate> candidates)
    {
        if (selections.Count > 0 && selections.Count(selection => selection.IsDefault) != 1)
        {
            return ([], "Exactly one chat model must be the default.");
        }

        var writes = new List<ChatModelUseWrite>();
        var byId = candidates.ToDictionary(candidate => candidate.ConfiguredModelId);
        foreach (var selection in selections)
        {
            if (writes.Any(write => write.ConfiguredModelId == selection.ConfiguredModelId))
            {
                return ([], $"The model {selection.ConfiguredModelId} is listed twice.");
            }

            if (!byId.TryGetValue(selection.ConfiguredModelId, out var candidate))
            {
                return ([], $"The model {selection.ConfiguredModelId} is no model of an AI connection of this client or its tenant.");
            }

            if (!candidate.Selectable)
            {
                return ([], $"The model '{candidate.Name}' cannot be a chat model. {candidate.Reason}");
            }

            var level = ReasoningLevelSelection.Normalize(selection.ReasoningLevel);
            var levelRefusal = ReasoningLevelSelection.Refusal(level, candidate.ReasoningLevels, candidate.Name);
            if (levelRefusal is not null)
            {
                return ([], levelRefusal);
            }

            writes.Add(new ChatModelUseWrite(candidate.ConfiguredModelId, candidate.ConnectionId, selection.IsDefault, level));
        }

        return (writes, null);
    }

    // A missing mode is refused, so a request that leaves it out cannot widen a restricted scope to all.
    private static string? RequiredModeError(ChatScopeRequest scope)
    {
        if (scope.ScmScopeMode is not { } scmMode)
        {
            return "scope.scmScopeMode is required: all or selected.";
        }

        if (scope.ProCursorSourceMode is not { } sourceMode)
        {
            return "scope.proCursorSourceMode is required: all, selected or none.";
        }

        return !Enum.IsDefined(scmMode) || !Enum.IsDefined(sourceMode)
            ? "scmScopeMode is all or selected, and proCursorSourceMode is all, selected or none."
            : null;
    }

    private static (ChatScopeSelection? Scope, string? Error) CheckScope(
        ChatScopeRequest scope,
        IReadOnlyList<ChatScopeCandidate> candidates,
        IReadOnlyList<ChatProCursorSourceCandidate> sources)
    {
        var scmMode = scope.ScmScopeMode!.Value;
        var sourceMode = scope.ProCursorSourceMode!.Value;
        var entries = scope.ScmScopes ?? [];
        var sourceIds = scope.ProCursorSourceIds ?? [];
        if (scmMode != ChatScmScopeMode.Selected && entries.Count > 0)
        {
            return (null, "List SCM scopes only when scmScopeMode is selected.");
        }

        if (sourceMode != ChatProCursorSourceMode.Selected && sourceIds.Count > 0)
        {
            return (null, "List ProCursor sources only when proCursorSourceMode is selected.");
        }

        var byId = candidates.ToDictionary(candidate => candidate.ScopeId);
        var normalized = new List<ChatScmScopeSelection>();
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                return (null, "An SCM scope entry is empty.");
            }

            if (normalized.Any(scmScope => scmScope.ScopeId == entry.ScopeId))
            {
                return (null, $"The SCM scope {entry.ScopeId} is listed twice.");
            }

            if (!byId.TryGetValue(entry.ScopeId, out var candidate))
            {
                return (null, $"The SCM scope {entry.ScopeId} is no enabled scope of an active SCM connection of this client.");
            }

            var (repositories, repositoryError) = CheckRepositories(entry.Repositories ?? [], candidate);
            if (repositoryError is not null)
            {
                return (null, repositoryError);
            }

            normalized.Add(new ChatScmScopeSelection(candidate.ScopeId, repositories));
        }

        var known = sources.Select(source => source.SourceId).ToHashSet();
        var listed = new List<Guid>();
        foreach (var sourceId in sourceIds)
        {
            if (listed.Contains(sourceId))
            {
                return (null, $"The ProCursor source {sourceId} is listed twice.");
            }

            if (!known.Contains(sourceId))
            {
                return (null, $"The ProCursor source {sourceId} is no enabled ProCursor source of this client.");
            }

            listed.Add(sourceId);
        }

        return (new ChatScopeSelection(scmMode, normalized, sourceMode, listed), null);
    }

    private static (IReadOnlyList<ChatRepository> Repositories, string? Error) CheckRepositories(
        IReadOnlyList<ChatRepository> listed,
        ChatScopeCandidate candidate)
    {
        if (listed.Count > 0 && !string.Equals(candidate.ScopeType, OrganizationScope, StringComparison.OrdinalIgnoreCase))
        {
            return ([], $"The scope '{candidate.DisplayName}' is a repository scope, so it takes no list of repositories.");
        }

        // The display path comes from the index, so the stored entry shows the path that the index lists.
        var repositories = new List<ChatRepository>();
        foreach (var repository in listed)
        {
            if (repository is null)
            {
                return ([], "A repository entry is empty.");
            }

            if (repositories.Any(known => ChatScopeResolution.SameRepository(known, repository)))
            {
                return ([], $"The repository {repository.RepositoryId} is listed twice in the scope '{candidate.DisplayName}'.");
            }

            var indexed = candidate.Repositories.FirstOrDefault(known => ChatScopeResolution.SameRepository(known, repository));
            if (indexed is null)
            {
                return ([], $"The pull request index lists no repository {repository.RepositoryId} under the scope '{candidate.DisplayName}'.");
            }

            repositories.Add(indexed);
        }

        return (repositories, null);
    }

    private static string AuditDetail(
        Guid clientId,
        IReadOnlyList<ChatModelUseWrite> writes,
        IReadOnlyList<ChatModelCandidate> candidates,
        ChatScopeSelection scope,
        IReadOnlyList<ChatScopeCandidate> scopeCandidates)
    {
        var names = candidates.ToDictionary(candidate => candidate.ConfiguredModelId, candidate => candidate.Name);
        var scopeNames = scopeCandidates.ToDictionary(candidate => candidate.ScopeId, candidate => candidate.DisplayName);
        return ChatAuditText.SettingsDetail(
            clientId,
            [
                .. writes.Select(write =>
                    names[write.ConfiguredModelId]
                    + (write.IsDefault ? " (default)" : string.Empty)
                    + (write.ReasoningLevel is null ? string.Empty : $" [reasoning {write.ReasoningLevel}]")),
            ],
            scope,
            [
                .. scope.ScmScopes.Select(entry =>
                    scopeNames[entry.ScopeId]
                    + (entry.Repositories.Count == 0
                        ? string.Empty
                        : $" ({entry.Repositories.Count.ToString(CultureInfo.InvariantCulture)} repositories)")),
            ]);
    }

    private static ChatSettingsWriteResult Invalid(string error) => new(ChatSettingsWriteOutcome.Invalid, null, error);
}
