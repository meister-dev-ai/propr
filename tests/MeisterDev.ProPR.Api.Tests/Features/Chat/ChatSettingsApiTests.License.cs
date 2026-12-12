// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Licensing.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>
///     The capability <c>ai-chat</c> gates the chat. A substitute capability service answers every capability as available,
///     and <c>ai-chat</c> as available or not as the test states, with the message of the capability catalog. Without the
///     capability, the availability answers <c>chat_unlicensed</c> for every caller, and every write of the chat settings
///     answers 409 with the premium payload before ProPR checks the content of the body. The chat settings of a client stay
///     readable, and a patch of a tenant without chat fields stays allowed.
/// </summary>
public sealed partial class ChatSettingsApiTests
{
    private static readonly string UnlicensedMessage =
        new StaticPremiumCapabilityCatalog().Get(PremiumCapabilityKey.AiChat)!.NotInLicenseMessage;

    private readonly Dictionary<bool, WebApplicationFactory<Program>> _licensingHosts = [];

    [Fact]
    public async Task WithoutTheCapability_TheAvailabilityAnswersChatUnlicensedForEveryCaller_WithoutModelsAndScope()
    {
        var scenario = await this.ScenarioAsync(ChatPolicy.Forbidden);
        var viewer = await this.MemberAsync(scenario, ClientRole.ClientViewer);
        var platformAdministrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        var url = $"/clients/{scenario.Client}/chat/availability";
        using var licensedUser = this.ClientFor(scenario.User, AppUserRole.User, aiChat: true);

        var answers = new List<HttpResponseMessage>();
        foreach (var (user, role) in new[] { (scenario.User, AppUserRole.User), (viewer, AppUserRole.User), (platformAdministrator, AppUserRole.Admin) })
        {
            using var http = this.ClientFor(user, role, aiChat: false);
            answers.Add(await http.GetAsync(url));
        }

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            var body = await ReadAsync(answer);
            Assert.False(body.GetProperty("available").GetBoolean());
            Assert.Equal("chat_unlicensed", body.GetProperty("code").GetString());
            Assert.Equal(UnlicensedMessage, body.GetProperty("message").GetString());
            Assert.Empty(body.GetProperty("models").EnumerateArray());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("scope").ValueKind);
        }

        Assert.Equal("chat_disabled", (await ReadAsync(await licensedUser.GetAsync(url))).GetProperty("code").GetString());
    }

    // The license comes before the content of the body, so a body that ProPR would refuse with 400 answers 409 as well.
    // The settings stored with the capability stay readable without it.
    [Fact]
    public async Task WithoutTheCapability_TheReplacementOfTheChatSettingsIs409_AndTheStoredSettingsStayReadable()
    {
        var scenario = await this.ScenarioAsync();
        using var licensed = this.ClientFor(scenario.Administrator, AppUserRole.User, aiChat: true);
        using var unlicensed = this.ClientFor(scenario.Administrator, AppUserRole.User, aiChat: false);
        var url = $"/clients/{scenario.Client}/chat/settings";

        var saved = await licensed.PutAsJsonAsync(url, this.Body(true));
        var emptied = await unlicensed.PutAsJsonAsync(url, new { models = Array.Empty<object>(), scope = AllScopes() });
        var invalid = await unlicensed.PutAsJsonAsync(url, this.Body(false));
        var read = await unlicensed.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        await AssertUnlicensedAsync(emptied);
        await AssertUnlicensedAsync(invalid);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var stored = Assert.Single((await ReadAsync(read)).GetProperty("models").EnumerateArray());
        Assert.Equal(this._model.Id, stored.GetProperty("configuredModelId").GetGuid());
        Assert.True(stored.GetProperty("selected").GetBoolean());
        Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), item => item.EventType == "client.chat_settings.updated");
    }

    [Fact]
    public async Task WithoutTheCapability_TheChatUseOfATenantConnectionIs409_AndTheConnectionKeepsItsValue()
    {
        var scenario = await this.ScenarioAsync();
        var other = await this.ScenarioAsync();
        using var unlicensed = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User, aiChat: false);
        using var licensed = this.ClientFor(other.TenantAdministrator, AppUserRole.User, aiChat: true);

        var refused = await unlicensed.PutAsJsonAsync(
            $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use", new { allowed = true });
        var withoutAllowed = await unlicensed.PutAsJsonAsync($"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use", new { });
        var allowed = await licensed.PutAsJsonAsync($"/tenants/{other.Tenant}/ai-connections/{other.TenantConnection}/chat-use", new { allowed = true });

        await AssertUnlicensedAsync(refused);
        await AssertUnlicensedAsync(withoutAllowed);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        Assert.False((await db.AiConnectionProfiles.AsNoTracking().SingleAsync(row => row.Id == scenario.TenantConnection)).ChatUseAllowed);
        Assert.True((await db.AiConnectionProfiles.AsNoTracking().SingleAsync(row => row.Id == other.TenantConnection)).ChatUseAllowed);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), item => item.EventType == "ai.connection.chat_use_updated");
    }

    // ProPR checks the role and the capability before the body, also for a body that the model binding cannot read. A
    // caller without the role gets 403 with or without the capability, an authorized caller without the capability gets
    // 409, and an authorized caller with the capability gets the 400 that lists the fields.
    [Fact]
    public async Task ABodyThatCannotBeRead_IsAnsweredAfterTheRoleAndTheCapability()
    {
        var scenario = await this.ScenarioAsync();
        var settingsUrl = $"/clients/{scenario.Client}/chat/settings";
        var chatUseUrl = $"/tenants/{scenario.Tenant}/ai-connections/{scenario.TenantConnection}/chat-use";
        var unreadableSettings = new { models = Array.Empty<object>(), scope = new { scmScopeMode = "some", proCursorSourceMode = "all" } };
        var unreadableChatUse = new { allowed = "sometimes" };

        foreach (var aiChat in new[] { true, false })
        {
            using var user = this.ClientFor(scenario.User, AppUserRole.User, aiChat);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(settingsUrl, unreadableSettings)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(chatUseUrl, unreadableChatUse)).StatusCode);
        }

        using var unlicensedAdministrator = this.ClientFor(scenario.Administrator, AppUserRole.User, aiChat: false);
        using var unlicensedTenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User, aiChat: false);
        await AssertUnlicensedAsync(await unlicensedAdministrator.PutAsJsonAsync(settingsUrl, unreadableSettings));
        await AssertUnlicensedAsync(await unlicensedTenantAdministrator.PutAsJsonAsync(chatUseUrl, unreadableChatUse));

        using var licensedAdministrator = this.ClientFor(scenario.Administrator, AppUserRole.User, aiChat: true);
        using var licensedTenantAdministrator = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User, aiChat: true);
        var settings = await licensedAdministrator.PutAsJsonAsync(settingsUrl, unreadableSettings);
        var chatUse = await licensedTenantAdministrator.PutAsJsonAsync(chatUseUrl, unreadableChatUse);

        Assert.Equal(HttpStatusCode.BadRequest, settings.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, chatUse.StatusCode);
        var settingsBody = await ReadAsync(settings);
        var chatUseBody = await ReadAsync(chatUse);
        Assert.Equal("The request body cannot be read. Check the fields: scope.scmScopeMode.", settingsBody.GetProperty("error").GetString());
        Assert.Equal("The request body cannot be read. Check the fields: allowed.", chatUseBody.GetProperty("error").GetString());
        Assert.False(settingsBody.TryGetProperty("errors", out _));
        Assert.False(chatUseBody.TryGetProperty("errors", out _));
    }

    // A patch that sets the chat policy or the retention period is refused as a whole and before the validation of its
    // values, so a display name in the same patch stays unchanged and a retention period outside the range answers 409 as
    // well. A patch without chat fields needs no capability.
    [Fact]
    public async Task WithoutTheCapability_ATenantPatchWithChatFieldsIs409_AndAPatchOfOtherFieldsSucceeds()
    {
        var scenario = await this.ScenarioAsync();
        using var unlicensed = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User, aiChat: false);
        using var licensed = this.ClientFor(scenario.TenantAdministrator, AppUserRole.User, aiChat: true);

        var before = await this.StoredTenantAsync(scenario.Tenant);
        var policy = await PatchTenantAsync(unlicensed, scenario.Tenant, new { chatPolicy = "allowed" });
        var retention = await PatchTenantAsync(unlicensed, scenario.Tenant, new { chatRetentionDays = 14 });
        var mixed = await PatchTenantAsync(unlicensed, scenario.Tenant, new { displayName = "Acme with chat", chatPolicy = "allowed" });
        var afterMixed = await this.StoredTenantAsync(scenario.Tenant);
        var outOfRange = await PatchTenantAsync(unlicensed, scenario.Tenant, new { chatRetentionDays = 366 });
        var displayName = await PatchTenantAsync(unlicensed, scenario.Tenant, new { displayName = "Acme renamed" });

        await AssertUnlicensedAsync(policy);
        await AssertUnlicensedAsync(retention);
        await AssertUnlicensedAsync(mixed);
        Assert.Equal(before.DisplayName, afterMixed.DisplayName);
        Assert.Equal(ChatPolicy.InstallationDefault, afterMixed.ChatPolicy);
        Assert.Null(afterMixed.ChatRetentionDays);
        Assert.Equal(before.UpdatedAt, afterMixed.UpdatedAt);
        await AssertUnlicensedAsync(outOfRange);
        Assert.Equal(HttpStatusCode.OK, displayName.StatusCode);
        Assert.Equal("Acme renamed", (await ReadAsync(displayName)).GetProperty("displayName").GetString());
        var renamed = await this.StoredTenantAsync(scenario.Tenant);
        Assert.Equal(ChatPolicy.InstallationDefault, renamed.ChatPolicy);
        Assert.Null(renamed.ChatRetentionDays);

        var allowed = await PatchTenantAsync(licensed, scenario.Tenant, new { chatPolicy = "allowed", chatRetentionDays = 14 });

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var tenant = await ReadAsync(allowed);
        Assert.Equal("allowed", tenant.GetProperty("chatPolicy").GetString());
        Assert.Equal(14, tenant.GetProperty("chatRetentionDays").GetInt32());
        var events = (await factory.AuditEntriesAsync(scenario.Tenant)).Select(item => item.EventType).ToList();
        Assert.Equal(1, events.Count(item => item == "tenant.chat_policy.updated"));
        Assert.Equal(1, events.Count(item => item == "tenant.chat_retention.updated"));
    }

    private static async Task<HttpResponseMessage> PatchTenantAsync(HttpClient http, Guid tenantId, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/admin/tenants/{tenantId}") { Content = JsonContent.Create(body) };
        return await http.SendAsync(request);
    }

    private static async Task AssertUnlicensedAsync(HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var body = await ReadAsync(answer);
        Assert.Equal("premium_feature_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(PremiumCapabilityKey.AiChat, body.GetProperty("feature").GetString());
        Assert.Equal(UnlicensedMessage, body.GetProperty("message").GetString());
        Assert.Equal("notInLicense", body.GetProperty("reason").GetString());
    }

    // Every other capability stays available, so multi-tenancy projects the tenant roles as the factory does.
    private static ILicensingCapabilityService Licensing(bool aiChat)
    {
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<bool>(IsAvailable(call.ArgAt<string>(0), aiChat)));
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var key = call.ArgAt<string>(0);
            var available = IsAvailable(key, aiChat);
            return new CapabilitySnapshot(
                key, key, true, PremiumCapabilityOverrideState.Default, available, available ? null : UnlicensedMessage,
                available ? null : PremiumCapabilityUnavailableReason.NotInLicense);
        });
        return licensing;

        static bool IsAvailable(string key, bool aiChat) => aiChat || !string.Equals(key, PremiumCapabilityKey.AiChat, StringComparison.Ordinal);
    }

    private static object AllScopes() =>
        new { scmScopeMode = "all", scmScopes = Array.Empty<object>(), proCursorSourceMode = "none", proCursorSourceIds = Array.Empty<Guid>() };

    // The host of the chat tests with the capability ai-chat available or not. The hosts share the database of the
    // fixture, so a test writes with one host and reads with the other.
    private HttpClient ClientFor(Guid userId, AppUserRole role, bool aiChat)
    {
        if (!this._licensingHosts.TryGetValue(aiChat, out var host))
        {
            var licensing = Licensing(aiChat);
            host = this.Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ILicensingCapabilityService>();
                services.AddSingleton(licensing);
            }));
            this._licensingHosts[aiChat] = host;
        }

        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, role));
        return http;
    }

    private async Task<TenantRecord> StoredTenantAsync(Guid tenantId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        return await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == tenantId);
    }
}
