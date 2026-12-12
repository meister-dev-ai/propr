// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>One saved version of a definition.</summary>
/// <param name="Id">The definition.</param>
/// <param name="Version">The version.</param>
public sealed record AiDefinitionVersionReference(Guid Id, int Version);

/// <summary>A saved version of a definition without its files.</summary>
/// <param name="Reference">The definition and the version.</param>
/// <param name="Owner">Who owns the definition.</param>
/// <param name="Content">The content. Its list of files is empty, and its text is empty when the caller asked for no texts.</param>
/// <param name="FileCount">The number of files.</param>
public sealed record AiDefinitionVersion(
    AiDefinitionVersionReference Reference,
    AiDefinitionOwnerKind Owner,
    AiDefinitionContent Content,
    int FileCount);

/// <summary>The versions of the definitions that a turn uses.</summary>
/// <remarks>
///     ProPR selects them when the user sends the message and stores them with the turn. Another worker that continues the turn
///     therefore builds the same system prompt, also when an administrator saved a change in the meantime.
/// </remarks>
/// <param name="Agent">The agent that the user selected, or null for the built-in agent "General".</param>
/// <param name="Skill">The skill that the user selected for the message, or null.</param>
/// <param name="Instructions">The instructions of the tenant and of the client in their order.</param>
/// <param name="Skills">The skills that the model can load, in their order.</param>
public sealed record ChatTurnDefinitions(
    AiDefinitionVersionReference? Agent,
    AiDefinitionVersionReference? Skill,
    IReadOnlyList<AiDefinitionVersionReference> Instructions,
    IReadOnlyList<AiDefinitionVersionReference> Skills)
{
    /// <summary>Every version of the turn, each once.</summary>
    public IReadOnlyList<AiDefinitionVersionReference> All() =>
    [
        .. new[] { this.Agent, this.Skill }.OfType<AiDefinitionVersionReference>().Concat(this.Instructions).Concat(this.Skills).Distinct(),
    ];
}

/// <summary>The definitions for a message of the user, with the names that the conversation shows.</summary>
/// <param name="Definitions">The versions that the turn uses.</param>
/// <param name="AgentName">The name of the selected agent, or null.</param>
/// <param name="SkillName">The name of the selected skill, or null.</param>
/// <param name="AgentSettings">The settings of the selected agent, or null.</param>
public sealed record ChatDefinitionSelection(
    ChatTurnDefinitions Definitions,
    string? AgentName,
    string? SkillName,
    AiAgentSettings? AgentSettings);

/// <summary>An agent that a user can select.</summary>
/// <param name="Id">The agent.</param>
/// <param name="Owner">Who owns it.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">The description.</param>
/// <param name="ConfiguredModelId">The chat model that the panel preselects with the agent, or null.</param>
/// <param name="ReasoningLevel">The reasoning level that belongs to the preselected model, or null.</param>
/// <param name="SkillIds">The skills that the agent offers, or null when it offers every skill.</param>
public sealed record ChatAvailableAgent(
    Guid Id,
    AiDefinitionOwnerKind Owner,
    string Name,
    string Description,
    Guid? ConfiguredModelId,
    string? ReasoningLevel,
    IReadOnlyList<Guid>? SkillIds);

/// <summary>A skill that a user can select for a message, and that the model can load.</summary>
/// <param name="Id">The skill.</param>
/// <param name="Owner">Who owns it.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">The description.</param>
public sealed record ChatAvailableSkill(Guid Id, AiDefinitionOwnerKind Owner, string Name, string Description);

/// <summary>An instruction that applies to the chat in the client.</summary>
/// <param name="Id">The instruction.</param>
/// <param name="Owner">Who owns it.</param>
/// <param name="Name">The name.</param>
/// <param name="Repositories">The paths of the repositories to which the instruction is bound; empty when it applies everywhere.</param>
public sealed record ChatAvailableInstruction(Guid Id, AiDefinitionOwnerKind Owner, string Name, IReadOnlyList<string> Repositories);

/// <summary>The instructions, skills and agents that apply to the chat in a client.</summary>
/// <param name="Instructions">The instructions.</param>
/// <param name="Skills">The skills.</param>
/// <param name="Agents">The agents; empty without the licensed capability <c>ai-tasks</c>.</param>
public sealed record ChatAvailableDefinitions(
    IReadOnlyList<ChatAvailableInstruction> Instructions,
    IReadOnlyList<ChatAvailableSkill> Skills,
    IReadOnlyList<ChatAvailableAgent> Agents)
{
    /// <summary>No definitions, for a caller who cannot chat.</summary>
    public static ChatAvailableDefinitions None { get; } = new([], [], []);
}

/// <summary>An instruction that is bound to repositories within the chat scope.</summary>
/// <param name="Name">The name.</param>
/// <param name="Text">The text.</param>
/// <param name="Repositories">The paths of the repositories, as the tools name them.</param>
public sealed record ChatRepositoryInstruction(string Name, string Text, IReadOnlyList<string> Repositories);

/// <summary>An instruction in the system prompt of a turn.</summary>
/// <param name="Owner">Who owns it.</param>
/// <param name="Name">The name.</param>
/// <param name="Text">The text.</param>
/// <param name="Repositories">The repositories to which it is bound; empty when it applies everywhere.</param>
public sealed record ChatSetupInstruction(AiDefinitionOwnerKind Owner, string Name, string Text, IReadOnlyList<ChatRepository> Repositories);

/// <summary>The agent of a turn.</summary>
/// <param name="Name">The name.</param>
/// <param name="Text">The instructions of the agent, or an empty text.</param>
/// <param name="ToolGroups">The tool groups that the agent can use.</param>
public sealed record ChatSetupAgent(string Name, string Text, IReadOnlyList<ChatToolGroup> ToolGroups);

/// <summary>A skill that the model can load in a turn.</summary>
/// <param name="Reference">The version that the turn uses.</param>
/// <param name="Name">
///     The name by which the model loads the skill. When several skills share a name, the owner follows in parentheses.
/// </param>
/// <param name="Description">The description.</param>
/// <param name="HasFiles">Whether the skill has files.</param>
public sealed record ChatSetupSkill(AiDefinitionVersionReference Reference, string Name, string Description, bool HasFiles);

/// <summary>The skill that the user selected for the message of a turn.</summary>
/// <param name="Name">The name by which the model reads the files of the skill.</param>
/// <param name="Text">The text.</param>
/// <param name="FilePaths">The paths of its files.</param>
public sealed record ChatSetupSelectedSkill(string Name, string Text, IReadOnlyList<string> FilePaths);

/// <summary>What the definitions add to the run of a turn.</summary>
/// <param name="Instructions">The instructions in their order.</param>
/// <param name="Agent">The selected agent, or null for the built-in agent "General", which uses every tool and every skill.</param>
/// <param name="Skills">The skills that the model can load.</param>
/// <param name="SelectedSkill">The skill that the user selected for the message, or null.</param>
public sealed record ChatSetup(
    IReadOnlyList<ChatSetupInstruction> Instructions,
    ChatSetupAgent? Agent,
    IReadOnlyList<ChatSetupSkill> Skills,
    ChatSetupSelectedSkill? SelectedSkill)
{
    /// <summary>The setup without a definition.</summary>
    public static ChatSetup None { get; } = new([], null, [], null);

    /// <summary>Whether the turn can use a group of tools.</summary>
    /// <param name="group">The group.</param>
    public bool Allows(ChatToolGroup group) => this.Agent is null || this.Agent.ToolGroups.Contains(group);
}
