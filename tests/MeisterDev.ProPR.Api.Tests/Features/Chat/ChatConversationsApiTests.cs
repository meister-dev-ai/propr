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
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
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
///     The conversation endpoints over HTTP. The client has one verified chat model, an SCM scope on a Forgejo connection
///     and a pull request list with pull request #1 of acme/shop. The installation allows chat by default.
/// </summary>
public sealed partial class ChatConversationsApiTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>, IDisposable
{
    private const string ForgejoHost = "https://forgejo.example.test";
    private const string UnlicensedMessage = "This installation's license does not cover the AI chat.";

    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly Dictionary<bool, WebApplicationFactory<Program>> _licensingHosts = [];
    private WebApplicationFactory<Program>? _host;

    private readonly AiConfiguredModelDto _model = new(
        Guid.NewGuid(),
        "gpt-chat",
        "gpt-chat",
        [AiOperationKind.Chat],
        [ProviderDeclaredProtocolModes.Auto],
        SupportsToolUse: true);

    // Each test builds its own hosts from the fixture, and every host watches the configuration files. The test disposes
    // its hosts at its end, so the hosts of earlier tests do not hold file watchers until the end of the class.
    public void Dispose()
    {
        this._otherHost?.Dispose();
        foreach (var host in this._licensingHosts.Values)
        {
            host.Dispose();
        }

        this._host?.Dispose();
    }

    [Fact]
    public async Task AUserCreatesListsReadsRenamesAndDeletesOwnConversations()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";

        var general = await user.PostAsJsonAsync(url, new { kind = "general" });
        var prChat = await user.PostAsJsonAsync(
            url,
            new { kind = "pullRequest", pullRequest = new { provider = "forgejo", host = ForgejoHost + "/", repository = "ACME/shop", number = 1 } });

        Assert.Equal(HttpStatusCode.Created, general.StatusCode);
        Assert.Equal(HttpStatusCode.Created, prChat.StatusCode);
        var generalId = (await ReadAsync(general)).GetProperty("id").GetGuid();

        // The Location header of the creation leads to the new conversation.
        var location = Assert.IsType<Uri>(general.Headers.Location);
        var followed = await user.GetAsync(location);
        Assert.Equal(HttpStatusCode.OK, followed.StatusCode);
        Assert.Equal(generalId, (await ReadAsync(followed)).GetProperty("conversation").GetProperty("id").GetGuid());
        var created = await ReadAsync(prChat);
        var prChatId = created.GetProperty("id").GetGuid();
        Assert.Equal("pullRequest", created.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("title").ValueKind);

        // The conversation stores the identity of the pull request list, not the spelling of the request.
        var pullRequest = created.GetProperty("pullRequest");
        Assert.Equal("forgejo", pullRequest.GetProperty("provider").GetString());
        Assert.Equal(ForgejoHost, pullRequest.GetProperty("hostBaseUrl").GetString());
        Assert.Equal("acme/shop", pullRequest.GetProperty("repositoryId").GetString());
        Assert.Equal(1, pullRequest.GetProperty("number").GetInt32());

