// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>Selects the instructions, skills and agents that apply to the chat in a client, and reads them for a turn.</summary>
/// <remarks>
///     A definition applies when its owner enabled it and the client did not switch it off. Agents need the licensed capability
///     <c>ai-tasks</c>. A turn uses the versions that were the newest when the user sent the message. When the version of an
///     instruction or of an offered skill is deleted before the turn runs, the turn runs without it. When the selected agent or
///     the selected skill is gone, the turn fails, because without the agent the model could use more tools than the user
///     chose.
/// </remarks>
public sealed class ChatDefinitionCatalog(IAiDefinitionStore store, ILicensingCapabilityService licensing)
{
    /// <summary>Returns the definitions that apply in the client.</summary>
    /// <param name="client">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatAvailableDefinitions> ListAsync(ChatClientContext client, CancellationToken ct = default)
    {
        var applied = await this.AppliedAsync(client, ct).ConfigureAwait(false);
        var versions = await store.ReadVersionsAsync([.. applied.Where(definition => definition.Kind != AiDefinitionKind.Skill).Select(Reference)], false, ct)
            .ConfigureAwait(false);
        var contents = versions.ToDictionary(version => version.Reference.Id, version => version.Content);
        return new ChatAvailableDefinitions(
            [
                .. applied.Where(definition => definition.Kind == AiDefinitionKind.Instruction).Select(definition => new ChatAvailableInstruction(
                    definition.Id,
                    definition.Owner,
                    definition.Name,
                    [.. contents.GetValueOrDefault(definition.Id)?.Repositories.Select(repository => repository.DisplayPath) ?? []])),
            ],
            [
                .. applied.Where(definition => definition.Kind == AiDefinitionKind.Skill)
                    .Select(skill => new ChatAvailableSkill(skill.Id, skill.Owner, skill.Name, skill.Description)),
            ],
            [
                .. from agent in applied
                where agent.Kind == AiDefinitionKind.Agent
                let settings = contents.GetValueOrDefault(agent.Id)?.Agent
                where settings is not null
                select new ChatAvailableAgent(
                    agent.Id,
                    agent.Owner,
                    agent.Name,
                    agent.Description,
                    settings.ConfiguredModelId,
                    settings.ReasoningLevel,
                    settings.SkillMode == AiAgentSkillMode.All ? null : settings.SkillIds),
            ]);
    }

    /// <summary>Returns a definition with its content when it applies in the client, or null.</summary>
    /// <param name="client">The client.</param>
    /// <param name="definitionId">The definition.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AiDefinition?> FindAsync(ChatClientContext client, Guid definitionId, CancellationToken ct = default)
    {
        var applied = await this.AppliedAsync(client, ct).ConfigureAwait(false);
        if (applied.FirstOrDefault(definition => definition.Id == definitionId) is not { } found)
        {
            return null;
        }

        var content = BuiltInSkills.Find(found.Id) ?? await store.FindVersionAsync(found.Id, found.Version, ct).ConfigureAwait(false);
        return content is null ? null : new AiDefinition(found, content);
    }

