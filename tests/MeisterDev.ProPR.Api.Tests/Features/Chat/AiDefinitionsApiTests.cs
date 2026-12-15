// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>
///     The instructions, skills and agents of a tenant and of a client over HTTP: the roles, the licensed capabilities, the
///     answers of a refused write, and the separation of tenants and clients. The client has no AI connection.
/// </summary>
public sealed class AiDefinitionsApiTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private static readonly object Instruction = new { kind = "instruction", content = new { name = "Tone", text = "Answer briefly." } };

    private static readonly object Agent = new
    {
        kind = "agent", content = new { name = "Reader", agent = new { toolGroups = new[] { "pullRequests" }, skillMode = "all" } },
    };

    private readonly Dictionary<string, WebApplicationFactory<Program>> _hosts = [];

    [Fact]
    public async Task EveryEndpointRefusesACallerBelowItsRole()
    {
        var scenario = await this.ScenarioAsync();
        using var anonymous = this.Host().CreateClient();
        using var user = this.ClientFor(scenario.User);
        using var administrator = this.ClientFor(scenario.Administrator);
        var id = Guid.NewGuid();

        foreach (var (method, path) in Operations(id))
        {
            foreach (var root in new[] { scenario.ClientUrl, scenario.TenantUrl })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anonymous, method, root + path)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(user, method, root + path)).StatusCode);
            }

            // A client administrator holds no role in the tenant that changes or reads the definitions of the tenant.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(administrator, method, scenario.TenantUrl + path)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(user, HttpMethod.Put, $"{scenario.ClientUrl}/{id}/availability")).StatusCode);
    }

    [Fact]
    public async Task ATenantMachineCredentialReachesNoDefinition()
    {
        var scenario = await this.ScenarioAsync();
        using var machine = this.Host().CreateClient();
        machine.DefaultRequestHeaders.Add("X-Tenant-Machine-Token", await factory.IssueMachineTokenAsync(scenario.Tenant));

        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync(scenario.ClientUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.PostAsJsonAsync(scenario.TenantUrl, Instruction)).StatusCode);
    }

    [Fact]
    public async Task AClientAdministratorCreatesChangesAndDeletesADefinition()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator);

        var created = await ReadAsync(await http.PostAsJsonAsync(scenario.ClientUrl, Instruction));
        var id = created.GetProperty("definition").GetProperty("id").GetGuid();
        var replaced = await ReadAsync(
            await http.PutAsJsonAsync(
                $"{scenario.ClientUrl}/{id}", new { version = 1, enabled = true, content = new { name = "Tone", text = "Answer in detail." } }));
        var outdated = await http.PutAsJsonAsync(
            $"{scenario.ClientUrl}/{id}", new { version = 1, enabled = true, content = new { name = "Tone", text = "Other" } });
        var versions = await ReadAsync(await http.GetAsync($"{scenario.ClientUrl}/{id}/versions"));
        var first = await ReadAsync(await http.GetAsync($"{scenario.ClientUrl}/{id}/versions/1"));

        Assert.Equal(
            ("client", "instruction", 1), (Text(created, "owner"), Text(created, "kind"), created.GetProperty("definition").GetProperty("version").GetInt32()));
        Assert.Equal("Answer in detail.", replaced.GetProperty("content").GetProperty("text").GetString());
        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        Assert.Equal("definition_changed", (await ReadAsync(outdated)).GetProperty("code").GetString());
        Assert.Equal([2, 1], versions.GetProperty("versions").EnumerateArray().Select(version => version.GetProperty("version").GetInt32()));
        Assert.Equal("Answer briefly.", first.GetProperty("text").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{scenario.ClientUrl}/{id}/versions/3")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{scenario.ClientUrl}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"{scenario.ClientUrl}/{id}")).StatusCode);
        var audit = await factory.AuditEntriesAsync(scenario.Tenant);
        Assert.Equal(
            ["ai.definition.created", "ai.definition.deleted", "ai.definition.updated"],
            audit.Where(entry => entry.EventType.StartsWith("ai.definition", StringComparison.Ordinal)).Select(entry => entry.EventType).Order());
    }

    [Fact]
    public async Task AClientReadsTheDefinitionsOfItsTenant_SwitchesASkillOff_AndChangesNone()
    {
        var scenario = await this.ScenarioAsync();
        using var tenant = this.ClientFor(scenario.TenantAdministrator);
        using var client = this.ClientFor(scenario.Administrator);
        var skill = await IdAsync(
            await tenant.PostAsJsonAsync(
                scenario.TenantUrl, new { kind = "skill", content = new { name = "Migration", description = "Assesses a migration", text = "Read it." } }));
        var instruction = await IdAsync(await tenant.PostAsJsonAsync(scenario.TenantUrl, Instruction));

        var replaced = await client.PutAsJsonAsync(
            $"{scenario.ClientUrl}/{instruction}", new { version = 1, enabled = false, content = new { name = "Tone", text = "Other" } });
        var deleted = await client.DeleteAsync($"{scenario.ClientUrl}/{instruction}");
        var instructionOff = await client.PutAsJsonAsync($"{scenario.ClientUrl}/{instruction}/availability", new { available = false });
        var skillOff = await client.PutAsJsonAsync($"{scenario.ClientUrl}/{skill}/availability", new { available = false });

        Assert.Equal(HttpStatusCode.Forbidden, replaced.StatusCode);
        Assert.Contains("belongs to the tenant", (await ReadAsync(replaced)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, instructionOff.StatusCode);
        Assert.Equal(HttpStatusCode.OK, skillOff.StatusCode);
        var listed = (await ReadAsync(await client.GetAsync(scenario.ClientUrl))).GetProperty("definitions").EnumerateArray().ToList();
        Assert.Equal(
            [
                (instruction, "tenant", true), (skill, "tenant", false), (BuiltInSkills.ExplainFindingsId, "builtIn", true),
                (BuiltInSkills.PrepareReviewId, "builtIn", true), (BuiltInSkills.TriageFindingsId, "builtIn", true)
            ],
            listed.Select(entry => (entry.GetProperty("id").GetGuid(), entry.GetProperty("owner").GetString()!, entry.GetProperty("available").GetBoolean())));
    }

    [Fact]
    public async Task ABuiltInSkillCanBeReadAndSwitchedOff_ButNotChanged()
    {
        var scenario = await this.ScenarioAsync();
        using var tenant = this.ClientFor(scenario.TenantAdministrator);
        using var client = this.ClientFor(scenario.Administrator);
        var id = BuiltInSkills.PrepareReviewId;

        var read = await ReadAsync(await tenant.GetAsync($"{scenario.TenantUrl}/{id}"));
        var replaced = await client.PutAsJsonAsync(
            $"{scenario.ClientUrl}/{id}", new { version = 1, content = new { name = "Mine", description = "Mine", text = "Mine" } });
        var deleted = await tenant.DeleteAsync($"{scenario.TenantUrl}/{id}");
        var switchedOff = await ReadAsync(await client.PutAsJsonAsync($"{scenario.ClientUrl}/{id}/availability", new { available = false }));

        Assert.Equal("Prepare a review", read.GetProperty("content").GetProperty("name").GetString());
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (replaced.StatusCode, deleted.StatusCode));
        Assert.Contains("comes with ProPR", (await ReadAsync(replaced)).GetProperty("error").GetString());
        Assert.False(switchedOff.GetProperty("definition").GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task ADefinitionOfAnotherTenantOrClientIsNotFound()
    {
        var scenario = await this.ScenarioAsync();
        var other = await this.ScenarioAsync();
        using var otherTenant = this.ClientFor(other.TenantAdministrator);
        using var otherClient = this.ClientFor(other.Administrator);
        var ofTenant = await IdAsync(await otherTenant.PostAsJsonAsync(other.TenantUrl, Instruction));
        var ofClient = await IdAsync(await otherClient.PostAsJsonAsync(other.ClientUrl, Instruction));
        using var tenant = this.ClientFor(scenario.TenantAdministrator);
        using var client = this.ClientFor(scenario.Administrator);

        foreach (var id in new[] { ofTenant, ofClient })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await tenant.GetAsync($"{scenario.TenantUrl}/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{scenario.ClientUrl}/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{scenario.ClientUrl}/{id}/versions")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{scenario.ClientUrl}/{id}/versions/1")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{scenario.ClientUrl}/{id}")).StatusCode);
            Assert.Equal(
                HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{scenario.ClientUrl}/{id}/availability", new { available = false })).StatusCode);
        }
    }

    [Fact]
    public async Task AnInvalidBodyIsAnsweredWithWhatToCorrect()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator);
        var id = await IdAsync(await http.PostAsJsonAsync(scenario.ClientUrl, Instruction));

        await AssertInvalidAsync("kind is required", http.PostAsJsonAsync(scenario.ClientUrl, new { content = new { name = "Tone", text = "Rule" } }));
        await AssertInvalidAsync("Check the fields: kind", http.PostAsJsonAsync(scenario.ClientUrl, new { kind = "rule" }));
        await AssertInvalidAsync("content is required", http.PostAsJsonAsync(scenario.ClientUrl, new { kind = "instruction" }));
        await AssertInvalidAsync(
            "version is required", http.PutAsJsonAsync($"{scenario.ClientUrl}/{id}", new { content = new { name = "Tone", text = "Rule" } }));
        await AssertInvalidAsync("kind and definitionIds", http.PutAsJsonAsync($"{scenario.ClientUrl}/order", new { kind = "instruction" }));
        await AssertInvalidAsync("available is required", http.PutAsJsonAsync($"{scenario.ClientUrl}/{id}/availability", new { }));
        var taken = await AssertInvalidAsync("already in use", http.PostAsJsonAsync(scenario.ClientUrl, Instruction));
        Assert.Equal("definition_name_taken", taken.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheOrderIsSetForTheWholeKind()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.TenantAdministrator);
        var first = await IdAsync(await http.PostAsJsonAsync(scenario.TenantUrl, Instruction));
        var second = await IdAsync(
            await http.PostAsJsonAsync(scenario.TenantUrl, new { kind = "instruction", content = new { name = "Owners", text = "Name the owning team." } }));

        var ordered = await http.PutAsJsonAsync($"{scenario.TenantUrl}/order", new { kind = "instruction", definitionIds = new[] { second, first } });
        var partial = await http.PutAsJsonAsync($"{scenario.TenantUrl}/order", new { kind = "instruction", definitionIds = new[] { first } });

        Assert.Equal(
            [second, first],
            (await ReadAsync(ordered)).GetProperty("definitions").EnumerateArray()
            .Where(entry => entry.GetProperty("kind").GetString() == "instruction").Select(entry => entry.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.Conflict, partial.StatusCode);
        Assert.Equal("definition_changed", (await ReadAsync(partial)).GetProperty("code").GetString());
    }

    // The license comes before the content of the body, so a body that ProPR would refuse with 400 answers 409 as well.
    [Fact]
    public async Task WithoutAiChat_EveryWriteIs409_AndTheStoredDefinitionsStayReadable()
    {
        var scenario = await this.ScenarioAsync();
        using var licensed = this.ClientFor(scenario.Administrator);
        using var unlicensed = this.ClientFor(scenario.Administrator, PremiumCapabilityKey.AiChat);
        var id = await IdAsync(await licensed.PostAsJsonAsync(scenario.ClientUrl, Instruction));

        foreach (var (method, path) in Operations(id).Append((HttpMethod.Put, $"/{id}/availability")))
        {
            var answer = await SendAsync(unlicensed, method, scenario.ClientUrl + path);
            if (method == HttpMethod.Get)
            {
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            }
            else
            {
                await AssertUnlicensedAsync(answer, PremiumCapabilityKey.AiChat);
            }
        }
    }

    [Fact]
    public async Task WithoutAiTasks_AnAgentCannotBeSaved_ButDeleted_AndTheOtherKindsStayAvailable()
    {
        var scenario = await this.ScenarioAsync();
        using var licensed = this.ClientFor(scenario.Administrator);
        using var unlicensed = this.ClientFor(scenario.Administrator, PremiumCapabilityKey.AiTasks);
        var id = await IdAsync(await licensed.PostAsJsonAsync(scenario.ClientUrl, Agent));

        await AssertUnlicensedAsync(await unlicensed.PostAsJsonAsync(scenario.ClientUrl, Agent), PremiumCapabilityKey.AiTasks);
        await AssertUnlicensedAsync(
            await unlicensed.PutAsJsonAsync($"{scenario.ClientUrl}/{id}", new { version = 1, enabled = false, content = new { name = "Reader" } }),
            PremiumCapabilityKey.AiTasks);
        Assert.Equal(HttpStatusCode.OK, (await unlicensed.PostAsJsonAsync(scenario.ClientUrl, Instruction)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await unlicensed.DeleteAsync($"{scenario.ClientUrl}/{id}")).StatusCode);
    }

    // The operations that a tenant and a client share, with the path below the list.
    private static IEnumerable<(HttpMethod Method, string Path)> Operations(Guid id) =>
    [
        (HttpMethod.Get, string.Empty), (HttpMethod.Get, $"/{id}"), (HttpMethod.Get, $"/{id}/versions"), (HttpMethod.Get, $"/{id}/versions/1"),
        (HttpMethod.Post, string.Empty), (HttpMethod.Put, $"/{id}"), (HttpMethod.Put, "/order"), (HttpMethod.Delete, $"/{id}"),
    ];

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string url)
    {
        using var request = new HttpRequestMessage(method, url);
        if (method == HttpMethod.Post || method == HttpMethod.Put)
        {
            request.Content = JsonContent.Create(new { });
        }

        return await http.SendAsync(request);
    }

    private static async Task<JsonElement> AssertInvalidAsync(string error, Task<HttpResponseMessage> request)
    {
        var answer = await request;
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        var body = await ReadAsync(answer);
        Assert.Contains(error, body.GetProperty("error").GetString());
        return body;
    }

    private static async Task AssertUnlicensedAsync(HttpResponseMessage answer, string capability)
    {
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var body = await ReadAsync(answer);
        Assert.Equal(("premium_feature_unavailable", capability), (body.GetProperty("error").GetString(), body.GetProperty("feature").GetString()));
    }

    private static string? Text(JsonElement answer, string property) => answer.GetProperty("definition").GetProperty(property).GetString();

    private static async Task<Guid> IdAsync(HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return (await ReadAsync(answer)).GetProperty("definition").GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage answer) =>
        JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement;

    private async Task<Scenario> ScenarioAsync()
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var client = await factory.SeedClientAsync(tenant, "Acme client");
        var user = await this.MemberAsync(tenant, client, TenantRole.TenantUser, ClientRole.ClientUser);
        var administrator = await this.MemberAsync(tenant, client, TenantRole.TenantUser, ClientRole.ClientAdministrator);
        var tenantAdministrator = await this.MemberAsync(tenant, client, TenantRole.TenantAdministrator, null);
        return new Scenario(tenant, $"/clients/{client}/ai-definitions", $"/tenants/{tenant}/ai-definitions", user, administrator, tenantAdministrator);
    }

    private async Task<Guid> MemberAsync(Guid tenant, Guid client, TenantRole tenantRole, ClientRole? clientRole)
    {
        var member = await factory.SeedUserAsync($"member-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, member, tenantRole);
        if (clientRole is { } role)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.UserClientRoles.Add(
                new UserClientRoleRecord { Id = Guid.NewGuid(), UserId = member, ClientId = client, Role = role, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        return member;
    }

    // The hosts share the database of the fixture, so a test writes with one license and reads with the other.
    private WebApplicationFactory<Program> Host(string missingCapability = "")
    {
        if (this._hosts.TryGetValue(missingCapability, out var known))
        {
            return known;
        }

        var connections = Substitute.For<IAiConnectionRepository>();
        connections.GetByClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        connections.GetByTenantAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<bool>(call.ArgAt<string>(0) != missingCapability));
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var key = call.ArgAt<string>(0);
            var available = key != missingCapability;
            return new CapabilitySnapshot(
                key, key, true, PremiumCapabilityOverrideState.Default, available, available ? null : "Not in the license.",
                available ? null : PremiumCapabilityUnavailableReason.NotInLicense);
        });
        return this._hosts[missingCapability] = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddChatSettingsServices().AddAiDefinitionServices();
            services.RemoveAll<IAiConnectionRepository>();
            services.AddSingleton(connections);
            services.RemoveAll<ILicensingCapabilityService>();
            services.AddSingleton(licensing);
        }));
    }

    private HttpClient ClientFor(Guid userId, string missingCapability = "")
    {
        var http = this.Host(missingCapability).CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, AppUserRole.User));
        return http;
    }

    private sealed record Scenario(Guid Tenant, string ClientUrl, string TenantUrl, Guid User, Guid Administrator, Guid TenantAdministrator);
}