        var listed = await ReadAsync(await user.GetAsync(url));
        Assert.Equal(new[] { prChatId, generalId }, listed.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        var ofPullRequest = await ReadAsync(await user.GetAsync($"{url}?provider=forgejo&host={ForgejoHost}&repository=acme/shop&number=1"));
        Assert.Equal(prChatId, Assert.Single(ofPullRequest.EnumerateArray()).GetProperty("id").GetGuid());
        var generalOnly = await ReadAsync(await user.GetAsync($"{url}?kind=general"));
        Assert.Equal(generalId, Assert.Single(generalOnly.EnumerateArray()).GetProperty("id").GetGuid());

        var renamed = await user.PatchAsJsonAsync($"{url}/{generalId}", new { title = "  Release\n notes " });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Release notes", (await ReadAsync(renamed)).GetProperty("title").GetString());

        var read = await user.GetAsync($"{url}/{generalId}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var detail = await ReadAsync(read);
        Assert.Equal("Release notes", detail.GetProperty("conversation").GetProperty("title").GetString());
        Assert.Empty(detail.GetProperty("messages").EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await user.DeleteAsync($"{url}/{generalId}")).StatusCode);
        var gone = await user.GetAsync($"{url}/{generalId}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("conversation_not_found", (await ReadAsync(gone)).GetProperty("code").GetString());
    }

    // The other user holds the role Client user in the same client, so every check up to the owner passes.
    [Fact]
    public async Task TheConversationOfAnotherUserIsNotFound()
    {
        var scenario = await this.ScenarioAsync();
        var other = await this.MemberAsync(scenario, ClientRole.ClientUser);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        using var otherHttp = this.ClientFor(other, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await user.PatchAsJsonAsync($"{url}/{id}", new { title = "Own title" })).StatusCode);

        var answers = new[]
        {
            await otherHttp.GetAsync($"{url}/{id}"),
            await otherHttp.PatchAsJsonAsync($"{url}/{id}", new { title = "Taken" }),
            await otherHttp.DeleteAsync($"{url}/{id}"),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Equal("conversation_not_found", (await ReadAsync(answer)).GetProperty("code").GetString());
        }

        // The refused rename and the refused deletion left the conversation as it was.
        Assert.Empty((await ReadAsync(await otherHttp.GetAsync(url))).EnumerateArray());
        var kept = await user.GetAsync($"{url}/{id}");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal("Own title", (await ReadAsync(kept)).GetProperty("conversation").GetProperty("title").GetString());
    }

    // Conversations whose last messages have the same time are all reached page by page, because the next page takes the
    // identifier of the last conversation of a page next to its time.
    [Fact]
    public async Task ThePagesReachEveryConversationAlsoWhenTheLastMessagesHaveTheSameTime()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var created = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            created.Add((await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid());
        }

        var time = DateTimeOffset.UtcNow.AddMinutes(-5);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            foreach (var record in db.ChatConversations.Where(conversation => created.Contains(conversation.Id)))
            {
                record.LastMessageAt = time;
            }

