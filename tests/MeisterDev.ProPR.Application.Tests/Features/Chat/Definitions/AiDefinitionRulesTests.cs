// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;

/// <summary>The rules for the content of an instruction, a skill and an agent.</summary>
public sealed class AiDefinitionRulesTests
{
    private static readonly AiAgentSettingsRequest Reader = new([ChatToolGroup.PullRequests], AiAgentSkillMode.All);

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("two\nlines")]
    public void ANameIsOneLineWithAtLeastOneCharacter(string? name) =>
        Assert.StartsWith("name is one line", Refusal(AiDefinitionKind.Instruction, new AiDefinitionContentRequest(name, Text: "Rule")));

    [Fact]
    public void TheBoundsCountCharactersAndIncludeTheLimit()
    {
        var longest = new AiDefinitionContentRequest(
            new string('n', AiDefinitionRules.MaxNameLength),
            new string('d', AiDefinitionRules.MaxDescriptionLength),
            new string('t', AiDefinitionRules.MaxTextLength));

        Assert.Null(Refusal(AiDefinitionKind.Skill, longest));
        Assert.StartsWith("name", Refusal(AiDefinitionKind.Skill, longest with { Name = longest.Name + "n" }));
        Assert.StartsWith("description", Refusal(AiDefinitionKind.Skill, longest with { Description = longest.Description + "d" }));
        Assert.StartsWith("text", Refusal(AiDefinitionKind.Skill, longest with { Text = longest.Text + "t" }));
    }

    [Fact]
    public void ASkillNeedsADescriptionAndAText_AndAnAgentNeedsNeither()
    {
        Assert.Contains("needs a description", Refusal(AiDefinitionKind.Skill, new AiDefinitionContentRequest("Migration", Text: "Read it.")));
        Assert.Equal("text is required.", Refusal(AiDefinitionKind.Skill, new AiDefinitionContentRequest("Migration", "Assesses a migration", " ")));
        Assert.Equal("text is required.", Refusal(AiDefinitionKind.Instruction, new AiDefinitionContentRequest("Tone")));
        Assert.Null(Refusal(AiDefinitionKind.Agent, new AiDefinitionContentRequest("Reader", Agent: Reader)));
    }

    // PostgreSQL stores no NUL character in a text column.
    [Fact]
    public void ANulCharacterIsRefused()
    {
        Assert.StartsWith("text", Refusal(AiDefinitionKind.Instruction, new AiDefinitionContentRequest("Tone", Text: "a\0b")));
        Assert.StartsWith("description", Refusal(AiDefinitionKind.Instruction, new AiDefinitionContentRequest("Tone", "a\0b", "Rule")));
        Assert.Contains("holds no text", Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile("logo.png", "a\0b"))));
    }

    [Fact]
    public void AnAgentCannotTakeTheNameOfTheBuiltInAgent()
    {
        Assert.Contains("built-in agent", Refusal(AiDefinitionKind.Agent, new AiDefinitionContentRequest("general", Agent: Reader)));
        Assert.Null(Refusal(AiDefinitionKind.Instruction, new AiDefinitionContentRequest("General", Text: "Rule")));
    }

    // A missing field is refused and never read as the wider setting.
    [Fact]
    public void AnAgentStatesItsToolGroupsAndItsSkillMode()
    {
        var request = new AiDefinitionContentRequest("Reader");

        Assert.Contains("needs agent.toolGroups", Refusal(AiDefinitionKind.Agent, request));
        Assert.Contains(
            "needs agent.toolGroups", Refusal(AiDefinitionKind.Agent, request with { Agent = new AiAgentSettingsRequest(null, AiAgentSkillMode.All) }));
        Assert.Contains("needs agent.toolGroups", Refusal(AiDefinitionKind.Agent, request with { Agent = new AiAgentSettingsRequest([], null) }));
        Assert.Null(Refusal(AiDefinitionKind.Agent, request with { Agent = new AiAgentSettingsRequest([], AiAgentSkillMode.Selected) }));
        Assert.Contains(
            "toolGroups lists", Refusal(AiDefinitionKind.Agent, request with { Agent = new AiAgentSettingsRequest([(ChatToolGroup)9], AiAgentSkillMode.All) }));
    }

    [Fact]
    public void AnAgentListsSkillsOnlyInTheSelectedMode_AndALevelOnlyWithAModel()
    {
        var skill = Guid.NewGuid();

        Assert.Contains("only when skillMode is selected", AgentRefusal(Reader with { SkillIds = [skill] }));
        Assert.Contains("listed twice", AgentRefusal(Reader with { SkillMode = AiAgentSkillMode.Selected, SkillIds = [skill, skill] }));
        Assert.Contains("needs a model", AgentRefusal(Reader with { ReasoningLevel = "high" }));
        Assert.Null(AgentRefusal(Reader with { ConfiguredModelId = Guid.NewGuid(), ReasoningLevel = "high" }));
    }

    [Fact]
    public void FieldsOfAnotherKindAreRefused()
    {
        var text = new AiDefinitionContentRequest("Name", "Description", "Text");
        var repository = new ChatRepository("https://git.example.test/acme", "acme", "1");

        Assert.Contains("Only an agent", Refusal(AiDefinitionKind.Skill, text with { Agent = Reader }));
        Assert.Contains("Only a skill", Refusal(AiDefinitionKind.Instruction, text with { Files = [new AiDefinitionFile("a.md", "a")] }));
        Assert.Contains("Only an instruction of a client", Refusal(AiDefinitionKind.Skill, text with { Repositories = [repository] }));
        Assert.Contains(
            "Only an instruction of a client",
            AiDefinitionRules.Check(AiDefinitionKind.Instruction, AiDefinitionOwnerKind.Tenant, text with { Repositories = [repository] }).Error);
        Assert.Null(Refusal(AiDefinitionKind.Instruction, text with { Repositories = [repository] }));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../secret.md")]
    [InlineData("a/./b.md")]
    [InlineData("a//b.md")]
    [InlineData("a\\b.md")]
    [InlineData("C:/b.md")]
    [InlineData("")]
    public void AFilePathIsRelativeAndStaysInTheSkill(string path) =>
        Assert.Contains("is not valid", Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile(path, "a"))));

    [Fact]
    public void ASkillHasEachFileOnceAndNoSkillFile()
    {
        Assert.Contains("listed twice", Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile("a.md", "a"), new AiDefinitionFile("A.md", "b"))));
        Assert.Contains("SKILL.md holds", Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile("skill.md", "a"))));
        Assert.Null(Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile("a.md", string.Empty), new AiDefinitionFile("docs/a.md", "b"))));
    }

    // The limits count bytes in UTF-8, so a character that takes two bytes counts twice.
    [Fact]
    public void TheFileLimitsCountBytes()
    {
        var full = new string('ä', AiDefinitionRules.MaxFileBytes / 2);

        Assert.Null(Refusal(AiDefinitionKind.Skill, Skill([.. Enumerable.Range(0, 10).Select(index => new AiDefinitionFile($"{index}.md", full))])));
        Assert.Contains("'a.md' is larger", Refusal(AiDefinitionKind.Skill, Skill(new AiDefinitionFile("a.md", full + "a"))));
        Assert.Contains(
            "together larger",
            Refusal(AiDefinitionKind.Skill, Skill([.. Enumerable.Range(0, 11).Select(index => new AiDefinitionFile($"{index}.md", full))])));
    }

    [Fact]
    public void TheCheckedContentIsTrimmedAndOrdered()
    {
        var (skill, _) = AiDefinitionRules.Check(
            AiDefinitionKind.Skill,
            AiDefinitionOwnerKind.Client,
            new AiDefinitionContentRequest(
                " Migration ", " Assesses a migration ", " Read it.", Files: [new AiDefinitionFile("b.md", "b"), new AiDefinitionFile("a.md", "a")]));
        var (agent, _) = AiDefinitionRules.Check(
            AiDefinitionKind.Agent,
            AiDefinitionOwnerKind.Client,
            new AiDefinitionContentRequest(
                "Reader",
                Agent: new AiAgentSettingsRequest([ChatToolGroup.ProCursor, ChatToolGroup.PullRequests, ChatToolGroup.ProCursor], AiAgentSkillMode.All)));

        Assert.Equal(("Migration", "Assesses a migration", " Read it."), (skill!.Name, skill.Description, skill.Text));
        Assert.Equal(["a.md", "b.md"], skill.Files.Select(file => file.Path));
        Assert.Equal([ChatToolGroup.PullRequests, ChatToolGroup.ProCursor], agent!.Agent!.ToolGroups);
    }

    private static AiDefinitionContentRequest Skill(params AiDefinitionFile[] files) => new("Migration", "Assesses a migration", "Read it.", Files: files);

    private static string? AgentRefusal(AiAgentSettingsRequest agent) =>
        Refusal(AiDefinitionKind.Agent, new AiDefinitionContentRequest("Reader", Agent: agent));

    private static string? Refusal(AiDefinitionKind kind, AiDefinitionContentRequest request) =>
        AiDefinitionRules.Check(kind, AiDefinitionOwnerKind.Client, request).Error;
}
