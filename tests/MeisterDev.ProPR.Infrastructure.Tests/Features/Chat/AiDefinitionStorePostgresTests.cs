// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Chat;

/// <summary>
///     The store of the instructions, skills and agents against PostgreSQL: versions, names, order, concurrent changes, the
///     switch of a client and the cascades. Every test works with its own tenant and clients.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class AiDefinitionStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _actor;
    private AiDefinitionOwner _client = null!;
    private AiDefinitionOwner _otherClient = null!;
    private AiDefinitionOwner _tenant = null!;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, options => options.UseVector())
            .Options;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        var seeder = new SchemaRowSeeder(connection);
        var tenant = (Guid)(await seeder.InsertAsync(
            "tenants", new Dictionary<string, object> { ["slug"] = $"definitions-{Guid.NewGuid():N}", ["display_name"] = "Acme group" }))!;
        var client = (Guid)(await seeder.InsertAsync("clients", new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Acme" }))!;
        var other = (Guid)(await seeder.InsertAsync("clients", new Dictionary<string, object> { ["tenant_id"] = tenant, ["display_name"] = "Other" }))!;
        this._actor = (Guid)(await seeder.InsertAsync("app_users", new Dictionary<string, object> { ["username"] = $"editor-{Guid.NewGuid():N}" }))!;
        this._tenant = (await this.Store().FindTenantAsync(tenant))!;
        this._client = (await this.Store().FindClientAsync(client))!;
        this._otherClient = (await this.Store().FindClientAsync(other))!;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ADefinitionKeepsItsContentAndEveryEarlierVersion()
    {
        var first = new AiDefinitionContent(
            "Migration", "Assesses a migration", "Read the migration.", [], null, [new AiDefinitionFile("a.md", "A"), new AiDefinitionFile("docs/b.md", "B")]);
        var second = first with { Name = "Database migration", Files = [new AiDefinitionFile("a.md", "A2")] };
        var id = await this.CreateAsync(this._client, AiDefinitionKind.Skill, first);

        Assert.Equal(AiDefinitionWriteOutcome.Saved, await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Skill, second));

        var stored = await this.Store().FindAsync(this._client, id);
        Assert.Equivalent(second, stored!.Content, strict: true);
        Assert.Equal(
            ("Database migration", 2, 1, 7),
            (stored.Definition.Name, stored.Definition.Version, stored.Definition.FileCount, stored.Definition.EstimatedTokens));
        Assert.Equivalent(first, await this.Store().FindVersionAsync(id, 1), strict: true);
        Assert.Null(await this.Store().FindVersionAsync(id, 3));
        var versions = await this.Store().ListVersionsAsync(id);
        Assert.Equal([(2, "Database migration"), (1, "Migration")], versions.Select(version => (version.Version, version.Name)));
        Assert.All(versions, version => Assert.StartsWith("editor-", version.SavedByName));
    }

    [Fact]
    public async Task TheSettingsOfAnAgentAndOfAnInstructionSurviveTheDatabase()
    {
        var agent = new AiDefinitionContent(
            "Reader", string.Empty, "Read only.", [],
            new AiAgentSettings(
                [ChatToolGroup.PullRequests, ChatToolGroup.ProCursor], AiAgentSkillMode.Selected, [Guid.NewGuid()], Guid.NewGuid(), "high"), []);
        var instruction = Instruction("Tone") with { Repositories = [new ChatRepository("https://git.example.test/acme", "acme", "1", "acme/shop")] };

        var agentId = await this.CreateAsync(this._client, AiDefinitionKind.Agent, agent);
        var instructionId = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, instruction);

        Assert.Equivalent(agent, (await this.Store().FindAsync(this._client, agentId))!.Content, strict: true);
        Assert.Equivalent(instruction, (await this.Store().FindAsync(this._client, instructionId))!.Content, strict: true);
    }

    // The state "enabled" belongs to the definition and not to a version. A replacement that changes nothing adds neither a
    // version nor an audit entry.
    [Fact]
    public async Task OnlyAChangedContentAddsAVersion()
    {
        var content = Instruction("Tone");
        var id = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, content);

        await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, content with { });
        Assert.Equal(["ai.definition.created"], await this.AuditAsync());
        await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, content, enabled: false);

        var stored = (await this.Store().FindAsync(this._client, id))!.Definition;
        Assert.Equal((1, false), (stored.Version, stored.Enabled));
        Assert.Equal(["ai.definition.created", "ai.definition.updated"], await this.AuditAsync());
    }

    // One administrator disables the definition while another one edits its text.
    [Fact]
    public async Task AReplacementWithoutTheStateKeepsADisabledDefinitionDisabled()
    {
        var id = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Tone"));
        await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, Instruction("Tone"), enabled: false);

        await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, Instruction("Tone", "New rule"), enabled: null);

        var stored = (await this.Store().FindAsync(this._client, id))!.Definition;
        Assert.Equal((2, false), (stored.Version, stored.Enabled));
    }

    [Fact]
    public async Task OfTwoAdministratorsWhoSaveTheSameVersion_OneIsRefused()
    {
        var id = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Tone"));

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(index =>
                this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, Instruction("Tone", $"Rule {index}"))));

        Assert.Single(outcomes, AiDefinitionWriteOutcome.Saved);
        Assert.Equal(5, outcomes.Count(outcome => outcome == AiDefinitionWriteOutcome.Changed));
        Assert.Equal(2, (await this.Store().ListVersionsAsync(id)).Count);
    }

    [Fact]
    public async Task OfConcurrentCreationsWithOneName_OneIsStored_AndEachDefinitionGetsItsOwnPlace()
    {
        var same = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => this.Store().CreateAsync(this.Write(this._client, AiDefinitionKind.Instruction, Instruction("Tone")))));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(index => this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction($"Rule {index}"))));

        Assert.Single(same, result => result.Outcome == AiDefinitionWriteOutcome.Saved);
        Assert.Equal(3, same.Count(result => result.Outcome == AiDefinitionWriteOutcome.NameTaken));
        await using var db = this.Context();
        Assert.Equal(
            [0, 1, 2, 3, 4],
            await db.AiDefinitions.Where(row => row.ClientId == this._client.ClientId).OrderBy(row => row.SortOrder).Select(row => row.SortOrder)
                .ToListAsync());
    }

    [Fact]
    public async Task ANameIsUniquePerOwnerAndKindWithoutRegardToCase()
    {
        var id = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Tone"));
        await this.CreateAsync(this._tenant, AiDefinitionKind.Instruction, Instruction("Tone"));
        await this.CreateAsync(this._otherClient, AiDefinitionKind.Instruction, Instruction("Tone"));
        await this.CreateAsync(this._client, AiDefinitionKind.Skill, Instruction("Tone"));
        var second = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Style"));

        var created = await this.Store().CreateAsync(this.Write(this._client, AiDefinitionKind.Instruction, Instruction("TONE")));

        Assert.Equal(AiDefinitionWriteOutcome.NameTaken, created.Outcome);
        Assert.Equal(AiDefinitionWriteOutcome.NameTaken, await this.ReplaceAsync(this._client, second, 1, AiDefinitionKind.Instruction, Instruction("tone")));
        Assert.Equal(AiDefinitionWriteOutcome.Saved, await this.ReplaceAsync(this._client, id, 1, AiDefinitionKind.Instruction, Instruction("TONE")));
    }

    [Fact]
    public async Task AClientListsItsOwnDefinitionsAndThoseOfItsTenant()
    {
        var own = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Own"));
        var ofTenant = await this.CreateAsync(this._tenant, AiDefinitionKind.Instruction, Instruction("Shared"));
        var foreign = await this.CreateAsync(this._otherClient, AiDefinitionKind.Instruction, Instruction("Foreign"));
        var skill = await this.CreateAsync(this._tenant, AiDefinitionKind.Skill, Instruction("Skill"));

        Assert.Equal([ofTenant, own, skill], (await this.Store().ListAsync(this._client)).Select(definition => definition.Id));
        Assert.Equal([ofTenant, skill], (await this.Store().ListAsync(this._tenant)).Select(definition => definition.Id));
        Assert.Null(await this.Store().FindAsync(this._client, foreign));
        Assert.Null(await this.Store().FindAsync(this._tenant, own));
        Assert.Equal(AiDefinitionOwnerKind.Tenant, (await this.Store().FindAsync(this._client, ofTenant))!.Definition.Owner);
        Assert.False(await this.Store().DeleteAsync(this._client, ofTenant, this._actor));
        Assert.Equal(
            AiDefinitionWriteOutcome.NotFound, await this.ReplaceAsync(this._client, ofTenant, 1, AiDefinitionKind.Instruction, Instruction("Taken over")));
    }

    [Fact]
    public async Task TheOrderNeedsExactlyTheStoredDefinitionsOfTheKind()
    {
        var first = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("First"));
        var second = await this.CreateAsync(this._client, AiDefinitionKind.Instruction, Instruction("Second"));
        var skill = await this.CreateAsync(this._client, AiDefinitionKind.Skill, Instruction("Skill"));

        Assert.False(await this.OrderAsync(second));
        Assert.False(await this.OrderAsync(second, second));
        Assert.False(await this.OrderAsync(second, first, skill));
        Assert.True(await this.OrderAsync(second, first));
        Assert.True(await this.OrderAsync(second, first));

        Assert.Equal([second, first, skill], (await this.Store().ListAsync(this._client)).Select(definition => definition.Id));
        Assert.Single(await this.AuditAsync(), "ai.definition.order_updated");
    }

    [Fact]
    public async Task AClientSwitchesASkillOfItsTenantOffForItselfOnly()
    {
        var id = await this.CreateAsync(this._tenant, AiDefinitionKind.Skill, Instruction("Shared"));
        var skill = (await this.Store().FindAsync(this._client, id))!.Definition;

        await this.Store().SetAvailabilityAsync(this._client, skill, false, this._actor);
        await this.Store().SetAvailabilityAsync(this._client, skill, false, this._actor);

        Assert.False(Assert.Single(await this.Store().ListAsync(this._client)).Available);
        Assert.True(Assert.Single(await this.Store().ListAsync(this._otherClient)).Available);
        Assert.True(Assert.Single(await this.Store().ListAsync(this._tenant)).Available);
        Assert.Single(await this.AuditAsync(), "ai.definition.availability_updated");

        await this.Store().SetAvailabilityAsync(this._client, skill, true, this._actor);
        Assert.True((await this.Store().FindAsync(this._client, id))!.Definition.Available);
    }

    [Fact]
    public async Task ADeletionRemovesTheVersionsTheFilesAndTheSwitches()
    {
        var id = await this.CreateAsync(this._tenant, AiDefinitionKind.Skill, Instruction("Shared") with { Files = [new AiDefinitionFile("a.md", "A")] });
        var read = (await this.Store().FindAsync(this._client, id))!.Definition;
        Assert.True(await this.Store().SetAvailabilityAsync(this._client, read, false, this._actor));

        Assert.True(await this.Store().DeleteAsync(this._tenant, id, this._actor));
        Assert.False(await this.Store().DeleteAsync(this._tenant, id, this._actor));
        Assert.False(await this.Store().SetAvailabilityAsync(this._client, read, false, this._actor));

        await using var db = this.Context();
        Assert.False(await db.AiDefinitionVersions.AnyAsync(row => row.DefinitionId == id));
        Assert.False(await db.Set<AiDefinitionFileRecord>().AnyAsync(row => row.DefinitionId == id));
        Assert.False(await db.ClientAiDefinitionExclusions.AnyAsync(row => row.DefinitionId == id));
        Assert.Contains("ai.definition.deleted", await this.AuditAsync());
    }

    // A built-in skill has no row among the definitions, so the switch of a client cannot refer to one.
    [Fact]
    public async Task AClientSwitchesABuiltInSkillOff()
    {
        var skill = BuiltInSkills.Summaries(new HashSet<Guid>(), _ => 1).First();

        await this.Store().SetAvailabilityAsync(this._client, skill, false, this._actor);

        Assert.Equal([skill.Id], await this.Store().ListExcludedAsync(this._client.ClientId!.Value));
        Assert.Empty(await this.Store().ListExcludedAsync(this._otherClient.ClientId!.Value));
        await using var db = this.Context();
        var entry = await db.TenantAuditEntries.SingleAsync(row => row.TenantId == this._tenant.TenantId);
        Assert.Equal($"Switched the skill '{skill.Name}' of ProPR off for client 'Acme'.", entry.Summary);
    }

    // A turn reads the versions that it stored. The request also matches the number of one definition with the identifier of
    // another, and such a version is no part of the answer.
    [Fact]
    public async Task ATurnReadsExactlyTheVersionsThatItNames()
    {
        var first = await this.CreateAsync(this._tenant, AiDefinitionKind.Instruction, Instruction("Tone", "Tone 1"));
        await this.ReplaceAsync(this._tenant, first, 1, AiDefinitionKind.Instruction, Instruction("Tone", "Tone 2"));
        var second = await this.CreateAsync(
            this._client, AiDefinitionKind.Skill,
            Instruction("Migration", "Skill 1") with { Files = [new AiDefinitionFile("b.md", "B"), new AiDefinitionFile("a.md", "A")] });
        await this.ReplaceAsync(this._client, second, 1, AiDefinitionKind.Skill, Instruction("Migration", "Skill 2"));
        var gone = new AiDefinitionVersionReference(Guid.NewGuid(), 1);
        AiDefinitionVersionReference tone = new(first, 2), skill = new(second, 1);

        var texts = await this.Store().ReadVersionsAsync([tone, skill, gone], true);
        var names = await this.Store().ReadVersionsAsync([tone], false);

        Assert.Equal(
            [("Skill 1", AiDefinitionOwnerKind.Client, 2), ("Tone 2", AiDefinitionOwnerKind.Tenant, 0)],
            texts.OrderBy(version => version.Content.Text).Select(version => (version.Content.Text, version.Owner, version.FileCount)));
        Assert.Equal(("Tone", string.Empty), (Assert.Single(names).Content.Name, names[0].Content.Text));
        Assert.Equal(["a.md", "b.md"], await this.Store().ListFilePathsAsync(skill));
        Assert.Equal("B", await this.Store().ReadFileAsync(skill, "b.md"));
        Assert.Null(await this.Store().ReadFileAsync(skill with { Version = 2 }, "b.md"));
        Assert.Empty(await this.Store().ReadVersionsAsync([], true));
    }

    // The audit history names the definition and never its text. Its columns are bounded, and a client name is not.
    [Fact]
    public async Task TheAuditEntryFitsItsColumnsAndHoldsNoText()
    {
        var longName = this._client with { DisplayName = new string('c', 400) };

        await this.CreateAsync(longName, AiDefinitionKind.Instruction, Instruction("Tone", "a private rule"));

        await using var db = this.Context();
        var entry = await db.TenantAuditEntries.SingleAsync(row => row.TenantId == this._tenant.TenantId);
        Assert.Equal(this._actor, entry.ActorUserId);
        Assert.StartsWith("Created the instruction 'Tone' for client 'ccc", entry.Summary);
        Assert.Contains($"clientId={this._client.ClientId:D}", entry.Detail);
        Assert.Contains("kind=instruction; version=1; enabled=true", entry.Detail);
        Assert.DoesNotContain("private", entry.Summary + entry.Detail);
    }

    private static AiDefinitionContent Instruction(string name, string text = "Rule") => new(name, string.Empty, text, [], null, []);

    private AiDefinitionWrite Write(AiDefinitionOwner owner, AiDefinitionKind kind, AiDefinitionContent content, bool? enabled = true) =>
        new(owner, kind, enabled, content, 7, this._actor);

    private async Task<Guid> CreateAsync(AiDefinitionOwner owner, AiDefinitionKind kind, AiDefinitionContent content)
    {
        var (outcome, id) = await this.Store().CreateAsync(this.Write(owner, kind, content));
        Assert.Equal(AiDefinitionWriteOutcome.Saved, outcome);
        return id!.Value;
    }

    private Task<AiDefinitionWriteOutcome> ReplaceAsync(
        AiDefinitionOwner owner, Guid id, int version, AiDefinitionKind kind, AiDefinitionContent content, bool? enabled = true) =>
        this.Store().ReplaceAsync(id, version, this.Write(owner, kind, content, enabled));

    private Task<bool> OrderAsync(params Guid[] ids) => this.Store().SetOrderAsync(this._client, AiDefinitionKind.Instruction, ids, this._actor);

    private async Task<List<string>> AuditAsync()
    {
        await using var db = this.Context();
        return await db.TenantAuditEntries.Where(row => row.TenantId == this._tenant.TenantId).OrderBy(row => row.OccurredAt)
            .Select(row => row.EventType).ToListAsync();
    }

    // Each call gets its own context, as each request does.
    private AiDefinitionStore Store() => new(this.Context());

    private MeisterProPRDbContext Context() => new(this._dbOptions);
}
