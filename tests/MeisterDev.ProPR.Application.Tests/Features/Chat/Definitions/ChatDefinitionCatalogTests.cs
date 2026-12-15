// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;

/// <summary>Which instructions, skills and agents apply in a client, and which versions a turn reads.</summary>
public sealed class ChatDefinitionCatalogTests
{
    private readonly DefinitionsFake _definitions = new();

    [Fact]
    public async Task ADefinitionThatIsDisabledOrSwitchedOffDoesNotApply()
    {
        this._definitions.Instruction("Tone");
        this._definitions.Disable(this._definitions.Instruction("Old tone"));
        this._definitions.Skill("Migration", AiDefinitionOwnerKind.Tenant);
        this._definitions.SwitchOff(this._definitions.Skill("Release", AiDefinitionOwnerKind.Tenant));
        this._definitions.SwitchOff(BuiltInSkills.PrepareReviewId);

        var listed = await this._definitions.Catalog().ListAsync(Client());

        Assert.Equal(["Tone"], listed.Instructions.Select(instruction => instruction.Name));
        Assert.Equal(["Migration", "Explain the findings of ProPR", "Triage the findings of ProPR"], listed.Skills.Select(skill => skill.Name));
    }

    // A client without definitions of its own offers the skill for the triage of findings in every turn, and the system
    // prompt lists it with its description, so the model loads it for a request to go through the findings.
    [Fact]
    public async Task EveryTurnOffersTheTriageOfTheFindings()
    {
        var catalog = this._definitions.Catalog();
        var (selection, _) = await catalog.SelectAsync(Client(), null, null);
        var setup = (await catalog.ReadAsync(selection!.Definitions)).Setup!;
        var triage = Assert.Single(setup.Skills, skill => skill.Reference.Id == BuiltInSkills.TriageFindingsId);
        var tools = new ChatToolSet([], 1, null);

        var prompt = ChatSystemPrompt.Build(Client(), null, tools, setup);

        Assert.Equal("Triage the findings of ProPR", triage.Name);
        Assert.Contains($"- {triage.Name}: {triage.Description}", prompt, StringComparison.Ordinal);
        Assert.NotEmpty((await catalog.ReadSkillAsync(triage.Reference))!.Text);
    }

    [Fact]
    public async Task TheListNamesTheRepositoriesTheModelAndTheSkills()
    {
        var modelId = Guid.NewGuid();
        var skill = this._definitions.Skill("Migration");
        this._definitions.Instruction("Shop rules", repositories: Repository("acme/shop"));
        this._definitions.Agent("Reviewer", skills: [skill], modelId: modelId, reasoningLevel: "high");
        this._definitions.Agent("Writer");

        var listed = await this._definitions.Catalog().ListAsync(Client());

        Assert.Equal(["acme/shop"], Assert.Single(listed.Instructions).Repositories);
        Assert.Equal((modelId, "high"), (listed.Agents[0].ConfiguredModelId, listed.Agents[0].ReasoningLevel));
        Assert.Equal([skill], listed.Agents[0].SkillIds);
        Assert.Null(listed.Agents[1].SkillIds);
    }

