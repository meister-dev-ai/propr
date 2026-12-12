// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The tools that return skills and the instructions for single repositories, and the tools that an agent gets.</summary>
public sealed class DefinitionChatToolsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T08:00:00Z");
    private static readonly ChatRepository Shop = new("acme", "acme", "17", "acme/shop");
    private static readonly ChatRepository Secret = new("acme", "acme", "19", "acme/secret");

    private readonly DefinitionsFake _definitions = new();
    private readonly IPullRequestIndexStore _index = Substitute.For<IPullRequestIndexStore>();
    private readonly IProCursorGateway _proCursor = Substitute.For<IProCursorGateway>();
    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private int _maxResultCharacters = 16_000;

    public DefinitionChatToolsTests()
    {
        var candidate = Scope("organization", Shop);
        this._proCursor.IsConfigured.Returns(true);
        this._settings.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(new ChatStoredSettings([], ChatScopeSelection.Default, null, null));
        this._settings.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([candidate]);
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._index.ListSourcesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([Source(candidate.ConnectionId, Shop), Source(Guid.NewGuid(), Secret)]);
    }

    [Fact]
    public async Task ASkillReturnsItsTextAndThePathsOfItsFiles()
    {
        this._definitions.Skill("Migration", text: "Check the index.", files: [new AiDefinitionFile("checks/index.md", "Every index.")]);
        using var tools = await this.OpenAsync();

        var skill = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "migration"));
        var file = await this.CallAsync(tools, DefinitionChatTools.ReadSkillFile, ("skill", "Migration"), ("path", "checks/index.md"));

        Assert.Equal((ChatToolOutcome.Ok, "Skill Migration"), (skill.Outcome, skill.Summary));
        Assert.Equal("Skill Migration.\nCheck the index.\n\nFiles of the skill, which read_skill_file returns:\nchecks/index.md", skill.Result);
        Assert.Equal("File checks/index.md of the skill Migration.\nEvery index.", file.Result);
    }

    [Fact]
    public async Task ASkillOutsideTheListAndAnUnknownFileAreRefused()
    {
        var skill = this._definitions.Skill("Migration", files: [new AiDefinitionFile("index.md", "Every index.")]);
        this._definitions.Skill("Release");
        using var tools = await this.OpenAsync(this._definitions.Agent("Migrator", skills: [skill]));

        var other = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Release"));
        var file = await this.CallAsync(tools, DefinitionChatTools.ReadSkillFile, ("skill", "Migration"), ("path", "../index.md"));

        Assert.Equal((ChatToolOutcome.Failed, "The skill Release does not exist. Use one of these names: Migration."), (other.Outcome, other.Result));
        Assert.Equal(ChatToolOutcome.Failed, file.Outcome);
        Assert.Contains("has no file ../index.md", file.Result, StringComparison.Ordinal);
    }

    // Every part names the line with which the next one starts, and the parts together hold the whole text.
    [Fact]
    public async Task ALongSkillComesInParts()
    {
        var lines = Enumerable.Range(1, 60).Select(number => $"Step {number:D2} of the procedure.").ToList();
        this._definitions.Skill("Migration", text: string.Join('\n', lines));
        this._maxResultCharacters = 800;
        using var tools = await this.OpenAsync();

        var read = new List<string>();
        for (var start = 1; start <= lines.Count;)
        {
            var part = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"), ("startLine", start));
            Assert.InRange(part.Result.Length, 1, 800);
            var returned = part.Result.Split('\n').Skip(1).ToList();
            Assert.NotEmpty(returned);
            read.AddRange(returned);
            start += returned.Count;
            Assert.Equal(start <= lines.Count, part.Result.Contains($"Call use_skill with startLine {start} for the next lines.", StringComparison.Ordinal));
        }

        Assert.Equal(lines, read);
        var behind = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"), ("startLine", 61));
        Assert.Equal("The text has 60 lines. Use a startLine up to 60.", behind.Result);
    }

    [Fact]
    public async Task ALineThatIsLongerThanAResultIsCompleteOverTheParts()
    {
        var text = string.Concat(Enumerable.Range(0, 400).Select(number => $"{number:D4}-"));
        this._definitions.Skill("Migration", text: text);
        this._maxResultCharacters = 800;
        using var tools = await this.OpenAsync();

        var read = string.Empty;
        for (var start = 1; start <= 5; start++)
        {
            var part = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"), ("startLine", start));
            Assert.Equal(ChatToolOutcome.Ok, part.Outcome);
            read += part.Result.Split('\n')[1];
        }

        Assert.Equal(text, read);
    }

    [Fact]
    public async Task ALongLineOfATextThatFitsStaysOneLine()
    {
        var text = $"Run:\n{new string('x', 600)}";
        this._definitions.Skill("Migration", text: text);
        this._maxResultCharacters = 800;
        using var tools = await this.OpenAsync();

        var answer = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"));

        Assert.Equal($"Skill Migration.\n{text}", answer.Result);
    }

    [Fact]
    public async Task ALineIsNotCutWithinACharacterOfTwoCodeUnits()
    {
        var text = "a" + string.Concat(Enumerable.Repeat("\U0001F600", 500));
        this._definitions.Skill("Migration", text: text);
        this._maxResultCharacters = 800;
        using var tools = await this.OpenAsync();

        var first = (await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"))).Result.Split('\n')[1];

        Assert.Equal(399, first.Length);
        Assert.StartsWith(first, text, StringComparison.Ordinal);
    }

    // With no line in the result, the model would repeat the call without an end.
    [Fact]
    public async Task ATitleThatLeavesNoRoomForALineIsAFailure()
    {
        var path = new string('p', 300);
        this._definitions.Skill("Migration", files: new AiDefinitionFile(path, new string('x', 2_000)));
        this._maxResultCharacters = 600;
        using var tools = await this.OpenAsync();

        var answer = await this.CallAsync(tools, DefinitionChatTools.ReadSkillFile, ("skill", "Migration"), ("path", path));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains(ChatTurnOptions.MaxToolResultCharactersSetting, answer.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeletedSkillAnswersWithTheReason()
    {
        var skill = this._definitions.Skill("Migration");
        using var tools = await this.OpenAsync();
        this._definitions.Delete(skill);

        var answer = await this.CallAsync(tools, DefinitionChatTools.UseSkill, ("name", "Migration"));

        Assert.Equal(ChatToolOutcome.Failed, answer.Outcome);
        Assert.Contains("An administrator deleted the skill Migration", answer.Result, StringComparison.Ordinal);
    }

    // An instruction for a repository outside the chat scope does not reach the model, and its repository stays unknown.
    [Fact]
    public async Task TheInstructionsForARepositoryStayWithinTheChatScope()
    {
        this._definitions.Instruction("Shop rules", text: "SHOP-TEXT", repositories: [Shop, Secret]);
        this._definitions.Instruction("Secret rules", text: "SECRET-TEXT", repositories: Secret);
        this._definitions.Instruction("Tone", text: "TONE-TEXT");
        using var tools = await this.OpenAsync();

        var shop = await this.CallAsync(tools, DefinitionChatTools.GetRepositoryInstructions, ("repository", "acme/shop"));
        var secret = await this.CallAsync(tools, DefinitionChatTools.GetRepositoryInstructions, ("repository", "acme/secret"));

        var bound = Assert.Single(tools.RepositoryInstructions);
        Assert.Equal(("Shop rules", "acme/shop"), (bound.Name, Assert.Single(bound.Repositories)));
        Assert.Equal("Instructions for acme/shop.\n## Shop rules\nSHOP-TEXT", shop.Result);
        Assert.Equal(
            (ChatToolOutcome.Refused, "The repository acme/secret is not in the chat scope of Acme, or it does not exist."), (secret.Outcome, secret.Result));
    }

    // The model sees only the declared tools, so an agent cannot call a tool outside its groups.
    [Theory]
    [InlineData(new[] { ChatToolGroup.PullRequests }, PullRequestChatTools.ListPullRequests, RepositoryChatTools.SearchCode)]
    [InlineData(new[] { ChatToolGroup.Repositories }, RepositoryChatTools.SearchCode, PullRequestChatTools.ListPullRequests)]
    public async Task AnAgentGetsTheToolsOfItsGroupsOnly(ChatToolGroup[] groups, string included, string excluded)
    {
        using var tools = await this.OpenAsync(this._definitions.Agent("Reader", tools: groups));

        var names = tools.Tools.Select(tool => tool.Name).ToList();

        Assert.Contains(included, names);
        Assert.Contains(DefinitionChatTools.UseSkill, names);
        Assert.DoesNotContain(excluded, names);
        var refused = await this.CallAsync(tools, excluded, ("repository", "acme/shop"), ("query", "x"));
        Assert.Contains($"The tool {excluded} does not exist.", refused.Result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentWithoutGroupsAndSkillsHasNoTools()
    {
        using var tools = await this.OpenAsync(this._definitions.Agent("Writer", tools: [], skills: []));

        Assert.Empty(tools.Tools);
    }

    private async Task<ChatToolSet> OpenAsync(Guid? agent = null)
    {
        var catalog = this._definitions.Catalog();
        var (selection, _) = await catalog.SelectAsync(Client(), agent, null);
        var (setup, _) = await catalog.ReadAsync(selection!.Definitions);
        return await new ChatToolProvider(
                new ChatReadScopeReader(this._settings, this._index, Substitute.For<IChatConversationStore>()),
                Substitute.For<IChatPullRequestReader>(),
                Substitute.For<IChatRepositoryReader>(),
                this._proCursor,
                catalog,
                Microsoft.Extensions.Options.Options.Create(new ChatTurnOptions { MaxToolResultCharacters = this._maxResultCharacters }))
            .OpenAsync(new ChatToolContext(Client(ChatPolicy.Allowed), Guid.NewGuid(), ClientRole.ClientUser, null, Setup: setup));
    }

    private async Task<ChatToolAnswer> CallAsync(ChatToolSet tools, string tool, params (string Name, object? Value)[] arguments) =>
        await new ChatToolExecutor(tools.Tools, this._maxResultCharacters, Guid.NewGuid(), NullLogger.Instance)
            .RunAsync(
                new FunctionCallContent(
                    "c1", tool, arguments.ToDictionary(entry => entry.Name, entry => (object?)JsonSerializer.SerializeToElement(entry.Value))),
                CancellationToken.None);

    private static PullRequestIndexSource Source(Guid connectionId, ChatRepository repository) =>
        new(
            Guid.NewGuid(), ClientId, connectionId, ScmProvider.Forgejo, "https://git.example.test", "acme", "acme", repository.RepositoryId, "acme",
            repository.DisplayPath, repository.DisplayPath, "acme", repository.DisplayPath, null, Now, Now, null);
}
