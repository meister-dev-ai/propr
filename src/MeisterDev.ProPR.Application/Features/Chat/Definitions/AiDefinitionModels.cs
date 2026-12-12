// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>The kinds of text that an administrator defines for the chat.</summary>
public enum AiDefinitionKind
{
    /// <summary>Rules that apply to every answer.</summary>
    Instruction = 0,

    /// <summary>A procedure for one kind of request, which the model loads when a request fits or the user selects.</summary>
    Skill = 1,

    /// <summary>A role with its own instructions, tool groups, skills and preferred model, which the user selects.</summary>
    Agent = 2,
}

/// <summary>Who owns a definition.</summary>
public enum AiDefinitionOwnerKind
{
    /// <summary>The tenant. The definition applies to every client of the tenant.</summary>
    Tenant = 0,

    /// <summary>The client. The definition applies to this client.</summary>
    Client = 1,

    /// <summary>ProPR. The definition comes with the installation, applies to every client, and nobody can change it.</summary>
    BuiltIn = 2,
}

/// <summary>The groups of read tools that an agent can use.</summary>
public enum ChatToolGroup
{
    /// <summary>The pull requests of the chat scope with their comments, diffs, commits and reviews.</summary>
    PullRequests = 0,

    /// <summary>The files of the repositories of the chat scope.</summary>
    Repositories = 1,

    /// <summary>The ProCursor sources of the chat scope.</summary>
    ProCursor = 2,

    /// <summary>The comments, replies and thread statuses that the chat prepares and the user posts.</summary>
    Comments = 3,
}

/// <summary>Which skills an agent offers to the model.</summary>
public enum AiAgentSkillMode
{
    /// <summary>The agent offers every skill that is available in the client.</summary>
    All = 0,

    /// <summary>The agent offers the listed skills.</summary>
    Selected = 1,
}

/// <summary>The tenant or the client whose definitions a request reads or changes.</summary>
/// <param name="TenantId">The tenant, or the tenant of the client.</param>
/// <param name="ClientId">The client, or null for the tenant.</param>
/// <param name="DisplayName">The name of the tenant or of the client, for the audit history.</param>
public sealed record AiDefinitionOwner(Guid TenantId, Guid? ClientId, string DisplayName)
{
    /// <summary>Whether the tenant or the client owns the definitions.</summary>
    public AiDefinitionOwnerKind Kind => this.ClientId is null ? AiDefinitionOwnerKind.Tenant : AiDefinitionOwnerKind.Client;
}

/// <summary>A text file of a skill.</summary>
/// <param name="Path">The relative path of the file with forward slashes, such as <c>checklists/migration.md</c>.</param>
/// <param name="Text">The text of the file.</param>
public sealed record AiDefinitionFile(string Path, string Text);

/// <summary>The settings of an agent.</summary>
/// <param name="ToolGroups">The tool groups that the agent can use; empty for an agent without tools.</param>
/// <param name="SkillMode">Whether the agent offers every skill or the listed ones.</param>
/// <param name="SkillIds">The listed skills; empty unless <paramref name="SkillMode" /> is <see cref="AiAgentSkillMode.Selected" />.</param>
/// <param name="ConfiguredModelId">The chat model that the panel preselects for the agent, or null.</param>
/// <param name="ReasoningLevel">The reasoning level that the panel preselects with the model, or null.</param>
public sealed record AiAgentSettings(
    IReadOnlyList<ChatToolGroup> ToolGroups,
    AiAgentSkillMode SkillMode,
    IReadOnlyList<Guid> SkillIds,
    Guid? ConfiguredModelId,
    string? ReasoningLevel);

/// <summary>The content of one version of a definition.</summary>
/// <param name="Name">The name.</param>
/// <param name="Description">The description. The model selects a skill by it.</param>
/// <param name="Text">The text that the model receives.</param>
/// <param name="Repositories">The repositories to which an instruction of a client is bound; empty when it applies everywhere.</param>
/// <param name="Agent">The settings of an agent, or null for the other kinds.</param>
/// <param name="Files">The text files of a skill, ordered by path.</param>
public sealed record AiDefinitionContent(
    string Name,
    string Description,
    string Text,
    IReadOnlyList<ChatRepository> Repositories,
    AiAgentSettings? Agent,
    IReadOnlyList<AiDefinitionFile> Files);

/// <summary>The settings of an agent in a request. A missing required field is refused and never read as a wider setting.</summary>
/// <param name="ToolGroups">The tool groups that the agent can use. Required; an empty list makes an agent without tools.</param>
/// <param name="SkillMode">Whether the agent offers every skill or the listed ones. Required.</param>
/// <param name="SkillIds">The listed skills; only with the skill mode <c>selected</c>.</param>
/// <param name="ConfiguredModelId">The chat model that the panel preselects, or null.</param>
/// <param name="ReasoningLevel">The reasoning level that the panel preselects, only together with a model.</param>
public sealed record AiAgentSettingsRequest(
    IReadOnlyList<ChatToolGroup>? ToolGroups,
    AiAgentSkillMode? SkillMode,
    IReadOnlyList<Guid>? SkillIds = null,
    Guid? ConfiguredModelId = null,
    string? ReasoningLevel = null);