            await db.SaveChangesAsync();
        }

        var reached = new List<Guid>();
        var query = "?limit=1";
        for (var page = 0; page < created.Count + 1; page++)
        {
            var items = (await ReadAsync(await user.GetAsync(url + query))).EnumerateArray().ToList();
            if (items.Count == 0)
            {
                break;
            }

            var last = Assert.Single(items);
            reached.Add(last.GetProperty("id").GetGuid());
            query = $"?limit=1&before={Uri.EscapeDataString(last.GetProperty("lastMessageAt").GetString()!)}&beforeId={last.GetProperty("id").GetGuid()}";
        }

        Assert.Equal(created.OrderDescending(), reached);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.GetAsync($"{url}?beforeId={created[0]}")).StatusCode);
    }

    [Fact]
    public async Task EachEndpointRefusesACallerBelowItsRole()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await this.MemberAsync(scenario, ClientRole.ClientViewer);
        var outsider = await factory.SeedUserAsync($"outsider-{Guid.NewGuid():N}", AppUserRole.User);
        using var anonymous = this.Host().CreateClient();
        using var viewerHttp = this.ClientFor(viewer, AppUserRole.User);
        using var outsiderHttp = this.ClientFor(outsider, AppUserRole.User);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/clients/{scenario.Client}/chat/conversations")).StatusCode);
        foreach (var answer in await SendEachAsync(outsiderHttp, scenario.Client))
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        }

        foreach (var answer in await SendEachAsync(viewerHttp, scenario.Client))
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Equal("chat_role", (await ReadAsync(answer)).GetProperty("code").GetString());
        }
    }

    // Without the capability, each request has an unreadable body, so a check of the body before the license would answer
    // 400.
    [Fact]
    public async Task WithoutTheCapabilityEveryEndpointAnswersChatUnlicensed()
    {
        var scenario = await this.ScenarioAsync();
        using var unlicensed = this.ClientFor(scenario.User, AppUserRole.User, aiChat: false);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = Guid.NewGuid();

        var answers = new[]
        {
            await unlicensed.GetAsync($"{url}?limit=many"),
            await unlicensed.PostAsync(url, JsonContent.Create(new { kind = "other" })),
            await unlicensed.GetAsync($"{url}/{id}"),
            await unlicensed.PatchAsync($"{url}/{id}", JsonContent.Create(new { title = 42 })),
            await unlicensed.DeleteAsync($"{url}/{id}"),
            await unlicensed.DeleteAsync($"{url}/{id}/comments/{Guid.NewGuid()}"),
            await unlicensed.PostAsync($"{url}/{id}/messages", JsonContent.Create(new { text = 42 })),
            await unlicensed.PostAsync($"{url}/{id}/stop", null),
            await unlicensed.GetAsync($"{url}/{id}/turns/{Guid.NewGuid()}/events?after=many"),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            var body = await ReadAsync(answer);
            Assert.Equal("chat_unlicensed", body.GetProperty("code").GetString());
            Assert.Equal(UnlicensedMessage, body.GetProperty("error").GetString());
        }
    }

    // Without the capability, ProPR refuses the deletion and keeps the conversation, so the user reads it again once the
    // capability is back.
    [Fact]
    public async Task ARefusedDeletionWithoutTheCapabilityKeepsTheConversation()
    {
        var scenario = await this.ScenarioAsync();
        using var licensed = this.ClientFor(scenario.User, AppUserRole.User, aiChat: true);
        using var unlicensed = this.ClientFor(scenario.User, AppUserRole.User, aiChat: false);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await licensed.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await unlicensed.DeleteAsync($"{url}/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await licensed.GetAsync($"{url}/{id}")).StatusCode);
    }

    // A platform administrator passes the role check of a request. A conversation belongs to its user, so an elevation
    // opens none, and an administrator without an own membership reads membership_required on every endpoint.
    [Fact]
    public async Task APlatformAdministratorWithoutAMembershipReadsMembershipRequiredAlsoUnderAnElevation()
    {
        var scenario = await this.ScenarioAsync();
        var administrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        using var platform = this.ClientFor(administrator, AppUserRole.Admin);
        var started = await platform.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.Client, reason = "TICKET-7", durationMinutes = 10 });
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());

        foreach (var answer in await SendEachAsync(platform, scenario.Client))
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Equal("membership_required", (await ReadAsync(answer)).GetProperty("code").GetString());
        }
    }

    // A conversation belongs to its user. A platform administrator with an own membership in a client of a tenant uses
    // the own conversations like every other member, without an elevation: the administrator sends a message, stops the
    // turn and deletes the conversation, and ProPR records no content read for it. An elevation of another platform
    // administrator without a membership opens none of these conversations.
    [Fact]
    public async Task APlatformAdministratorWithAMembershipUsesOwnConversationsWithoutAnElevation()
    {
        var scenario = await this.ScenarioAsync();
        var administrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        await this.GrantAsync(administrator, scenario.Client, ClientRole.ClientUser);
        using var platform = this.ClientFor(administrator, AppUserRole.Admin);
        var url = $"/clients/{scenario.Client}/chat/conversations";

        var created = await platform.PostAsJsonAsync(url, new { kind = "general" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ReadAsync(created)).GetProperty("id").GetGuid();
        var listed = await platform.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Equal([id], (await ReadAsync(listed)).EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync($"{url}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await platform.PatchAsJsonAsync($"{url}/{id}", new { title = "Own title" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await platform.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Own question" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await platform.PostAsync($"{url}/{id}/stop", null)).StatusCode);

        var other = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        using var elevated = this.ClientFor(other, AppUserRole.Admin);
        var started = await elevated.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.Client, reason = "TICKET-8", durationMinutes = 10 });
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        var refused = await elevated.GetAsync($"{url}/{id}");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("membership_required", (await ReadAsync(refused)).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await platform.DeleteAsync($"{url}/{id}")).StatusCode);
        Assert.DoesNotContain(
            await factory.AuditEntriesAsync(scenario.Tenant),
            entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    [Fact]
    public async Task APrChatOfAPullRequestOutsideTheChatScopeIsRefused()
    {
        var scenario = await this.ScenarioAsync();
        await this.IndexAsync(scenario, "acme/billing", 1, enabledScope: false);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";

        // Pull request #2 is not in the list, and acme/billing lies under a disabled SCM scope. Both read the same.
        foreach (var (repository, number) in new[] { ("acme/shop", 2), ("acme/billing", 1) })
        {
            var answer = await user.PostAsJsonAsync(
                url,
                new { kind = "pullRequest", pullRequest = new { provider = "forgejo", host = ForgejoHost, repository, number } });
            Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
            Assert.Equal("pull_request_not_in_scope", (await ReadAsync(answer)).GetProperty("code").GetString());
        }

        Assert.Empty((await ReadAsync(await user.GetAsync(url))).EnumerateArray());
    }

    // The client has no chat model, so a new conversation is refused, and the list stays readable.
    [Fact]
    public async Task CreatingAConversationNeedsAChatModelAndTheListDoesNot()
    {
        var scenario = await this.ScenarioAsync(selectModel: false);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";

        var refused = await user.PostAsJsonAsync(url, new { kind = "general" });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("no_chat_model", (await ReadAsync(refused)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task ProPRAnswersInvalidRequestsWith400()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();

        var answers = new[]
        {
            await user.PostAsJsonAsync(url, new { }),
            await user.PostAsJsonAsync(url, new { kind = "other" }),
            await user.PostAsJsonAsync(url, new { kind = "pullRequest" }),
            await user.PostAsJsonAsync(
                url, new { kind = "pullRequest", pullRequest = new { provider = "forgejo", host = "forgejo", repository = "acme/shop", number = 1 } }),
            await user.PostAsJsonAsync(
                url, new { kind = "general", pullRequest = new { provider = "forgejo", host = ForgejoHost, repository = "acme/shop", number = 1 } }),
            await user.PostAsync(url, new StringContent("{", System.Text.Encoding.UTF8, "application/json")),
            await user.PatchAsJsonAsync($"{url}/{id}", new { title = " " }),
            await user.PatchAsJsonAsync($"{url}/{id}", new { title = new string('t', 201) }),
            await user.PatchAsJsonAsync($"{url}/{id}", new { }),
            await user.GetAsync($"{url}?limit=0"),
            await user.GetAsync($"{url}?limit=101"),
            await user.GetAsync($"{url}?limit=many"),
            await user.GetAsync($"{url}?provider=forgejo&number=1"),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            var body = await ReadAsync(answer);
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        }
    }

    // The test host runs no worker, so no model answers: the answer of the request shows that it does not wait for the
    // model, and the conversation shows the stored message and the queued turn.
    [Fact]
    public async Task AMessageIsAcceptedWith202WithTheIdsBeforeTheModelAnswers()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();

        var sent = await user.PostAsJsonAsync(
            $"{url}/{id}/messages",
            new { text = "Which pull requests are open?", modelId = this._model.Id, viewContext = new { tab = "overview" } });

        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var accepted = await ReadAsync(sent);
        var turnId = accepted.GetProperty("turnId").GetGuid();
        var userMessageId = accepted.GetProperty("userMessageId").GetGuid();
        Assert.Equal($"/clients/{scenario.Client}/chat/conversations/{id}/turns/{turnId}/events", accepted.GetProperty("eventsUrl").GetString());
        var detail = await ReadAsync(await user.GetAsync($"{url}/{id}"));
        var message = Assert.Single(detail.GetProperty("messages").EnumerateArray());
        Assert.Equal(userMessageId, message.GetProperty("id").GetGuid());
        Assert.Equal(turnId, message.GetProperty("turnId").GetGuid());
        Assert.Equal("Which pull requests are open?", message.GetProperty("text").GetString());
        Assert.Equal("overview", message.GetProperty("viewContext").GetProperty("tab").GetString());
        var running = detail.GetProperty("conversation").GetProperty("runningTurn");
        Assert.Equal(turnId, running.GetProperty("id").GetGuid());
        Assert.Equal("queued", running.GetProperty("status").GetString());
        Assert.Equal(1, running.GetProperty("lastEventSequence").GetInt32());
        Assert.Equal("Which pull requests are open?", detail.GetProperty("conversation").GetProperty("title").GetString());

        var listed = Assert.Single((await ReadAsync(await user.GetAsync($"{url}?running=true"))).EnumerateArray());
        Assert.Equal(turnId, listed.GetProperty("runningTurn").GetProperty("id").GetGuid());
        Assert.Empty((await ReadAsync(await user.GetAsync($"{url}?running=false"))).EnumerateArray());
    }

    // The test host runs no worker, so the first turn stays queued unless the test moves it to running under a lease.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageWhileATurnIsQueuedOrRunningGetsTurnRunning(bool running)
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        var first = await user.PostAsJsonAsync($"{url}/{id}/messages", new { text = "First" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var turnId = (await ReadAsync(first)).GetProperty("turnId").GetGuid();
        if (running)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            var turn = await db.ChatTurns.SingleAsync(row => row.Id == turnId);
            turn.Status = ChatTurnStatus.Running;
            turn.LeaseOwner = "host-a:1";
            turn.LeaseGeneration = 1;
            turn.LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30);
            turn.StartedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var detail = await ReadAsync(await user.GetAsync($"{url}/{id}"));
        Assert.Equal(running ? "running" : "queued", detail.GetProperty("conversation").GetProperty("runningTurn").GetProperty("status").GetString());
        var refused = await user.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Second" });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("turn_running", (await ReadAsync(refused)).GetProperty("code").GetString());
        Assert.Single((await ReadAsync(await user.GetAsync($"{url}/{id}"))).GetProperty("messages").EnumerateArray());
    }

    // A queued turn stops at once with a stopped answer, so the conversation accepts the next message.
    [Fact]
    public async Task TheStopAnswers202ForAnActiveTurnAnd204Otherwise()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await user.PostAsync($"{url}/{id}/stop", null)).StatusCode);
        var turnId = (await ReadAsync(await user.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Stop me" }))).GetProperty("turnId").GetGuid();

        var stopped = await user.PostAsync($"{url}/{id}/stop", null);

        Assert.Equal(HttpStatusCode.Accepted, stopped.StatusCode);
        Assert.Equal(turnId, (await ReadAsync(stopped)).GetProperty("turnId").GetGuid());
        var detail = await ReadAsync(await user.GetAsync($"{url}/{id}"));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("conversation").GetProperty("runningTurn").ValueKind);
        var messages = detail.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal("stopped", messages[1].GetProperty("status").GetString());
        Assert.Equal(turnId, messages[1].GetProperty("turnId").GetGuid());
        Assert.Equal(HttpStatusCode.NoContent, (await user.PostAsync($"{url}/{id}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await user.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Next" })).StatusCode);
    }

    [Fact]
    public async Task AMessageOrAStopInTheConversationOfAnotherUserIsNotFound()
    {
        var scenario = await this.ScenarioAsync();
        var other = await this.MemberAsync(scenario, ClientRole.ClientUser);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        using var otherHttp = this.ClientFor(other, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await user.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Mine" })).StatusCode);

        var answers = new[]
        {
            await otherHttp.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Taken" }),
            await otherHttp.PostAsync($"{url}/{id}/stop", null),
            await user.PostAsJsonAsync($"{url}/{Guid.NewGuid()}/messages", new { text = "Nowhere" }),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Equal("conversation_not_found", (await ReadAsync(answer)).GetProperty("code").GetString());
        }

        var running = (await ReadAsync(await user.GetAsync($"{url}/{id}"))).GetProperty("conversation").GetProperty("runningTurn");
        Assert.Equal("queued", running.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnInvalidMessageGetsMessageInvalid()
    {
        var scenario = await this.ScenarioAsync();
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var id = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        var messages = $"{url}/{id}/messages";

        var answers = new[]
        {
            await user.PostAsJsonAsync(messages, new { }),
            await user.PostAsJsonAsync(messages, new { text = " " }),
            await user.PostAsJsonAsync(messages, new { text = new string('t', 16_001) }),
            await user.PostAsJsonAsync(messages, new { text = "Hello", modelId = "gpt-chat" }),
            await user.PostAsJsonAsync(messages, new { text = "Hello", viewContext = new { tab = "changes", startLine = 3 } }),
            await user.PostAsync(messages, new StringContent("{", System.Text.Encoding.UTF8, "application/json")),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.Equal("message_invalid", (await ReadAsync(answer)).GetProperty("code").GetString());
        }

        Assert.Empty((await ReadAsync(await user.GetAsync($"{url}/{id}"))).GetProperty("messages").EnumerateArray());
    }

    private static async Task<HttpResponseMessage[]> SendEachAsync(HttpClient http, Guid clientId)
    {
        var url = $"/clients/{clientId}/chat/conversations";
        var id = Guid.NewGuid();
        return
        [
            await http.GetAsync(url),
            await http.PostAsJsonAsync(url, new { kind = "general" }),
            await http.GetAsync($"{url}/{id}"),
            await http.PatchAsJsonAsync($"{url}/{id}", new { title = "Title" }),
            await http.DeleteAsync($"{url}/{id}"),
            await http.DeleteAsync($"{url}/{id}/comments/{Guid.NewGuid()}"),
            await http.PostAsJsonAsync($"{url}/{id}/messages", new { text = "Hello" }),
            await http.PostAsync($"{url}/{id}/stop", null),
            await http.GetAsync($"{url}/{id}/turns/{Guid.NewGuid()}/events"),
        ];
    }

    private async Task<Scenario> ScenarioAsync(bool selectModel = true)
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var client = await factory.SeedClientAsync(tenant, "Acme client");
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
        var scenario = new Scenario(tenant, client, user, Guid.NewGuid());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.ClientScmConnections.Add(
                new ClientScmConnectionRecord
                {
                    Id = scenario.ScmConnection,
                    ClientId = client,
                    Provider = ScmProvider.Forgejo,
                    HostBaseUrl = ForgejoHost,
                    DisplayName = "Forgejo",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            if (selectModel)
            {
                db.ClientAiModelUses.Add(
                    new ClientAiModelUseRecord
                    {
                        Id = Guid.NewGuid(),
                        ClientId = client,
                        ConnectionId = connection.Id,
                        ConfiguredModelId = this._model.Id,
                        Use = ClientAiModelUse.Chat,
                        IsDefault = true,
                        UpdatedAt = now,
                    });
            }

            await db.SaveChangesAsync();
        }

        await this.IndexAsync(scenario, "acme/shop", 1, enabledScope: true);
        return scenario;
    }

    // Adds an SCM scope of the client's Forgejo connection and a source of the pull request list under it that lists the
    // pull request.
    private async Task IndexAsync(Scenario scenario, string repository, int number, bool enabledScope)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var now = DateTimeOffset.UtcNow;
        var scmScope = new ClientScmScopeRecord
        {
            Id = Guid.NewGuid(),
            ClientId = scenario.Client,
            ConnectionId = scenario.ScmConnection,
            ScopeType = "organization",
            ScopePath = "acme",
            DisplayName = "acme",
            IsEnabled = enabledScope,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var source = new PullRequestIndexSourceRecord
        {
            Id = Guid.NewGuid(),
            ClientId = scenario.Client,
            ConnectionId = scenario.ScmConnection,
            Provider = ScmProvider.Forgejo,
            HostBaseUrl = ForgejoHost,
            ProviderScopePath = "acme",
            ProviderProjectKey = "acme",
            RepositoryId = repository,
            DisplayPath = repository,
            CreatedAt = now,
            NextRefreshAt = now,
            ScopeIds = [scmScope.Id],
        };
        db.ClientScmScopes.Add(scmScope);
        db.PullRequestIndexSources.Add(source);
        db.PullRequestIndexEntries.Add(new PullRequestIndexEntryRecord { SourceId = source.Id, Number = number, Title = $"PR {number}" });
        await db.SaveChangesAsync();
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
                services.AddChatSettingsServices().AddChatConversationServices().AddChatTurnServices();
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

    // The host with the capability ai-chat available or not. The hosts share the database of the fixture.
    private HttpClient ClientFor(Guid userId, AppUserRole role, bool aiChat)
    {
        if (!this._licensingHosts.TryGetValue(aiChat, out var host))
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

        static bool IsAvailable(string key, bool aiChat) => aiChat || !string.Equals(key, PremiumCapabilityKey.AiChat, StringComparison.Ordinal);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private sealed record Scenario(Guid Tenant, Guid Client, Guid User, Guid ScmConnection);
}