    /// <summary>Returns the versions that the turn of a new message uses, or the refusal.</summary>
    /// <param name="client">The client.</param>
    /// <param name="agentId">The agent that the user selected, or null for "General".</param>
    /// <param name="skillId">The skill that the user selected for the message, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<(ChatDefinitionSelection? Selection, ChatRefusal? Refusal)> SelectAsync(
        ChatClientContext client,
        Guid? agentId,
        Guid? skillId,
        CancellationToken ct = default)
    {
        var applied = await this.AppliedAsync(client, ct).ConfigureAwait(false);
        var skills = applied.Where(definition => definition.Kind == AiDefinitionKind.Skill).ToList();
        AiDefinitionSummary? agent = null;
        AiAgentSettings? settings = null;
        if (agentId is { } wantedAgent)
        {
            agent = applied.FirstOrDefault(definition => definition.Kind == AiDefinitionKind.Agent && definition.Id == wantedAgent);
            settings = agent is null
                ? null
                : (await store.ReadVersionsAsync([Reference(agent)], false, ct).ConfigureAwait(false)).FirstOrDefault()?.Content.Agent;
            if (settings is null)
            {
                return (null, AgentNotAvailable);
            }

            if (settings.SkillMode == AiAgentSkillMode.Selected)
            {
                skills.RemoveAll(skill => !settings.SkillIds.Contains(skill.Id));
            }
        }

        AiDefinitionSummary? selected = null;
        if (skillId is { } wantedSkill)
        {
            selected = skills.FirstOrDefault(skill => skill.Id == wantedSkill);
            if (selected is null)
            {
                return (null, SkillNotAvailable);
            }
        }

        var definitions = new ChatTurnDefinitions(
            agent is null ? null : Reference(agent),
            selected is null ? null : Reference(selected),
            [.. applied.Where(definition => definition.Kind == AiDefinitionKind.Instruction).Select(Reference)],
            [.. skills.Select(Reference)]);
        return (new ChatDefinitionSelection(definitions, agent?.Name, selected?.Name, settings), null);
    }

    /// <summary>Reads the stored versions of a turn, or returns the refusal when the selected agent or skill is not available any more.</summary>
    /// <param name="definitions">The versions, or null for a turn that was queued before ProPR stored them.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<(ChatSetup? Setup, ChatRefusal? Refusal)> ReadAsync(ChatTurnDefinitions? definitions, CancellationToken ct = default)
    {
        if (definitions is null)
        {
            return (ChatSetup.None, null);
        }

        List<AiDefinitionVersionReference> withText = [.. definitions.Instructions];
        if (definitions.Agent is { } agentReference)
        {
            if (!await this.AllowsAgentsAsync(ct).ConfigureAwait(false))
            {
                return (null, AgentNotAvailable);
            }

            withText.Add(agentReference);
        }

        var texts = (await store.ReadVersionsAsync(withText, true, ct).ConfigureAwait(false)).ToDictionary(version => version.Reference);
        ChatSetupAgent? agent = null;
        if (definitions.Agent is { } selectedAgent)
        {
            if (texts.GetValueOrDefault(selectedAgent)?.Content is not { Agent: { } settings } content)
            {
                return (null, AgentNotAvailable);
            }

            agent = new ChatSetupAgent(content.Name, content.Text, settings.ToolGroups);
        }

        var skills = await this.ReadSkillListAsync(definitions.Skills, ct).ConfigureAwait(false);
        ChatSetupSelectedSkill? selectedSkill = null;
        if (definitions.Skill is { } skillReference)
        {
            if (await this.ReadSkillAsync(skillReference, ct).ConfigureAwait(false) is not { } skill)
            {
                return (null, SkillNotAvailable);
            }

            selectedSkill = skill with { Name = skills.FirstOrDefault(listed => listed.Reference == skillReference)?.Name ?? skill.Name };
        }

        return (new ChatSetup(
            [
                .. definitions.Instructions.Select(reference => texts.GetValueOrDefault(reference)).OfType<AiDefinitionVersion>()
                    .Select(version => new ChatSetupInstruction(version.Owner, version.Content.Name, version.Content.Text, version.Content.Repositories)),
            ],
            agent,
            skills,
            selectedSkill), null);
    }

    /// <summary>Reads the text of a skill and the paths of its files, or returns null when the version is deleted.</summary>
    /// <param name="skill">The version of the skill.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatSetupSelectedSkill?> ReadSkillAsync(AiDefinitionVersionReference skill, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (BuiltInSkills.Find(skill.Id) is { } builtIn)
        {
            return new ChatSetupSelectedSkill(builtIn.Name, builtIn.Text, []);
        }

        return (await store.ReadVersionsAsync([skill], true, ct).ConfigureAwait(false)).FirstOrDefault() is { } version
            ? new ChatSetupSelectedSkill(
                version.Content.Name,
                version.Content.Text,
                version.FileCount == 0 ? [] : await store.ListFilePathsAsync(skill, ct).ConfigureAwait(false))
            : null;
    }

    /// <summary>Reads the text of a file of a skill, or returns null when the skill has no such file.</summary>
    /// <param name="skill">The version of the skill.</param>
    /// <param name="path">The path of the file.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<string?> ReadSkillFileAsync(AiDefinitionVersionReference skill, string path, CancellationToken ct = default) =>
        store.ReadFileAsync(skill, path, ct);

    private static ChatRefusal AgentNotAvailable { get; } =
        new(ChatRefusalKind.Conflict, ChatCodes.AgentNotAvailable, ChatCodes.AgentNotAvailableMessage);

    private static ChatRefusal SkillNotAvailable { get; } =
        new(ChatRefusalKind.Conflict, ChatCodes.SkillNotAvailable, ChatCodes.SkillNotAvailableMessage);

    private static AiDefinitionVersionReference Reference(AiDefinitionSummary definition) => new(definition.Id, definition.Version);

    // The model loads a skill by its name, so skills of different owners with the same name get the owner behind the name.
    private async Task<IReadOnlyList<ChatSetupSkill>> ReadSkillListAsync(IReadOnlyList<AiDefinitionVersionReference> references, CancellationToken ct)
    {
        var stored = (await store.ReadVersionsAsync([.. references.Where(reference => BuiltInSkills.Find(reference.Id) is null)], false, ct)
            .ConfigureAwait(false)).ToDictionary(version => version.Reference);
        var skills = references
            .Select(reference => BuiltInSkills.Find(reference.Id) is { } builtIn
                ? new AiDefinitionVersion(reference, AiDefinitionOwnerKind.BuiltIn, builtIn, 0)
                : stored.GetValueOrDefault(reference))
            .OfType<AiDefinitionVersion>()
            .ToList();
        var repeated = skills.GroupBy(skill => skill.Content.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Another skill can already have the name that the owner makes of a repeated one, so a number keeps the names apart.
        var taken = skills.Select(skill => skill.Content.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. skills.Select(skill => new ChatSetupSkill(
                skill.Reference,
                repeated.Contains(skill.Content.Name) ? UniqueName(skill) : skill.Content.Name,
                skill.Content.Description,
                skill.FileCount > 0)),
        ];

        string UniqueName(AiDefinitionVersion skill) =>
            Enumerable.Range(1, skills.Count + 1)
                .Select(number => $"{skill.Content.Name} ({OwnerName(skill.Owner)}{(number == 1 ? string.Empty : $" {number}")})")
                .First(taken.Add);
    }

    private static string OwnerName(AiDefinitionOwnerKind owner) => owner switch
    {
        AiDefinitionOwnerKind.Tenant => "tenant",
        AiDefinitionOwnerKind.Client => "client",
        _ => "ProPR",
    };

    private async Task<IReadOnlyList<AiDefinitionSummary>> AppliedAsync(ChatClientContext client, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        var owner = new AiDefinitionOwner(client.TenantId, client.ClientId, client.ClientDisplayName);
        var stored = await store.ListAsync(owner, ct).ConfigureAwait(false);
        var excluded = await store.ListExcludedAsync(client.ClientId, ct).ConfigureAwait(false);
        var agents = stored.Any(definition => definition.Kind == AiDefinitionKind.Agent) && await this.AllowsAgentsAsync(ct).ConfigureAwait(false);
        return
        [
            .. stored.Concat(BuiltInSkills.Summaries(excluded, _ => 0))
                .Where(definition => definition is { Enabled: true, Available: true } && (agents || definition.Kind != AiDefinitionKind.Agent)),
        ];
    }

    /// <summary>
    ///     Whether the license lets the chat prepare comments. The chat needs the capability for tasks, and the user needs the
    ///     capability for pull request actions to post them.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> AllowsCommentsAsync(CancellationToken ct = default) =>
        await this.AllowsAgentsAsync(ct).ConfigureAwait(false) &&
        await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.PullRequestActions, ct).ConfigureAwait(false) is null;

    private async Task<bool> AllowsAgentsAsync(CancellationToken ct) =>
        await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.AiTasks, ct).ConfigureAwait(false) is null;
}
