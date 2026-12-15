// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Interfaces;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;

/// <summary>
///     The checks of a definition against the repositories, the skills and the models of the tenant and the client. The store is
///     a substitute that accepts every write, so a test reads the stored content from the write that the store received.
/// </summary>
public sealed class AiDefinitionServiceTests
{
    private static readonly AiDefinitionOwner Client = new(ChatTestData.TenantId, ChatTestData.ClientId, "Acme");
    private static readonly AiDefinitionOwner Tenant = new(ChatTestData.TenantId, null, "Acme group");

    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly IChatTokenEstimator _estimator = Substitute.For<IChatTokenEstimator>();
    private readonly AiDefinitionService _service;
    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IAiDefinitionStore _store = Substitute.For<IAiDefinitionStore>();
    private AiDefinitionWrite? _written;

    public AiDefinitionServiceTests()
    {
        this._connections.GetByClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByTenantAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        this._settings.ListScopeCandidatesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        this._store.ListAsync(Arg.Any<AiDefinitionOwner>(), Arg.Any<CancellationToken>()).Returns([]);
        this._store.ListExcludedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new HashSet<Guid>());
        this._store.CreateAsync(Arg.Do<AiDefinitionWrite>(write => this._written = write), Arg.Any<CancellationToken>())
            .Returns((AiDefinitionWriteOutcome.Saved, Guid.NewGuid()));
        this._store.ReplaceAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Do<AiDefinitionWrite>(write => this._written = write), Arg.Any<CancellationToken>())
            .Returns(AiDefinitionWriteOutcome.Saved);
        this._service = new AiDefinitionService(this._store, this._settings, this._connections, this._estimator);
    }

    [Fact]
    public async Task ABoundInstructionTakesTheDisplayPathFromTheIndex_AndAnUnknownRepositoryIsRefused()
    {
        this.Indexed(ChatTestData.Repository("shop"));

        await this.CreateInstructionAsync(new ChatRepository("acme", "acme", "shop", "a path of the caller"));
        var unknown = await this.CreateInstructionAsync(ChatTestData.Repository("other"));
        var twice = await this.CreateInstructionAsync(ChatTestData.Repository("shop"), ChatTestData.Repository("shop"));

        Assert.Equal("shop", Assert.Single(this._written!.Content.Repositories).DisplayPath);
        Assert.Equal((AiDefinitionWriteOutcome.Invalid, "The pull request index of the client lists no repository other."), (unknown.Outcome, unknown.Error));
        Assert.Contains("listed twice", twice.Error);
    }

    // The repository left the index after the instruction was saved. The administrator can still correct the text.
    [Fact]
    public async Task AReplacementKeepsARepositoryOfTheStoredVersionThatTheIndexListsNoLonger()
    {
        var stored = this.Stored(
            AiDefinitionKind.Instruction, new AiDefinitionContent("Tone", string.Empty, "Rule", [ChatTestData.Repository("shop")], null, []));

        var kept = await this.ReplaceAsync(stored, new AiDefinitionContentRequest("Tone", Text: "New rule", Repositories: [ChatTestData.Repository("shop")]));
        var added = await this.ReplaceAsync(stored, new AiDefinitionContentRequest("Tone", Text: "New rule", Repositories: [ChatTestData.Repository("other")]));

        Assert.Equal(AiDefinitionWriteOutcome.Saved, kept.Outcome);
        Assert.Equal(("New rule", "shop"), (this._written!.Content.Text, Assert.Single(this._written.Content.Repositories).RepositoryId));
        Assert.Equal(AiDefinitionWriteOutcome.Invalid, added.Outcome);
    }

    [Fact]
    public async Task AnAgentListsOnlySkillsThatItsOwnerCanUse()
    {
        var skill = Summary(AiDefinitionKind.Skill);
        var instruction = Summary(AiDefinitionKind.Instruction);
        this._store.ListAsync(Client, Arg.Any<CancellationToken>()).Returns([skill, instruction]);

        var known = await this.CreateAgentAsync(Client, Agent(skills: [skill.Id]));
        var otherKind = await this.CreateAgentAsync(Client, Agent(skills: [instruction.Id]));

        Assert.Equal(AiDefinitionWriteOutcome.Saved, known.Outcome);
        Assert.Equal($"The skill {instruction.Id} does not exist.", otherKind.Error);
    }

    [Fact]
    public async Task AnAgentOfTheTenantNamesOnlyAModelOfATenantConnection_AndAnAgentOfTheClientNamesBoth()
    {
        var own = ChatTestData.Model("own");
        var shared = ChatTestData.Model("shared");
        this.Connections([ChatTestData.ClientConnection(own)], [ChatTestData.TenantConnection(shared, chatUseAllowed: false)]);

        Assert.Equal(AiDefinitionWriteOutcome.Saved, (await this.CreateAgentAsync(Client, Agent(own.Id))).Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.Saved, (await this.CreateAgentAsync(Client, Agent(shared.Id))).Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.Saved, (await this.CreateAgentAsync(Tenant, Agent(shared.Id))).Outcome);
        Assert.Equal(
            $"The model {own.Id} is no model of an AI connection of this tenant.",
            (await this.CreateAgentAsync(Tenant, Agent(own.Id))).Error);
    }

    [Fact]
    public async Task AModelWithoutToolCallsAndALevelThatTheModelDoesNotKnowAreRefused()
    {
        var simple = ChatTestData.Model("simple", toolUse: false);
        var reasoning = ChatTestData.Model("reasoning", reasoningLevels: ["low", "high"]);
        this.Connections([ChatTestData.ClientConnection(simple), ChatTestData.ClientConnection(reasoning)], []);

        Assert.Contains("'simple' cannot be a chat model", (await this.CreateAgentAsync(Client, Agent(simple.Id))).Error);
        Assert.Equal(AiDefinitionWriteOutcome.Invalid, (await this.CreateAgentAsync(Client, Agent(reasoning.Id, "medium"))).Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.Saved, (await this.CreateAgentAsync(Client, Agent(reasoning.Id, "high"))).Outcome);
    }

    [Fact]
    public async Task AReplacementKeepsADeletedModelAndADeletedSkill()
    {
        var model = Guid.NewGuid();
        var skill = Guid.NewGuid();
        var stored = this.Stored(
            AiDefinitionKind.Agent,
            new AiDefinitionContent("Reader", string.Empty, "Read.", [], new AiAgentSettings([], AiAgentSkillMode.Selected, [skill], model, null), []));

        var kept = await this.ReplaceAsync(stored, new AiDefinitionContentRequest("Reader", Text: "Read more.", Agent: Agent(model, skills: [skill])));
        var changed = await this.ReplaceAsync(stored, new AiDefinitionContentRequest("Reader", Agent: Agent(Guid.NewGuid(), skills: [skill])));

        Assert.Equal(AiDefinitionWriteOutcome.Saved, kept.Outcome);
        Assert.Equal(model, this._written!.Content.Agent!.ConfiguredModelId);
        Assert.Equal(AiDefinitionWriteOutcome.Invalid, changed.Outcome);
    }

    [Fact]
    public async Task AClientCannotReplaceADefinitionOfItsTenant_AndANewerVersionIsReportedBeforeTheContent()
    {
        var content = new AiDefinitionContent("Tone", string.Empty, "Rule", [], null, []);
        var ofTenant = this.Stored(AiDefinitionKind.Instruction, content, AiDefinitionOwnerKind.Tenant);
        var own = this.Stored(AiDefinitionKind.Instruction, content);

        var refused = await this.ReplaceAsync(ofTenant, new AiDefinitionContentRequest("Tone", Text: "Other"));
        var outdated = await this._service.ReplaceAsync(Client, own, 1, true, new AiDefinitionContentRequest(null), null);
        var missing = await this._service.ReplaceAsync(Client, Guid.NewGuid(), 3, true, new AiDefinitionContentRequest("Tone"), null);

        Assert.Equal(AiDefinitionWriteOutcome.ReadOnly, refused.Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.Changed, outdated.Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.NotFound, missing.Outcome);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default, default, null!);
    }

    [Fact]
    public async Task OnlyASkillOrAnAgentOfTheTenantCanBeSwitchedOff()
    {
        var text = new AiDefinitionContent("Name", "Description", "Text", [], null, []);
        var instruction = this.Stored(AiDefinitionKind.Instruction, text, AiDefinitionOwnerKind.Tenant);
        var own = this.Stored(AiDefinitionKind.Skill, text);
        var skill = this.Stored(AiDefinitionKind.Skill, text, AiDefinitionOwnerKind.Tenant);

        this._store.SetAvailabilityAsync(Client, Arg.Any<AiDefinitionSummary>(), false, null, Arg.Any<CancellationToken>()).Returns(true, false);

        Assert.Contains("cannot be switched off", (await this._service.SetAvailabilityAsync(Client, instruction, false, null)).Error);
        Assert.Contains("Disable it instead", (await this._service.SetAvailabilityAsync(Client, own, false, null)).Error);
        Assert.Equal(AiDefinitionWriteOutcome.Saved, (await this._service.SetAvailabilityAsync(Client, skill, false, null)).Outcome);
        await this._store.Received(1).SetAvailabilityAsync(
            Client, Arg.Is<AiDefinitionSummary>(definition => definition.Id == skill), false, null, Arg.Any<CancellationToken>());

        // The tenant deletes the skill after the service read it.
        Assert.Equal(AiDefinitionWriteOutcome.NotFound, (await this._service.SetAvailabilityAsync(Client, skill, false, null)).Outcome);
    }

    [Fact]
    public async Task TheBuiltInSkillsCanBeReadAndSwitchedOffButNotChanged()
    {
        var skill = Summary(AiDefinitionKind.Skill);
        var agent = Summary(AiDefinitionKind.Agent);
        this._store.ListAsync(Client, Arg.Any<CancellationToken>()).Returns([skill, agent]);
        this._store.ListExcludedAsync(Client.ClientId!.Value, Arg.Any<CancellationToken>()).Returns(new HashSet<Guid> { BuiltInSkills.PrepareReviewId });
        this._store.SetAvailabilityAsync(Client, Arg.Any<AiDefinitionSummary>(), false, null, Arg.Any<CancellationToken>()).Returns(true);

        var list = await this._service.ListAsync(Client);
        var read = await this._service.FindAsync(Tenant, BuiltInSkills.ExplainFindingsId);
        var replaced = await this._service.ReplaceAsync(
            Client, BuiltInSkills.ExplainFindingsId, 1, null, new AiDefinitionContentRequest("Mine", "Mine", "Mine"), null);
        var deleted = await this._service.DeleteAsync(Tenant, BuiltInSkills.ExplainFindingsId, null);
        var switched = await this._service.SetAvailabilityAsync(Client, BuiltInSkills.ExplainFindingsId, false, null);

        Assert.Equal(
            [
                (skill.Id, true), (BuiltInSkills.ExplainFindingsId, true), (BuiltInSkills.PrepareReviewId, false), (BuiltInSkills.TriageFindingsId, true),
                (agent.Id, true),
            ],
            list.Definitions.Select(definition => (definition.Id, definition.Available)));
        Assert.Equal(AiDefinitionOwnerKind.BuiltIn, read!.Definition.Owner);
        Assert.NotEmpty(read.Content.Text);
        Assert.Equal((AiDefinitionWriteOutcome.ReadOnly, AiDefinitionWriteOutcome.ReadOnly), (replaced.Outcome, deleted.Outcome));
        Assert.Contains("comes with ProPR", replaced.Error, StringComparison.Ordinal);
        Assert.Null(this._written);
        Assert.Equal(AiDefinitionWriteOutcome.Saved, switched.Outcome);
        await this._store.Received(1).SetAvailabilityAsync(
            Client, Arg.Is<AiDefinitionSummary>(definition => definition.Id == BuiltInSkills.ExplainFindingsId), false, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheWriteCarriesTheEstimatedTokensOfTheText()
    {
        this._estimator.EstimateTokens(null, "Rule").Returns(42);

        await this.CreateInstructionAsync();

        Assert.Equal(42, this._written!.EstimatedTokens);
    }

    private void Indexed(params ChatRepository[] repositories) =>
        this._settings.ListScopeCandidatesAsync(ChatTestData.ClientId, Arg.Any<CancellationToken>()).Returns([ChatTestData.Scope(repositories: repositories)]);

    private void Connections(IReadOnlyList<AiConnectionDto> client, IReadOnlyList<AiConnectionDto> tenant)
    {
        this._connections.GetByClientAsync(ChatTestData.ClientId, Arg.Any<CancellationToken>()).Returns(client);
        this._connections.GetByTenantAsync(ChatTestData.TenantId, Arg.Any<CancellationToken>()).Returns(tenant);
    }

    private Guid Stored(AiDefinitionKind kind, AiDefinitionContent content, AiDefinitionOwnerKind owner = AiDefinitionOwnerKind.Client)
    {
        var summary = Summary(kind, owner);
        this._store.FindAsync(Client, summary.Id, Arg.Any<CancellationToken>()).Returns(new AiDefinition(summary, content));
        return summary.Id;
    }

    private static AiDefinitionSummary Summary(AiDefinitionKind kind, AiDefinitionOwnerKind owner = AiDefinitionOwnerKind.Client) =>
        new(Guid.NewGuid(), owner, kind, "Name", "Description", true, true, 3, 1, 0, DateTimeOffset.UnixEpoch, null);

    private static AiAgentSettingsRequest Agent(Guid? model = null, string? level = null, IReadOnlyList<Guid>? skills = null) =>
        new([ChatToolGroup.PullRequests], skills is null ? AiAgentSkillMode.All : AiAgentSkillMode.Selected, skills, model, level);

    private Task<AiDefinitionWriteResult> CreateInstructionAsync(params ChatRepository[] repositories) =>
        this._service.CreateAsync(
            Client, AiDefinitionKind.Instruction, true, new AiDefinitionContentRequest("Tone", Text: "Rule", Repositories: repositories), null);

    // The substitute store does not return the stored definition, so a saved creation ends as a definition that was deleted
    // in the meantime. The outcome of the write decides here.
    private async Task<AiDefinitionWriteResult> CreateAgentAsync(AiDefinitionOwner owner, AiAgentSettingsRequest agent)
    {
        this._written = null;
        var result = await this._service.CreateAsync(owner, AiDefinitionKind.Agent, true, new AiDefinitionContentRequest("Reader", Agent: agent), null);
        return this._written is null ? result : new AiDefinitionWriteResult(AiDefinitionWriteOutcome.Saved);
    }

    private Task<AiDefinitionWriteResult> ReplaceAsync(Guid definitionId, AiDefinitionContentRequest request) =>
        this._service.ReplaceAsync(Client, definitionId, 3, true, request, null);
}
