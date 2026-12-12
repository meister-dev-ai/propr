// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>
///     Reads and changes the instructions, skills and agents of the tenants and clients. The caller checks the role and the
///     licensed capabilities.
/// </summary>
/// <remarks>
///     A repository, a skill or a model that a definition names can disappear after the definition was saved. Such an entry
///     has no effect in a turn. A replacement may keep an entry that the newest version already contains, so an
///     administrator can correct a text without removing the entry first. A new entry must exist. The skills of
///     <see cref="BuiltInSkills" /> appear in every list and can be read and, in a client, switched off.
/// </remarks>
public sealed class AiDefinitionService(
    IAiDefinitionStore store,
    IChatSettingsStore settings,
    IAiConnectionRepository connections,
    IChatTokenEstimator estimator)
{
    private const string ChangedMessage = "Another administrator changed this definition in the meantime. Load it again and repeat the change.";

    private const string OrderChangedMessage =
        "The list does not contain exactly the stored definitions of this kind. Load the list again and repeat the change.";

    private const string OwnedByTenantMessage = "This definition belongs to the tenant. A tenant administrator changes it.";

    private const string BuiltInMessage = "This skill comes with ProPR and cannot be changed or deleted.";

    /// <summary>Returns the tenant as an owner of definitions, or null when it does not exist.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<AiDefinitionOwner?> FindTenantAsync(Guid tenantId, CancellationToken ct = default) => store.FindTenantAsync(tenantId, ct);

    /// <summary>Returns the client as an owner of definitions, or null when it does not exist.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<AiDefinitionOwner?> FindClientAsync(Guid clientId, CancellationToken ct = default) => store.FindClientAsync(clientId, ct);

    /// <summary>Returns the definitions of a tenant, or those of a client together with those of its tenant, and the built-in skills.</summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionList> ListAsync(AiDefinitionOwner owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var stored = await store.ListAsync(owner, ct).ConfigureAwait(false);
        return new AiDefinitionList([.. stored.Concat(await this.BuiltInAsync(owner, ct).ConfigureAwait(false)).OrderBy(definition => definition.Kind)]);
    }

    /// <summary>Returns a definition that the owner holds or, for a client, that its tenant holds, a built-in skill, or null.</summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinition?> FindAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return BuiltInSkills.Find(definitionId) is { } content
            ? new AiDefinition((await this.BuiltInAsync(owner, ct).ConfigureAwait(false)).First(skill => skill.Id == definitionId), content)
            : await store.FindAsync(owner, definitionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Returns the saved versions of a definition, or null when the owner can read no such definition or the definition is
    ///     built in and has no saved versions.
    /// </summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionVersionList?> ListVersionsAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct = default) =>
        await store.FindAsync(owner, definitionId, ct).ConfigureAwait(false) is null
            ? null
            : new AiDefinitionVersionList(await store.ListVersionsAsync(definitionId, ct).ConfigureAwait(false));

    /// <summary>Returns the content of a saved version, or null when the definition or the version does not exist.</summary>
    /// <param name="owner">The tenant or the client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="version">The number of the version.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionContent?> FindVersionAsync(
        AiDefinitionOwner owner,
        Guid definitionId,
        int version,
        CancellationToken ct = default) =>
        await store.FindAsync(owner, definitionId, ct).ConfigureAwait(false) is null
            ? null
            : await store.FindVersionAsync(definitionId, version, ct).ConfigureAwait(false);

    /// <summary>Creates a definition as the last of its kind.</summary>
    /// <param name="owner">The tenant or the client that owns it.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="enabled">Whether the definition is in use, or null for a definition in use.</param>
    /// <param name="request">The content.</param>
    /// <param name="actorUserId">The user who creates it, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionWriteResult> CreateAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        bool? enabled,
        AiDefinitionContentRequest? request,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var (content, error) = await this.CheckAsync(owner, kind, request, null, ct).ConfigureAwait(false);
        if (content is null)
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Invalid, null, error);
        }

        var (outcome, definitionId) = await store.CreateAsync(this.Write(owner, kind, enabled, content, actorUserId), ct).ConfigureAwait(false);
        return await this.ResultAsync(owner, kind, content.Name, outcome, definitionId, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces a definition. A changed content becomes a new version, and earlier versions stay as they are.</summary>
    /// <param name="owner">The tenant or the client that owns it.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="baseVersion">The version that the caller read.</param>
    /// <param name="enabled">Whether the definition is in use, or null to keep the stored value.</param>
    /// <param name="request">The content.</param>
    /// <param name="actorUserId">The user who replaces it, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionWriteResult> ReplaceAsync(
        AiDefinitionOwner owner,
        Guid definitionId,
        int baseVersion,
        bool? enabled,
        AiDefinitionContentRequest? request,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (await this.FindAsync(owner, definitionId, ct).ConfigureAwait(false) is not { } stored)
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.NotFound);
        }

        if (stored.Definition.Owner != owner.Kind)
        {
            return ReadOnly(stored.Definition);
        }

        // The content is checked against the version that the caller read, so a newer version is reported before the content.
        if (stored.Definition.Version != baseVersion)
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Changed, null, ChangedMessage);
        }

        var kind = stored.Definition.Kind;
        var (content, error) = await this.CheckAsync(owner, kind, request, stored.Content, ct).ConfigureAwait(false);
        if (content is null)
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Invalid, null, error);
        }

        var outcome = await store.ReplaceAsync(definitionId, baseVersion, this.Write(owner, kind, enabled, content, actorUserId), ct).ConfigureAwait(false);
        return await this.ResultAsync(owner, kind, content.Name, outcome, definitionId, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a definition with its versions.</summary>
    /// <param name="owner">The tenant or the client that owns it.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="actorUserId">The user who deletes it, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionWriteResult> DeleteAsync(
        AiDefinitionOwner owner,
        Guid definitionId,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (await store.DeleteAsync(owner, definitionId, actorUserId, ct).ConfigureAwait(false))
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Saved);
        }

        return await this.FindAsync(owner, definitionId, ct).ConfigureAwait(false) is { } kept
            ? ReadOnly(kept.Definition)
            : new AiDefinitionWriteResult(AiDefinitionWriteOutcome.NotFound);
    }

    /// <summary>Sets the order of the definitions of one kind that the owner holds.</summary>
    /// <param name="owner">The tenant or the client that owns them.</param>
    /// <param name="kind">The kind.</param>
    /// <param name="definitionIds">Every definition of the kind that the owner holds, in the new order.</param>
    /// <param name="actorUserId">The user who changes the order, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionListResult> SetOrderAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        IReadOnlyList<Guid> definitionIds,
        Guid? actorUserId,
        CancellationToken ct = default) =>
        await store.SetOrderAsync(owner, kind, definitionIds, actorUserId, ct).ConfigureAwait(false)
            ? new AiDefinitionListResult(AiDefinitionWriteOutcome.Saved, await this.ListAsync(owner, ct).ConfigureAwait(false))
            : new AiDefinitionListResult(AiDefinitionWriteOutcome.Changed, null, OrderChangedMessage);

    /// <summary>Switches a built-in skill, or a skill or an agent of the tenant, on or off for a client.</summary>
    /// <param name="client">The client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="available">Whether the client can use it.</param>
    /// <param name="actorUserId">The user who changes the availability, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinitionWriteResult> SetAvailabilityAsync(
        AiDefinitionOwner client,
        Guid definitionId,
        bool available,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        if (await this.FindAsync(client, definitionId, ct).ConfigureAwait(false) is not { Definition: var definition })
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.NotFound);
        }

        if (definition.Owner == AiDefinitionOwnerKind.Client || definition.Kind == AiDefinitionKind.Instruction)
        {
            return new AiDefinitionWriteResult(
                AiDefinitionWriteOutcome.Invalid,
                null,
                definition.Owner == AiDefinitionOwnerKind.Tenant
                    ? "The instructions of the tenant apply to every client and cannot be switched off."
                    : "This definition belongs to the client. Disable it instead.");
        }

        if (!await store.SetAvailabilityAsync(client, definition, available, actorUserId, ct).ConfigureAwait(false))
        {
            return new AiDefinitionWriteResult(AiDefinitionWriteOutcome.NotFound);
        }

        return await this.ResultAsync(client, definition.Kind, definition.Name, AiDefinitionWriteOutcome.Saved, definitionId, ct).ConfigureAwait(false);
    }

    private AiDefinitionWrite Write(AiDefinitionOwner owner, AiDefinitionKind kind, bool? enabled, AiDefinitionContent content, Guid? actorUserId) =>
        new(owner, kind, enabled, content, estimator.EstimateTokens(null, content.Text), actorUserId);

    private async Task<AiDefinitionWriteResult> ResultAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        string name,
        AiDefinitionWriteOutcome outcome,
        Guid? definitionId,
        CancellationToken ct)
    {
        switch (outcome)
        {
            case AiDefinitionWriteOutcome.Saved:
                // Another administrator can delete the definition right after the change.
                return await this.FindAsync(owner, definitionId!.Value, ct).ConfigureAwait(false) is { } saved
                    ? new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Saved, saved)
                    : new AiDefinitionWriteResult(AiDefinitionWriteOutcome.NotFound);
            case AiDefinitionWriteOutcome.NameTaken:
                return new AiDefinitionWriteResult(outcome, null, $"The name '{name}' is already in use by another {Label(kind)} of the {Label(owner.Kind)}.");
            case AiDefinitionWriteOutcome.Changed:
                return new AiDefinitionWriteResult(outcome, null, ChangedMessage);
            default:
                return new AiDefinitionWriteResult(outcome);
        }
    }

    private async Task<(AiDefinitionContent? Content, string? Error)> CheckAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        AiDefinitionContentRequest? request,
        AiDefinitionContent? stored,
        CancellationToken ct)
    {
        var (content, error) = AiDefinitionRules.Check(kind, owner.Kind, request);
        if (content is null)
        {
            return (null, error);
        }

        if (content.Repositories.Count > 0)
        {
            var (repositories, repositoryError) = await this.CheckRepositoriesAsync(
                    owner.ClientId!.Value,
                    content.Repositories,
                    stored?.Repositories ?? [],
                    ct)
                .ConfigureAwait(false);
            return repositoryError is null ? (content with { Repositories = repositories }, null) : (null, repositoryError);
        }

        if (content.Agent is { } agent)
        {
            var normalized = agent with { ReasoningLevel = ReasoningLevelSelection.Normalize(agent.ReasoningLevel) };
            var agentError = await this.SkillErrorAsync(owner, normalized, stored?.Agent, ct).ConfigureAwait(false)
                             ?? await this.ModelErrorAsync(owner, normalized, stored?.Agent, ct).ConfigureAwait(false);
            return agentError is null ? (content with { Agent = normalized }, null) : (null, agentError);
        }

        return (content, null);
    }

    // The display path comes from the pull request index, or from the stored entry when the index lists the repository no
    // longer.
    private async Task<(IReadOnlyList<ChatRepository> Repositories, string? Error)> CheckRepositoriesAsync(
        Guid clientId,
        IReadOnlyList<ChatRepository> listed,
        IReadOnlyList<ChatRepository> stored,
        CancellationToken ct)
    {
        var candidates = await settings.ListScopeCandidatesAsync(clientId, ct).ConfigureAwait(false);
        var known = candidates.SelectMany(candidate => candidate.Repositories).Concat(stored).ToList();
        var repositories = new List<ChatRepository>();
        foreach (var repository in listed)
        {
            if (known.FirstOrDefault(candidate => ChatScopeResolution.SameRepository(candidate, repository)) is not { } match)
            {
                return ([], $"The pull request index of the client lists no repository {repository.RepositoryId}.");
            }

            if (repositories.Any(added => ChatScopeResolution.SameRepository(added, match)))
            {
                return ([], $"The repository '{match.DisplayPath}' is listed twice.");
            }

            repositories.Add(match);
        }

        return (repositories, null);
    }

    private async Task<string?> SkillErrorAsync(AiDefinitionOwner owner, AiAgentSettings agent, AiAgentSettings? stored, CancellationToken ct)
    {
        var added = agent.SkillIds.Except(stored?.SkillIds ?? []).ToList();
        if (added.Count == 0)
        {
            return null;
        }

        var definitions = await this.ListAsync(owner, ct).ConfigureAwait(false);
        var skills = definitions.Definitions.Where(definition => definition.Kind == AiDefinitionKind.Skill).Select(definition => definition.Id).ToHashSet();
        var missing = added.Where(skill => !skills.Contains(skill)).ToList();
        return missing.Count == 0 ? null : $"The skill {missing[0]} does not exist.";
    }

    // The model is a preselection, so its connection may be unavailable at the moment. The chat settings of the client
    // decide for each message whether the model can be used.
    private async Task<string?> ModelErrorAsync(AiDefinitionOwner owner, AiAgentSettings agent, AiAgentSettings? stored, CancellationToken ct)
    {
        if (agent.ConfiguredModelId is not { } modelId
            || (modelId == stored?.ConfiguredModelId && agent.ReasoningLevel == stored.ReasoningLevel))
        {
            return null;
        }

        IEnumerable<AiConnectionDto> reachable = await connections.GetByTenantAsync(owner.TenantId, ct).ConfigureAwait(false);
        if (owner.ClientId is { } clientId)
        {
            reachable = reachable.Concat(await connections.GetByClientAsync(clientId, ct).ConfigureAwait(false));
        }

        var model = reachable.SelectMany(connection => connection.ConfiguredModels).FirstOrDefault(candidate => candidate.Id == modelId);
        if (model is null)
        {
            return owner.Kind == AiDefinitionOwnerKind.Tenant
                ? $"The model {modelId} is no model of an AI connection of this tenant."
                : $"The model {modelId} is no model of an AI connection of this client or its tenant.";
        }

        if (!model.SupportsChat || !model.SupportsToolUse)
        {
            return $"The model '{model.DisplayName}' cannot be a chat model, because it does not support chat or tool calls.";
        }

        return ChatModelRules.ReasoningLevelRefusal(agent.ReasoningLevel, model);
    }

    private static AiDefinitionWriteResult ReadOnly(AiDefinitionSummary definition) =>
        new(
            AiDefinitionWriteOutcome.ReadOnly,
            null,
            definition.Owner == AiDefinitionOwnerKind.BuiltIn ? BuiltInMessage : OwnedByTenantMessage);

    private async Task<IReadOnlyList<AiDefinitionSummary>> BuiltInAsync(AiDefinitionOwner owner, CancellationToken ct) =>
    [
        .. BuiltInSkills.Summaries(
            owner.ClientId is { } clientId ? await store.ListExcludedAsync(clientId, ct).ConfigureAwait(false) : new HashSet<Guid>(),
            text => estimator.EstimateTokens(null, text)),
    ];

    private static string Label(AiDefinitionOwnerKind owner) => owner == AiDefinitionOwnerKind.Tenant ? "tenant" : "client";

    private static string Label(AiDefinitionKind kind) => kind switch
    {
        AiDefinitionKind.Instruction => "instruction",
        AiDefinitionKind.Skill => "skill",
        _ => "agent",
    };
}
