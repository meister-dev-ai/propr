// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text;

namespace MeisterDev.ProPR.Application.Features.Chat.Definitions;

/// <summary>The rules for the content of a definition that need no other data.</summary>
public static class AiDefinitionRules
{
    /// <summary>The most characters of a name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The most characters of a description.</summary>
    public const int MaxDescriptionLength = 1024;

    /// <summary>The most characters of a text. The value bounds a single request; the context of the model is the bound in use.</summary>
    public const int MaxTextLength = 100_000;

    /// <summary>The most characters of the path of a file.</summary>
    public const int MaxFilePathLength = 256;

    /// <summary>The most bytes of one file of a skill in UTF-8.</summary>
    public const int MaxFileBytes = 1_000_000;

    /// <summary>The most bytes of all files of a skill in UTF-8.</summary>
    public const int MaxFilesBytes = 10_000_000;

    /// <summary>The name of the built-in agent, which runs when the user selects no agent.</summary>
    public const string GeneralAgentName = "General";

    /// <summary>The file that holds the text of a skill in the skill format, so no other file of a skill takes the name.</summary>
    private const string SkillFileName = "SKILL.md";

    /// <summary>Returns the checked content, or what the caller needs to correct.</summary>
    /// <param name="kind">The kind of the definition.</param>
    /// <param name="owner">Whether the tenant or the client owns it.</param>
    /// <param name="request">The content of the request.</param>
    public static (AiDefinitionContent? Content, string? Error) Check(
        AiDefinitionKind kind,
        AiDefinitionOwnerKind owner,
        AiDefinitionContentRequest? request)
    {
        if (request is null)
        {
            return (null, "content is required.");
        }

        var name = request.Name?.Trim() ?? string.Empty;
        var description = request.Description?.Trim() ?? string.Empty;
        var text = request.Text ?? string.Empty;
        var repositories = request.Repositories ?? [];
        var files = request.Files ?? [];
        var error = NameError(kind, name)
                    ?? DescriptionError(kind, description)
                    ?? TextError(kind, text)
                    ?? RepositoryError(kind, owner, repositories)
                    ?? AgentError(kind, request.Agent)
                    ?? FilesError(kind, files);
        return error is not null
            ? (null, error)
            : (new AiDefinitionContent(
                name,
                description,
                text,
                repositories,
                request.Agent is { } agent
                    ? new AiAgentSettings(
                        [.. agent.ToolGroups!.Distinct().Order()],
                        agent.SkillMode!.Value,
                        agent.SkillIds ?? [],
                        agent.ConfiguredModelId,
                        agent.ReasoningLevel)
                    : null,
                [.. files.OrderBy(file => file.Path, StringComparer.Ordinal)]), null);
    }

    private static string? NameError(AiDefinitionKind kind, string name)
    {
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
        {
            return $"name is one line with 1 to {MaxNameLength} characters.";
        }

        return kind == AiDefinitionKind.Agent && string.Equals(name, GeneralAgentName, StringComparison.OrdinalIgnoreCase)
            ? $"'{GeneralAgentName}' is the name of the built-in agent. Choose another name."
            : null;
    }

    private static string? DescriptionError(AiDefinitionKind kind, string description)
    {
        if (description.Length > MaxDescriptionLength || description.Contains('\0', StringComparison.Ordinal))
        {
            return $"description is a text with at most {MaxDescriptionLength} characters.";
        }

        return kind == AiDefinitionKind.Skill && description.Length == 0
            ? "A skill needs a description, because the model selects a skill by its description."
            : null;
    }

    private static string? TextError(AiDefinitionKind kind, string text)
    {
        if (text.Length > MaxTextLength || text.Contains('\0', StringComparison.Ordinal))
        {
            return $"text is a text with at most {MaxTextLength} characters.";
        }

        return kind != AiDefinitionKind.Agent && string.IsNullOrWhiteSpace(text) ? "text is required." : null;
    }

    private static string? RepositoryError(AiDefinitionKind kind, AiDefinitionOwnerKind owner, IReadOnlyList<ChatRepository> repositories)
    {
        if (repositories.Count == 0)
        {
            return null;
        }

        if (kind != AiDefinitionKind.Instruction || owner != AiDefinitionOwnerKind.Client)
        {
            return "Only an instruction of a client can be bound to repositories.";
        }

        return repositories.Any(repository =>
            string.IsNullOrEmpty(repository?.ProviderScopePath) || repository.ProviderProjectKey is null || string.IsNullOrEmpty(repository.RepositoryId))
            ? "A repository needs providerScopePath, providerProjectKey and repositoryId."
            : null;
    }

    private static string? AgentError(AiDefinitionKind kind, AiAgentSettingsRequest? agent)
    {
        if (kind != AiDefinitionKind.Agent)
        {
            return agent is null ? null : "Only an agent has agent settings.";
        }

        if (agent?.ToolGroups is null || agent.SkillMode is not { } skillMode)
        {
            return "An agent needs agent.toolGroups and agent.skillMode.";
        }

        if (!Enum.IsDefined(skillMode) || agent.ToolGroups.Any(group => !Enum.IsDefined(group)))
        {
            return "toolGroups lists pullRequests, repositories or proCursor, and skillMode is all or selected.";
        }

        if (skillMode == AiAgentSkillMode.All && agent.SkillIds is { Count: > 0 })
        {
            return "List skills only when skillMode is selected.";
        }

        if (agent.SkillIds is { } skills && skills.Distinct().Count() != skills.Count)
        {
            return "A skill is listed twice.";
        }

        return agent.ConfiguredModelId is null && !string.IsNullOrWhiteSpace(agent.ReasoningLevel)
            ? "A reasoning level needs a model."
            : null;
    }

    private static string? FilesError(AiDefinitionKind kind, IReadOnlyList<AiDefinitionFile> files)
    {
        if (files.Count == 0)
        {
            return null;
        }

        if (kind != AiDefinitionKind.Skill)
        {
            return "Only a skill has files.";
        }

        if (files.FirstOrDefault(file => !IsRelativePath(file?.Path)) is { } invalid)
        {
            return $"The file path '{invalid.Path}' is not valid. Use a relative path with forward slashes and at most {MaxFilePathLength} characters.";
        }

        if (files.Any(file => file is null))
        {
            return "A file entry is empty.";
        }

        if (files.Any(file => string.Equals(file.Path, SkillFileName, StringComparison.OrdinalIgnoreCase)))
        {
            return $"{SkillFileName} holds the text of the skill. Enter it as the text and not as a file.";
        }

        if (files.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } repeated)
        {
            return $"The file path '{repeated.Key}' is listed twice.";
        }

        if (files.FirstOrDefault(file => file.Text is null || file.Text.Contains('\0', StringComparison.Ordinal)) is { } binary)
        {
            return $"The file '{binary.Path}' holds no text. A skill can only have text files.";
        }

        var sizes = files.ToDictionary(file => file.Path, file => (long)Encoding.UTF8.GetByteCount(file.Text));
        return sizes.FirstOrDefault(size => size.Value > MaxFileBytes) is { Key: { } large }
            ? $"The file '{large}' is larger than {MaxFileBytes / 1_000_000} MB."
            : sizes.Values.Sum() > MaxFilesBytes
                ? $"The files of a skill are together larger than {MaxFilesBytes / 1_000_000} MB."
                : null;
    }

    private static bool IsRelativePath(string? path) =>
        path is { Length: > 0 and <= MaxFilePathLength }
        && !path.Any(character => char.IsControl(character) || character is '\\' or ':')
        && path.Split('/').All(segment => segment.Trim().Length > 0 && segment is not ("." or ".."));
}
