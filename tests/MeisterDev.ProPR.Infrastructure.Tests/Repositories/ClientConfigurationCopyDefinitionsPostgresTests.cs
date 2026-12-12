// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Clients.Contracts;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

/// <summary>The copy of the instructions, skills and agents between two clients of one tenant and between two tenants.</summary>
[Collection("PostgresIntegration1")]
public sealed class ClientConfigurationCopyDefinitionsPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private NpgsqlConnection _connection = null!;
    private MeisterProPRDbContext _db = null!;
    private SchemaRowSeeder _seeder = null!;
    private AiDefinitionOwner _source = null!;
    private Guid _tenantModel;
    private Guid _sourceModel;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._connection = new NpgsqlConnection(fixture.ConnectionString);
        await this._connection.OpenAsync();
        this._seeder = new SchemaRowSeeder(this._connection);
        this._db = this.Context();
        var tenant = await this.TenantAsync();
        this._source = await this.ClientAsync(tenant);
        this._tenantModel = await this.ModelAsync("tenant_id", tenant);
        this._sourceModel = await this.ModelAsync("client_id", this._source.ClientId!.Value);
    }

    public async Task DisposeAsync()
    {
        if (this._connection is not null)
        {
            await this._db.DisposeAsync();
            await this._connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task BetweenClientsOfOneTenant_TheAgentsKeepTheSkillsAndModelsOfTheTenant_AndTheSwitchesAreCopied()
    {
        var target = await this.ClientAsync(this._source.TenantId);
        var tenant = (await this.Store().FindTenantAsync(this._source.TenantId))!;
        var tenantSkill = await this.CreateAsync(tenant, AiDefinitionKind.Skill, Text("Shared"));
        var ownSkill = await this.CreateAsync(this._source, AiDefinitionKind.Skill, Text("Own") with { Files = [new AiDefinitionFile("a.md", "A")] });
        await this.CreateAsync(this._source, AiDefinitionKind.Agent, Agent("First", this._tenantModel, tenantSkill, ownSkill, Guid.NewGuid()));
        await this.CreateAsync(this._source, AiDefinitionKind.Agent, Agent("Second", this._sourceModel));
        await this.Store().SetAvailabilityAsync(this._source, (await this.Store().FindAsync(this._source, tenantSkill))!.Definition, false, null);

        Assert.Equal(ClientConfigurationCopyError.None, (await this.CopyAsync(target)).Error);

        var copied = await this.Store().ListAsync(target);
        var skill = Assert.Single(copied, definition => definition is { Kind: AiDefinitionKind.Skill, Owner: AiDefinitionOwnerKind.Client });
        Assert.NotEqual(ownSkill, skill.Id);
        Assert.Equal("A", Assert.Single((await this.Store().FindAsync(target, skill.Id))!.Content.Files).Text);
        Assert.False(Assert.Single(copied, definition => definition.Id == tenantSkill).Available);
        var agents = copied.Where(definition => definition.Kind == AiDefinitionKind.Agent).ToList();
        Assert.Equal(["First", "Second"], agents.Select(agent => agent.Name));
        var first = (await this.Store().FindAsync(target, agents[0].Id))!.Content.Agent!;
        Assert.Equal([tenantSkill, skill.Id], first.SkillIds);
        Assert.Equal((this._tenantModel, "high"), (first.ConfiguredModelId, first.ReasoningLevel));

        // The connection of the other client was not part of the copy, so the agent has no preferred model.
        var second = (await this.Store().FindAsync(target, agents[1].Id))!.Content.Agent!;
        Assert.Equal((null, null), (second.ConfiguredModelId, second.ReasoningLevel));

        var detail = $"clientId={target.ClientId:D}";
        var entries = (await this._db.TenantAuditEntries.AsNoTracking().Where(entry => entry.Detail!.StartsWith(detail)).ToListAsync())
            .Select(entry => (entry.EventType, entry.Summary)).Order();
        Assert.Equal(
            new[]
            {
                ("ai.definition.availability_updated", $"Switched the skill 'Shared' of the tenant off for client '{target.DisplayName}'."),
                ("ai.definition.created", $"Created the agent 'First' for client '{target.DisplayName}'."),
                ("ai.definition.created", $"Created the agent 'Second' for client '{target.DisplayName}'."),
                ("ai.definition.created", $"Created the skill 'Own' for client '{target.DisplayName}'."),
            }.Order(),
            entries);
    }

    [Fact]
    public async Task WithoutTheCapabilityOfTheAgentsOnlyASourceWithoutAgentsCanBeCopied()
    {
        var target = await this.ClientAsync(this._source.TenantId);
        await this.CreateAsync(this._source, AiDefinitionKind.Skill, Text("Own"));

        Assert.Equal(ClientConfigurationCopyError.None, (await this.CopyAsync(target, agentsLicensed: false)).Error);

        var second = await this.ClientAsync(this._source.TenantId);
        await this.CreateAsync(this._source, AiDefinitionKind.Agent, Agent("Reader", this._tenantModel));

        Assert.Equal(ClientConfigurationCopyError.Conflict, (await this.CopyAsync(second, agentsLicensed: false)).Error);
        Assert.Empty(await this.Store().ListAsync(second));
    }

    // An instruction that lost its repositories would apply to every repository of the destination.
    [Fact]
    public async Task BetweenTenants_AnAgentLosesTheSkillsAndModelsOfTheTenant_AndAnInstructionKeepsItsRepositories()
    {
        var target = await this.ClientAsync(await this.TenantAsync());
        var tenant = (await this.Store().FindTenantAsync(this._source.TenantId))!;
        var tenantSkill = await this.CreateAsync(tenant, AiDefinitionKind.Skill, Text("Shared"));
        var repository = new ChatRepository("https://git.example.test/acme", "acme", "1", "acme/shop");
        await this.CreateAsync(this._source, AiDefinitionKind.Agent, Agent("Reader", this._tenantModel, tenantSkill, BuiltInSkills.PrepareReviewId));
        await this.Store().SetAvailabilityAsync(this._source, (await this.Store().FindAsync(this._source, tenantSkill))!.Definition, false, null);
        await this.Store().SetAvailabilityAsync(this._source, BuiltInSkills.Summaries(new HashSet<Guid>(), _ => 1).First(), false, null);
        await this.CreateAsync(this._source, AiDefinitionKind.Instruction, Text("Tone") with { Repositories = [repository] });

        Assert.Equal(ClientConfigurationCopyError.None, (await this.CopyAsync(target)).Error);

        var copied = await this.Store().ListAsync(target);
        Assert.Equal(["Tone", "Reader"], copied.Select(definition => definition.Name));
        Assert.Equal(repository, Assert.Single((await this.Store().FindAsync(target, copied[0].Id))!.Content.Repositories));
        var agent = (await this.Store().FindAsync(target, copied[1].Id))!.Content.Agent!;
        Assert.Equal(AiAgentSkillMode.Selected, agent.SkillMode);
        Assert.Equal([BuiltInSkills.PrepareReviewId], agent.SkillIds);
        Assert.Null(agent.ConfiguredModelId);
        Assert.Equal([BuiltInSkills.ExplainFindingsId], await this.Store().ListExcludedAsync(target.ClientId!.Value));
        var switched = await this._db.TenantAuditEntries.AsNoTracking()
            .SingleAsync(entry => entry.TenantId == target.TenantId && entry.EventType == "ai.definition.availability_updated");
        Assert.StartsWith(
            $"Switched the skill '{BuiltInSkills.Find(BuiltInSkills.ExplainFindingsId)!.Name}' of ProPR off", switched.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANameThatTheDestinationHasRefusesTheWholeCopy()
    {
        var target = await this.ClientAsync(this._source.TenantId);
        await this.CreateAsync(this._source, AiDefinitionKind.Skill, Text("New"));
        await this.CreateAsync(this._source, AiDefinitionKind.Instruction, Text("Tone"));
        var existing = await this.CreateAsync(target, AiDefinitionKind.Instruction, Text("tone"));

        var result = await this.CopyAsync(target);

        Assert.Equal((ClientConfigurationCopyError.Conflict, "The destination already has the instruction 'Tone'."), (result.Error, result.Message));
        Assert.Equal(existing, Assert.Single(await this.Store().ListAsync(target)).Id);
    }

    private static AiDefinitionContent Text(string name) => new(name, "Description", "Text", [], null, []);

    private static AiDefinitionContent Agent(string name, Guid model, params Guid[] skills) =>
        new(name, string.Empty, "Text", [], new AiAgentSettings([ChatToolGroup.PullRequests], AiAgentSkillMode.Selected, skills, model, "high"), []);

    private async Task<ClientConfigurationCopyResult> CopyAsync(AiDefinitionOwner target, bool agentsLicensed = true)
    {
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<bool>(agentsLicensed || call.Arg<string>() != PremiumCapabilityKey.AiTasks));
        await using var db = this.Context();
        return await new ClientConfigurationCopyService(
                db, Substitute.For<IAiProviderDriverRegistry>(), Substitute.For<ITenantProviderPolicyProvider>(),
                licensing, TimeProvider.System, NullLogger<ClientConfigurationCopyService>.Instance)
            .CopyAsync(
                target.ClientId!.Value,
                new ClientConfigurationCopyRequest(this._source.ClientId!.Value, AiDefinitions: true),
                new ClientConfigurationCopyAccess(true, [], [], null),
                CancellationToken.None);
    }

    private async Task<Guid> CreateAsync(AiDefinitionOwner owner, AiDefinitionKind kind, AiDefinitionContent content) =>
        (await this.Store().CreateAsync(new AiDefinitionWrite(owner, kind, true, content, 1, null))).DefinitionId!.Value;

    private async Task<Guid> TenantAsync() => (Guid)(await this._seeder.InsertAsync(
        "tenants", new Dictionary<string, object> { ["slug"] = $"copy-{Guid.NewGuid():N}", ["display_name"] = "Copy" }))!;

    private async Task<AiDefinitionOwner> ClientAsync(Guid tenant)
    {
        var id = (Guid)(await this._seeder.InsertAsync("clients", new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Copy" }))!;
        return (await this.Store().FindClientAsync(id))!;
    }

    private async Task<Guid> ModelAsync(string ownerColumn, Guid owner)
    {
        var connection = (await this._seeder.InsertAsync(
            "ai_connection_profiles", new Dictionary<string, object> { [ownerColumn] = owner, ["display_name"] = $"Connection {Guid.NewGuid():N}" }))!;
        return (Guid)(await this._seeder.InsertAsync("ai_configured_models", new Dictionary<string, object> { ["connection_profile_id"] = connection }))!;
    }

    private AiDefinitionStore Store() => new(this._db);

    private MeisterProPRDbContext Context() => new(
        new DbContextOptionsBuilder<MeisterProPRDbContext>().UseNpgsql(fixture.ConnectionString, options => options.UseVector()).Options);
}