    // The license covers instructions and skills through ai-chat, and agents need ai-tasks as well.
    [Fact]
    public async Task AgentsNeedTheirOwnCapability()
    {
        var agent = this._definitions.Agent("Reviewer");
        var catalog = this._definitions.Catalog(aiTasks: false);

        Assert.Empty((await catalog.ListAsync(Client())).Agents);
        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.SelectAsync(Client(), agent, null)).Refusal?.Code);
        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.ReadAsync(With(agent: agent))).Refusal?.Code);
        Assert.Null((await catalog.SelectAsync(Client(), null, null)).Refusal);
    }

    [Fact]
    public async Task AnUnknownDisabledOrWrongSelectionIsRefused()
    {
        var disabled = this._definitions.Agent("Reviewer");
        this._definitions.Disable(disabled);
        var offered = this._definitions.Skill("Migration");
        var other = this._definitions.Skill("Release");
        var agent = this._definitions.Agent("Migrator", skills: [offered]);
        var catalog = this._definitions.Catalog();

        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.SelectAsync(Client(), disabled, null)).Refusal?.Code);
        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.SelectAsync(Client(), Guid.NewGuid(), null)).Refusal?.Code);
        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.SelectAsync(Client(), offered, null)).Refusal?.Code);
        Assert.Equal(ChatCodes.SkillNotAvailable, (await catalog.SelectAsync(Client(), null, agent)).Refusal?.Code);
        Assert.Equal(ChatCodes.SkillNotAvailable, (await catalog.SelectAsync(Client(), agent, other)).Refusal?.Code);
        Assert.Null((await catalog.SelectAsync(Client(), agent, offered)).Refusal);
        Assert.Null((await catalog.SelectAsync(Client(), null, other)).Refusal);
    }

    [Fact]
    public async Task AnAgentWithAListOffersOnlyTheListedSkills()
    {
        var offered = this._definitions.Skill("Migration");
        this._definitions.Skill("Release");
        var agent = this._definitions.Agent("Migrator", skills: [offered, BuiltInSkills.PrepareReviewId]);

        var (selection, _) = await this._definitions.Catalog().SelectAsync(Client(), agent, null);

        Assert.Equal([offered, BuiltInSkills.PrepareReviewId], selection!.Definitions.Skills.Select(skill => skill.Id));
        Assert.Equal("Migrator", selection.AgentName);
    }

    // An administrator saves a change after the user sent the message and before a worker continues the turn.
    [Fact]
    public async Task ATurnReadsTheVersionsOfTheTimeOfTheMessage()
    {
        var instruction = this._definitions.Instruction("Tone", text: "Be brief.");
        var skill = this._definitions.Skill("Migration", text: "Check the index.");
        var agent = this._definitions.Agent("Reviewer");
        var catalog = this._definitions.Catalog();
        var (selection, _) = await catalog.SelectAsync(Client(), agent, skill);
        this._definitions.Change(instruction, "Be detailed.");
        this._definitions.Change(skill, "Check nothing.");
        this._definitions.Change(agent, "Be another agent.");
        this._definitions.Disable(instruction);

        var (setup, refusal) = await catalog.ReadAsync(selection!.Definitions);

        Assert.Null(refusal);
        Assert.Equal("Be brief.", Assert.Single(setup!.Instructions).Text);
        Assert.Equal("Check the index.", setup.SelectedSkill!.Text);
        Assert.Equal("Text of Reviewer", setup.Agent!.Text);
        Assert.Equal("Check the index.", (await catalog.ReadSkillAsync(setup.Skills[0].Reference))!.Text);
    }

    [Fact]
    public async Task ATurnRunsWithoutADeletedInstructionAndEndsWithoutItsAgentOrItsSelectedSkill()
    {
        var instruction = this._definitions.Instruction("Tone");
        var skill = this._definitions.Skill("Migration");
        var selected = this._definitions.Skill("Release");
        var agent = this._definitions.Agent("Reviewer");
        var catalog = this._definitions.Catalog();
        var (plain, _) = await catalog.SelectAsync(Client(), null, null);
        var (withSkill, _) = await catalog.SelectAsync(Client(), null, selected);
        var (withAgent, _) = await catalog.SelectAsync(Client(), agent, null);
        foreach (var id in new[] { instruction, skill, selected, agent })
        {
            this._definitions.Delete(id);
        }

        var setup = (await catalog.ReadAsync(plain!.Definitions)).Setup!;

        Assert.Empty(setup.Instructions);
        Assert.All(setup.Skills, listed => Assert.NotNull(BuiltInSkills.Find(listed.Reference.Id)));
        Assert.Equal(ChatCodes.SkillNotAvailable, (await catalog.ReadAsync(withSkill!.Definitions)).Refusal?.Code);
        Assert.Equal(ChatCodes.AgentNotAvailable, (await catalog.ReadAsync(withAgent!.Definitions)).Refusal?.Code);
    }

    [Fact]
    public async Task SkillsWithTheSameNameCarryTheirOwner()
    {
        this._definitions.Skill("Migration", AiDefinitionOwnerKind.Tenant);
        var selected = this._definitions.Skill("migration");
        this._definitions.Skill("Prepare a review");
        var catalog = this._definitions.Catalog();
        var (selection, _) = await catalog.SelectAsync(Client(), null, selected);

        var setup = (await catalog.ReadAsync(selection!.Definitions)).Setup!;

        Assert.Equal(
            [
                "Migration (tenant)", "migration (client)", "Prepare a review (client)", "Explain the findings of ProPR", "Prepare a review (ProPR)",
                "Triage the findings of ProPR"
            ],
            setup.Skills.Select(skill => skill.Name));
        Assert.Equal("migration (client)", setup.SelectedSkill!.Name);
    }

    // The model loads a skill by its name, so two skills never share one.
    [Fact]
    public async Task ANameThatAlreadyEndsWithTheOwnerStaysUnique()
    {
        this._definitions.Skill("Migration", AiDefinitionOwnerKind.Tenant);
        this._definitions.Skill("Migration");
        this._definitions.Skill("Migration (tenant)");
        var catalog = this._definitions.Catalog();
        var (selection, _) = await catalog.SelectAsync(Client(), null, null);

        var skills = (await catalog.ReadAsync(selection!.Definitions)).Setup!.Skills;

        Assert.Equal(["Migration (tenant 2)", "Migration (client)", "Migration (tenant)"], skills.Take(3).Select(skill => skill.Name));
    }

    [Fact]
    public async Task AMemberReadsOnlyTheDefinitionsThatApply()
    {
        var applied = this._definitions.Instruction("Tone", AiDefinitionOwnerKind.Tenant);
        var disabled = this._definitions.Instruction("Old tone");
        this._definitions.Disable(disabled);
        this._definitions.SwitchOff(BuiltInSkills.PrepareReviewId);
        var catalog = this._definitions.Catalog();

        Assert.Equal("Text of Tone", (await catalog.FindAsync(Client(), applied))!.Content.Text);
        Assert.NotEmpty((await catalog.FindAsync(Client(), BuiltInSkills.ExplainFindingsId))!.Content.Text);
        Assert.Null(await catalog.FindAsync(Client(), disabled));
        Assert.Null(await catalog.FindAsync(Client(), BuiltInSkills.PrepareReviewId));
        Assert.Null(await catalog.FindAsync(Client(), Guid.NewGuid()));
    }

    private static ChatTurnDefinitions With(Guid agent) => new(new AiDefinitionVersionReference(agent, 1), null, [], []);
}