/// <summary>The content of a definition in a request that creates or replaces it.</summary>
/// <param name="Name">The name. Required.</param>
/// <param name="Description">The description. Required for a skill.</param>
/// <param name="Text">The text. Required for an instruction and for a skill.</param>
/// <param name="Repositories">The repositories to which an instruction of a client is bound.</param>
/// <param name="Agent">The settings of an agent. Required for an agent and refused for the other kinds.</param>
/// <param name="Files">The text files of a skill.</param>
public sealed record AiDefinitionContentRequest(
    string? Name,
    string? Description = null,
    string? Text = null,
    IReadOnlyList<ChatRepository>? Repositories = null,
    AiAgentSettingsRequest? Agent = null,
    IReadOnlyList<AiDefinitionFile>? Files = null);

/// <summary>A definition in a list.</summary>
/// <param name="Id">The definition.</param>
/// <param name="Owner">Who owns it.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">The description.</param>
/// <param name="Enabled">Whether its owner enabled it. Always true for a built-in skill.</param>
/// <param name="Available">
///     False when a client administrator switched the built-in skill, or the skill or the agent of the tenant, off for the
///     client. True in every other case, also in the list of a tenant.
/// </param>
/// <param name="Version">The newest version.</param>
/// <param name="EstimatedTokens">The estimated tokens of the text.</param>
/// <param name="FileCount">The number of files of a skill.</param>
/// <param name="UpdatedAt">The time of the last change, or null for a built-in skill.</param>
/// <param name="UpdatedByUserId">The user of the last change, or null.</param>
public sealed record AiDefinitionSummary(
    Guid Id,
    AiDefinitionOwnerKind Owner,
    AiDefinitionKind Kind,
    string Name,
    string Description,
    bool Enabled,
    bool Available,
    int Version,
    int EstimatedTokens,
    int FileCount,
    DateTimeOffset? UpdatedAt,
    Guid? UpdatedByUserId);

/// <summary>The definitions of a tenant, or of a client together with those of its tenant, and the built-in skills.</summary>
/// <param name="Definitions">
///     The definitions by kind: those of the tenant first, then those of the client, then the built-in ones, each group in
///     its order.
/// </param>
public sealed record AiDefinitionList(IReadOnlyList<AiDefinitionSummary> Definitions);

/// <summary>A definition with the content of its newest version.</summary>
/// <param name="Definition">The facts of the definition that the list shows.</param>
/// <param name="Content">The content of the newest version.</param>
public sealed record AiDefinition(AiDefinitionSummary Definition, AiDefinitionContent Content);

/// <summary>A saved version of a definition in a list.</summary>
/// <param name="Version">The number of the version, counted from 1.</param>
/// <param name="Name">The name that the version gave the definition.</param>
/// <param name="EstimatedTokens">The estimated tokens of the text.</param>
/// <param name="SavedAt">When the version was saved.</param>
/// <param name="SavedByUserId">The user who saved it, or null.</param>
/// <param name="SavedByName">The name of that user, or null when the account does not exist any more.</param>
public sealed record AiDefinitionVersionSummary(
    int Version,
    string Name,
    int EstimatedTokens,
    DateTimeOffset SavedAt,
    Guid? SavedByUserId,
    string? SavedByName);

/// <summary>The saved versions of a definition.</summary>
/// <param name="Versions">The versions, the newest first.</param>
public sealed record AiDefinitionVersionList(IReadOnlyList<AiDefinitionVersionSummary> Versions);

/// <summary>The outcome of a change of a definition.</summary>
public enum AiDefinitionWriteOutcome
{
    /// <summary>ProPR stored the change.</summary>
    Saved = 0,

    /// <summary>The definition does not exist, or it belongs to another tenant or client.</summary>
    NotFound = 1,

    /// <summary>The definition belongs to the tenant of the client or to ProPR, so the caller cannot change it here.</summary>
    ReadOnly = 2,

    /// <summary>The content breaks a rule.</summary>
    Invalid = 3,

    /// <summary>Another definition of the same owner and kind has the name.</summary>
    NameTaken = 4,

    /// <summary>The definitions changed after the caller read them.</summary>
    Changed = 5,
}

/// <summary>The result of a change of a definition.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Definition">The definition after the change, when ProPR stored it.</param>
/// <param name="Error">What the caller needs to know or correct, when ProPR stored nothing.</param>
public sealed record AiDefinitionWriteResult(AiDefinitionWriteOutcome Outcome, AiDefinition? Definition = null, string? Error = null);

/// <summary>The result of a change of the order or of the availability.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="List">The definitions after the change, when ProPR stored it.</param>
/// <param name="Error">What the caller needs to know or correct, when ProPR stored nothing.</param>
public sealed record AiDefinitionListResult(AiDefinitionWriteOutcome Outcome, AiDefinitionList? List = null, string? Error = null);
