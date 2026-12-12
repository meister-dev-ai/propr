// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>
///     The chat availability, the chat settings and the chat permission of tenant connections over HTTP. The AI connections
///     are substitutes: the client has one active connection with a verified model that supports tool calls, and the scope
///     guard accepts every connection. The installation allows chat by default.
/// </summary>
public sealed partial class ChatSettingsApiTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private WebApplicationFactory<Program>? _host;

    private readonly AiConfiguredModelDto _model = new(
        Guid.NewGuid(),
        "gpt-chat",
        "gpt-chat",
        [AiOperationKind.Chat],
        [ProviderDeclaredProtocolModes.Auto],
        SupportsToolUse: true);

    [Fact]
    public async Task EachEndpointRefusesACallerBelowItsRole()
    {
        var scenario = await this.ScenarioAsync();
        var outsider = await factory.SeedUserAsync($"outsider-{Guid.NewGuid():N}", AppUserRole.User);
        using var anonymous = this.Host().CreateClient();
        using var outsiderHttp = this.ClientFor(outsider, AppUserRole.User);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/clients/{scenario.Client}/chat/availability")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsiderHttp.GetAsync($"/clients/{scenario.Client}/chat/availability")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync($"/clients/{scenario.Client}/chat/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync($"/clients/{scenario.Client}/chat/settings", this.Body(true))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await user.PutAsJsonAsync($"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use", new { allowed = true })).StatusCode);
    }

    [Fact]
    public async Task AClientViewerReadsChatRole_AndAClientUserReadsNoChatModelUntilTheAdministratorSelectsOne()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await this.MemberAsync(scenario, ClientRole.ClientViewer);
        using var viewerHttp = this.ClientFor(viewer, AppUserRole.User);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);

        Assert.Equal(
            "chat_role", (await ReadAsync(await viewerHttp.GetAsync($"/clients/{scenario.Client}/chat/availability"))).GetProperty("code").GetString());
        Assert.Equal("no_chat_model", (await ReadAsync(await user.GetAsync($"/clients/{scenario.Client}/chat/availability"))).GetProperty("code").GetString());

        var saved = await administrator.PutAsJsonAsync($"/clients/{scenario.Client}/chat/settings", this.Body(true));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var settings = await ReadAsync(saved);
        var candidate = Assert.Single(settings.GetProperty("models").EnumerateArray());
        Assert.True(candidate.GetProperty("selected").GetBoolean());
        Assert.True(candidate.GetProperty("isDefault").GetBoolean());

        // The client has no SCM scope, so the chat scope is empty once a model is selected.
        var availability = await ReadAsync(await user.GetAsync($"/clients/{scenario.Client}/chat/availability"));
        Assert.Equal("scope_empty", availability.GetProperty("code").GetString());
        Assert.Equal(this._model.Id, Assert.Single(availability.GetProperty("models").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(30, availability.GetProperty("retentionDays").GetInt32());

        var audit = await factory.AuditEntriesAsync(scenario.Tenant);
        var entry = Assert.Single(audit, item => item.EventType == "client.chat_settings.updated");
        Assert.Equal(scenario.Administrator, entry.ActorUserId);
    }

    // A platform administrator passes every role check of a request, and a tenant administrator holds an implied role in
    // every client of the tenant; both chat only through an own membership.
    [Fact]
    public async Task APlatformAdministratorOrTenantAdministratorWithoutAMembershipReadsMembershipRequired()
    {
        var scenario = await this.ScenarioAsync();
        var platformAdministrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        var tenantAdministrator = await factory.SeedUserAsync($"tenant-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, tenantAdministrator, TenantRole.TenantAdministrator);
        using var platform = this.ClientFor(platformAdministrator, AppUserRole.Admin);
        using var tenant = this.ClientFor(tenantAdministrator, AppUserRole.User);

        var platformAnswer = await platform.GetAsync($"/clients/{scenario.Client}/chat/availability");
        var tenantAnswer = await tenant.GetAsync($"/clients/{scenario.Client}/chat/availability");

        Assert.Equal(HttpStatusCode.OK, platformAnswer.StatusCode);
        Assert.Equal("membership_required", (await ReadAsync(platformAnswer)).GetProperty("code").GetString());
        Assert.Equal("membership_required", (await ReadAsync(tenantAnswer)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ProPRAnswersInvalidBodiesWith400()
    {
        var scenario = await this.ScenarioAsync();
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/settings";

        var noDefault = await administrator.PutAsJsonAsync(url, this.Body(false));
        var noScope = await administrator.PutAsJsonAsync(url, new { models = Array.Empty<object>() });
        var unknownMode = await administrator.PutAsJsonAsync(
            url,
            new
            {
                models = Array.Empty<object>(),
                scope = new { scmScopeMode = "some", scmScopes = Array.Empty<object>(), proCursorSourceMode = "all", proCursorSourceIds = Array.Empty<Guid>() }
            });
        var unknownScope = await administrator.PutAsJsonAsync(
            url,
            new
            {
                models = Array.Empty<object>(),
                scope = new
                {
                    scmScopeMode = "selected",
                    scmScopes = new[] { new { scopeId = Guid.NewGuid(), repositories = Array.Empty<object>() } },
                    proCursorSourceMode = "all",
                    proCursorSourceIds = Array.Empty<Guid>(),
                },
            });
        using var tenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User);
        var noAllowed = await tenantAdministrator.PutAsJsonAsync(
            $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use",
            new { });

        Assert.Equal(HttpStatusCode.BadRequest, noDefault.StatusCode);
        Assert.Equal("Exactly one chat model must be the default.", (await ReadAsync(noDefault)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, noScope.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownMode.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownScope.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noAllowed.StatusCode);
    }

    // A body that the model binding cannot read gets the same 400 shape as every other invalid request: an error that
    // names the field, and no validation problem document.
    [Fact]
    public async Task ABodyThatCannotBeReadIsAnsweredWithTheChatErrorShape()
    {
        var scenario = await this.ScenarioAsync();
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);
        using var tenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User);

        var unknownMode = await administrator.PutAsJsonAsync(
            $"/clients/{scenario.Client}/chat/settings",
            new { models = Array.Empty<object>(), scope = new { scmScopeMode = "some", proCursorSourceMode = "all" } });
        var wrongType = await tenantAdministrator.PutAsJsonAsync(
            $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use",
            new { allowed = "sometimes" });

        foreach (var response in new[] { unknownMode, wrongType })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await ReadAsync(response);
            Assert.StartsWith("The request body cannot be read.", body.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.False(body.TryGetProperty("errors", out _));
        }

        Assert.Contains("scope.scmScopeMode", (await ReadAsync(unknownMode)).GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Contains("allowed", (await ReadAsync(wrongType)).GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // A missing mode would otherwise be read as all and widen the scope; a null model entry and a number outside the
    // defined modes are refused as well. None of them changes the stored settings.
    [Fact]
    public async Task AMissingModeANullModelEntryAndAnUndefinedModeAreRefused()
    {
        var scenario = await this.ScenarioAsync();
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/settings";

        var noScmMode = await administrator.PutAsJsonAsync(
            url,
            new { models = Array.Empty<object>(), scope = new { proCursorSourceMode = "all" } });
        var noSourceMode = await administrator.PutAsJsonAsync(
            url,
            new { models = Array.Empty<object>(), scope = new { scmScopeMode = "all" } });
        var nullModel = await administrator.PutAsJsonAsync(
            url,
            new { models = new object?[] { null }, scope = new { scmScopeMode = "all", proCursorSourceMode = "all" } });
        var numericMode = await administrator.PutAsJsonAsync(
            url,
            new { models = Array.Empty<object>(), scope = new { scmScopeMode = 5, proCursorSourceMode = "all" } });

        Assert.Equal(HttpStatusCode.BadRequest, noScmMode.StatusCode);
        Assert.Equal("scope.scmScopeMode is required: all or selected.", (await ReadAsync(noScmMode)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, noSourceMode.StatusCode);
        Assert.Equal("scope.proCursorSourceMode is required: all, selected or none.", (await ReadAsync(noSourceMode)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, nullModel.StatusCode);
        Assert.False(string.IsNullOrEmpty((await ReadAsync(nullModel)).GetProperty("error").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, numericMode.StatusCode);
        Assert.False(string.IsNullOrEmpty((await ReadAsync(numericMode)).GetProperty("error").GetString()));
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), item => item.EventType == "client.chat_settings.updated");
    }

    // A tenant administrator changes the policy of the tenant through the tenant administration. Each change decides the
    // availability at once, and the stored chat models stay, so allowing chat again restores the previous selection.
    [Fact]
    public async Task ThePolicyTransitionsOfTheTenantDecideTheAvailabilityAndKeepTheStoredModels()
    {
        var scenario = await this.ScenarioAsync();
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        using var tenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User);
        var availabilityUrl = $"/clients/{scenario.Client}/chat/availability";
        Assert.Equal(HttpStatusCode.OK, (await administrator.PutAsJsonAsync($"/clients/{scenario.Client}/chat/settings", this.Body(true))).StatusCode);

        // The installation allows chat by default, so a tenant without a stated policy allows it.
        var installationDefault = await ReadAsync(await user.GetAsync(availabilityUrl));
        Assert.Equal("scope_empty", installationDefault.GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.OK, (await this.PatchTenantAsync(tenantAdministrator, scenario.Tenant, "forbidden")).StatusCode);
        var forbidden = await ReadAsync(await user.GetAsync(availabilityUrl));
        Assert.Equal("chat_disabled", forbidden.GetProperty("code").GetString());
        Assert.Empty(forbidden.GetProperty("models").EnumerateArray());
        var settings = await ReadAsync(await administrator.GetAsync($"/clients/{scenario.Client}/chat/settings"));
        Assert.False(settings.GetProperty("chatAllowed").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await this.PatchTenantAsync(tenantAdministrator, scenario.Tenant, "allowed")).StatusCode);
        var allowed = await ReadAsync(await user.GetAsync(availabilityUrl));
        Assert.Equal("scope_empty", allowed.GetProperty("code").GetString());
        Assert.Equal(this._model.Id, Assert.Single(allowed.GetProperty("models").EnumerateArray()).GetProperty("id").GetGuid());

        Assert.Equal(HttpStatusCode.OK, (await this.PatchTenantAsync(tenantAdministrator, scenario.Tenant, "installationDefault")).StatusCode);
        var back = await ReadAsync(await user.GetAsync(availabilityUrl));
        Assert.Equal("scope_empty", back.GetProperty("code").GetString());
        Assert.Equal(this._model.Id, Assert.Single(back.GetProperty("models").EnumerateArray()).GetProperty("id").GetGuid());
    }

    // A tenant machine credential acts for no user, so it has no chat and cannot change the chat settings.
    [Fact]
    public async Task ATenantMachineCredentialIsRefusedByEveryChatEndpoint()
    {
        var scenario = await this.ScenarioAsync();
        var token = await factory.IssueMachineTokenAsync(scenario.Tenant);
        using var machine = this.Host().CreateClient();
        machine.DefaultRequestHeaders.Add("X-Tenant-Machine-Token", token);

        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync($"/clients/{scenario.Client}/chat/availability")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync($"/clients/{scenario.Client}/chat/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.PutAsJsonAsync($"/clients/{scenario.Client}/chat/settings", this.Body(true))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await machine.PutAsJsonAsync(
                $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use", new { allowed = true })).StatusCode);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), item => item.EventType == "client.chat_settings.updated");
    }

    // A tenant administrator holds an implied role in every client of the tenant. An own membership in another client of
    // the tenant does not give chat in this client.
    [Fact]
    public async Task AMembershipInAnotherClientOfTheTenantDoesNotCount()
    {
        var scenario = await this.ScenarioAsync();
        var otherClient = await factory.SeedClientAsync(scenario.Tenant, "Other client");
        await this.GrantAsync(scenario.TenantAdministrator, otherClient, ClientRole.ClientUser);
        using var tenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User);

        var answer = await tenantAdministrator.GetAsync($"/clients/{scenario.Client}/chat/availability");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("membership_required", (await ReadAsync(answer)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ATenantThatForbidsChatAnswersChatDisabled_AndRefusesTheReplacement()
    {
        var scenario = await this.ScenarioAsync(ChatPolicy.Forbidden);
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.User);

        var availability = await ReadAsync(await administrator.GetAsync($"/clients/{scenario.Client}/chat/availability"));
        var replaced = await administrator.PutAsJsonAsync($"/clients/{scenario.Client}/chat/settings", this.Body(true));
        var settings = await ReadAsync(await administrator.GetAsync($"/clients/{scenario.Client}/chat/settings"));

        Assert.Equal("chat_disabled", availability.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, replaced.StatusCode);
        Assert.Equal("chat_disabled", (await ReadAsync(replaced)).GetProperty("code").GetString());
        Assert.False(settings.GetProperty("chatAllowed").GetBoolean());
        Assert.Equal("forbidden", settings.GetProperty("tenantPolicy").GetString());
        Assert.Empty(settings.GetProperty("models").EnumerateArray());
    }

    [Fact]
    public async Task ATenantAdministratorAllowsChatOnATenantConnection_AndCannotReachAConnectionOfAnotherTenant()
    {
        var scenario = await this.ScenarioAsync();
        var other = await this.ScenarioAsync();
        using var tenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User);

        var allowed = await tenantAdministrator.PutAsJsonAsync(
            $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use",
            new { allowed = true });
        var foreign = await tenantAdministrator.PutAsJsonAsync(
            $"/tenants/{scenario.Tenant}/ai-connections/{other.TenantConnection}/chat-use",
            new { allowed = true });

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True((await ReadAsync(allowed)).GetProperty("allowed").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        Assert.True((await db.AiConnectionProfiles.AsNoTracking().SingleAsync(row => row.Id == scenario.TenantConnection)).ChatUseAllowed);
        Assert.False((await db.AiConnectionProfiles.AsNoTracking().SingleAsync(row => row.Id == other.TenantConnection)).ChatUseAllowed);
        var entry = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), item => item.EventType == "ai.connection.chat_use_updated");
        Assert.Equal(scenario.TenantAdministrator, entry.ActorUserId);
    }

    private async Task<HttpResponseMessage> PatchTenantAsync(HttpClient http, Guid tenantId, string chatPolicy)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/admin/tenants/{tenantId}") { Content = JsonContent.Create(new { chatPolicy }) };
        return await http.SendAsync(request);
    }

    private object Body(bool isDefault) => new
    {
        models = new[] { new { configuredModelId = this._model.Id, isDefault, reasoningLevel = (string?)null } },
        scope = new { scmScopeMode = "all", scmScopes = Array.Empty<object>(), proCursorSourceMode = "none", proCursorSourceIds = Array.Empty<Guid>() },
    };

    private async Task<Scenario> ScenarioAsync(ChatPolicy policy = ChatPolicy.InstallationDefault)
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var client = await factory.SeedClientAsync(tenant, "Acme client");
        var tenantConnection = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            (await db.Tenants.SingleAsync(row => row.Id == tenant)).ChatPolicy = policy;
            db.AiConnectionProfiles.Add(
                new AiConnectionProfileRecord
                {
                    Id = tenantConnection,
                    TenantId = tenant,
                    DisplayName = "Tenant connection",
                    ProviderKind = "meisterdev/openAiCompatible",
                    BaseUrl = "https://ai.example.test/",
                    AuthMode = "meisterdev/openAiCompatible:ApiKey",
                    DiscoveryMode = "ManualOnly",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var now = DateTimeOffset.UtcNow;
        var connection = new AiConnectionDto(
            Guid.NewGuid(),
            client,
            "Client connection",
            "meisterdev/openAiCompatible",
            "https://ai.example.test/",
            "meisterdev/openAiCompatible:ApiKey",
            AiDiscoveryMode.ManualOnly,
            true,
            [this._model],
            [],
            new AiVerificationResultDto(AiVerificationStatus.Verified),
            now,
            now);
        this._connections.GetByClientAsync(client, Arg.Any<CancellationToken>()).Returns([connection]);
        this._connections.GetByTenantAsync(tenant, Arg.Any<CancellationToken>()).Returns([]);

        var user = await factory.SeedUserAsync($"user-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, user, TenantRole.TenantUser);
        await this.GrantAsync(user, client, ClientRole.ClientUser);
        var administrator = await factory.SeedUserAsync($"client-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, administrator, TenantRole.TenantUser);
        await this.GrantAsync(administrator, client, ClientRole.ClientAdministrator);
        var tenantAdministrator = await factory.SeedUserAsync($"tenant-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, tenantAdministrator, TenantRole.TenantAdministrator);
        return new Scenario(tenant, client, tenantConnection, user, administrator, tenantAdministrator);
    }

    private async Task<Guid> MemberAsync(Scenario scenario, ClientRole role)
    {
        var member = await factory.SeedUserAsync($"member-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, member, TenantRole.TenantUser);
        await this.GrantAsync(member, scenario.Client, role);
        return member;
    }

    private async Task GrantAsync(Guid userId, Guid clientId, ClientRole role)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.UserClientRoles.Add(
            new UserClientRoleRecord { Id = Guid.NewGuid(), UserId = userId, ClientId = clientId, Role = role, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    private WebApplicationFactory<Program> Host()
    {
        if (this._host is not null)
        {
            return this._host;
        }

        var guard = Substitute.For<IAiConnectionScopeGuard>();
        guard.ValidateAsync(Arg.Any<AiConnectionDto>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        guard.ValidateManyAsync(Arg.Any<IReadOnlyList<AiConnectionDto>>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<AiConnectionDto>>().Select(connection => connection.Id).ToHashSet());
        return this._host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CHAT_ALLOWED_BY_DEFAULT", "true");
            builder.ConfigureTestServices(services =>
            {
                services.AddChatSettingsServices();
                services.RemoveAll<IAiConnectionRepository>();
                services.AddSingleton(this._connections);
                services.RemoveAll<IAiConnectionScopeGuard>();
                services.AddSingleton(guard);
            });
        });
    }

    private HttpClient ClientFor(Guid userId, AppUserRole role)
    {
        var http = this.Host().CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, role));
        return http;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private sealed record Scenario(Guid Tenant, Guid Client, Guid TenantConnection, Guid User, Guid Administrator, Guid TenantAdministrator);
}
