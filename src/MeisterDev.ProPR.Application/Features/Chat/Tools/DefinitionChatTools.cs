// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools of a run that return the texts of the administrators: the skills and the instructions for single repositories.</summary>
/// <remarks>
///     The tools return the versions that the turn stored, and only of the skills and instructions that the system prompt lists.
///     An agent without a tool group keeps these tools, because they read no data of a repository or a pull request. ProPR
///     runs nothing that a skill contains.
/// </remarks>
public sealed class DefinitionChatTools(
    ChatDefinitionCatalog catalog,
    ChatReadScope scope,
    IReadOnlyList<ChatSetupSkill> skills,
    IReadOnlyList<ChatRepositoryInstruction> instructions,
    int maxResultCharacters)
{
    /// <summary>The name of the tool that loads a skill.</summary>
    public const string UseSkill = "use_skill";

    /// <summary>The name of the tool that reads a file of a skill.</summary>
    public const string ReadSkillFile = "read_skill_file";

    /// <summary>The name of the tool that returns the instructions for a repository.</summary>
    public const string GetRepositoryInstructions = "get_repository_instructions";

    private const string StartLineDescription = "The first line to read, from 1. The default is 1.";

    /// <summary>Returns the tools that have something to read.</summary>
    public IReadOnlyList<ChatTool> Create()
    {
        var tools = new List<ChatTool>();
        if (skills.Count > 0)
        {
            tools.Add(
                new ChatTool(
                    AIFunctionFactory.Create(
                        this.UseSkillAsync, DescribedAs(UseSkill, "Loads the procedure of a skill from the list of skills, with the paths of its files.")),
                    arguments => $"Loading the skill {Shown(arguments, "name")}"));
        }

        if (skills.Any(skill => skill.HasFiles))
        {
            tools.Add(
                new ChatTool(
                    AIFunctionFactory.Create(this.ReadSkillFileAsync, DescribedAs(ReadSkillFile, "Reads a file of a skill.")),
                    arguments => $"Reading {Shown(arguments, "path")} of the skill {Shown(arguments, "skill")}"));
        }

        if (instructions.Count > 0)
        {
            tools.Add(
                new ChatTool(
                    AIFunctionFactory.Create(
                        this.ReadRepositoryInstructionsAsync,
                        DescribedAs(GetRepositoryInstructions, "Returns the instructions of the administrators that apply to one repository.")),
                    arguments => $"Reading the instructions for {Shown(arguments, "repository")}"));
        }

        return tools;
    }

    private Task<ChatToolAnswer> UseSkillAsync(
        [Description("The name of the skill as the list of skills shows it.")] string name,
        [Description(StartLineDescription)] int? startLine = null,
        CancellationToken ct = default) =>
        GuardAsync(
            UseSkill,
            async () =>
            {
                if (this.Find(name) is not { } listed)
                {
                    return this.UnknownSkill(name);
                }

                if (await catalog.ReadSkillAsync(listed.Reference, ct).ConfigureAwait(false) is not { } skill)
                {
                    return Deleted(listed);
                }

                // The paths are lines of the text, so a long list comes in parts as well.
                var text = skill.FilePaths.Count == 0
                    ? skill.Text
                    : $"{skill.Text}\n\nFiles of the skill, which {ReadSkillFile} returns:\n{string.Join('\n', skill.FilePaths)}";
                return this.Part(text, startLine, $"Skill {listed.Name}", UseSkill);
            });

    private Task<ChatToolAnswer> ReadSkillFileAsync(
        [Description("The name of the skill as the list of skills shows it.")] string skill,
        [Description("The path of the file as use_skill lists it.")]
        string path,
        [Description(StartLineDescription)] int? startLine = null,
        CancellationToken ct = default) =>
        GuardAsync(
            ReadSkillFile,
            async () =>
            {
                if (this.Find(skill) is not { } listed)
                {
                    return this.UnknownSkill(skill);
                }

                var wanted = path.Trim();
                var text = await catalog.ReadSkillFileAsync(listed.Reference, wanted, ct).ConfigureAwait(false);
                return text is null
                    ? ChatToolAnswer.Failed(
                        $"The skill {listed.Name} has no file {Cut(wanted, MaxEchoedCharacters)}. Call {UseSkill} to see the paths of its files.")
                    : this.Part(text, startLine, $"File {wanted} of the skill {listed.Name}", ReadSkillFile);
            });

    private Task<ChatToolAnswer> ReadRepositoryInstructionsAsync(
        [Description(RepositoryDescription)] string repository,
        [Description(StartLineDescription)] int? startLine = null) =>
        GuardAsync(
            GetRepositoryInstructions,
            () =>
            {
                if (scope.Resolve(repository, out var refusal) is not { } resolved)
                {
                    return Task.FromResult(refusal!);
                }

                var bound = instructions.Where(instruction => instruction.Repositories.Contains(resolved.Path, StringComparer.OrdinalIgnoreCase)).ToList();
                return Task.FromResult(
                    bound.Count == 0
                        ? ChatToolAnswer.Ok($"No instruction is bound to {resolved.Path}.", $"No instructions for {resolved.Path}")
                        : this.Part(
                            string.Join("\n\n", bound.Select(instruction => $"## {instruction.Name}\n{instruction.Text}")),
                            startLine,
                            $"Instructions for {resolved.Path}",
                            GetRepositoryInstructions));
            });

    // A text that fits into the result comes whole. A longer one comes in parts, and the title names the next line.
    private ChatToolAnswer Part(string text, int? startLine, string title, string tool)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (title.Length + 2 + lines.Sum(line => line.Length + 1) > maxResultCharacters)
        {
            // A line that is longer than half a result becomes several lines, so that no text of an administrator is lost.
            lines = [.. lines.SelectMany(line => Pieces(line, Math.Max(2, maxResultCharacters / 2)))];
        }

        var first = Math.Max(1, startLine ?? 1);
        if (first > lines.Count)
        {
            return ChatToolAnswer.Failed($"The text has {Number(lines.Count)} lines. Use a startLine up to {Number(lines.Count)}.");
        }

        var (part, returned) = JoinWithin(
            lines.Skip(first - 1),
            maxResultCharacters,
            count =>
            {
                var last = first + count - 1;
                return first == 1 && last == lines.Count
                    ? $"{title}."
                    : $"{title}, lines {Number(first)} to {Number(last)} of {Number(lines.Count)}."
                      + $"{(last < lines.Count ? $" Call {tool} with startLine {Number(last + 1)} for the next lines." : string.Empty)}";
            });
        if (returned == 0)
        {
            return ChatToolAnswer.Failed(
                $"{title} does not fit into a result. An administrator has to raise {ChatTurnOptions.MaxToolResultCharactersSetting}. Answer without it.");
        }

        return ChatToolAnswer.Ok(part, returned == lines.Count ? title : $"{title}, lines {Number(first)} to {Number(first + returned - 1)}");
    }

    private static IEnumerable<string> Pieces(string line, int length)
    {
        while (line.Length > length)
        {
            var piece = Cut(line, length);
            yield return piece;
            line = line[piece.Length..];
        }

        yield return line;
    }

    private ChatSetupSkill? Find(string name) =>
        skills.FirstOrDefault(skill => string.Equals(skill.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private ChatToolAnswer UnknownSkill(string name) =>
        ChatToolAnswer.Failed(
            $"The skill {Cut(name.Trim(), MaxEchoedCharacters)} does not exist. Use one of these names: {string.Join(", ", skills.Select(skill => skill.Name))}.");

    private static ChatToolAnswer Deleted(ChatSetupSkill skill) =>
        ChatToolAnswer.Failed($"An administrator deleted the skill {skill.Name} after the user sent the message. Answer without it.");

    private static string Shown(AIFunctionArguments arguments, string name) => Cut(Text(arguments, name) ?? "?", MaxEchoedCharacters);
}
