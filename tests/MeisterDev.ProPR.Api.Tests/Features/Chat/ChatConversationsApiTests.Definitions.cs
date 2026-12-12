// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>The instructions, skills and agents that a member reads and selects for a message.</summary>
public sealed partial class ChatConversationsApiTests
{
    [Fact]
    public async Task AMemberReadsTheDefinitionsThatApply_AndAViewerOrAStrangerDoesNot()
    {
        var scenario = await this.ScenarioAsync();
        var applied = await this.DefineAsync(scenario, AiDefinitionKind.Instruction, "Tone");
        var disabled = await this.DefineAsync(scenario, AiDefinitionKind.Instruction, "Old tone", enabled: false);
        using var user = this.ClientFor(scenario.User, AppUserRole.User);
        using var viewer = this.ClientFor(await this.MemberAsync(scenario, ClientRole.ClientViewer), AppUserRole.User);
        using var stranger = this.ClientFor((await this.ScenarioAsync()).User, AppUserRole.User);
        using var anonymous = this.Host().CreateClient();
        var url = $"/clients/{scenario.Client}/chat/definitions";

        var read = await user.GetAsync($"{url}/{applied}");
        var listed = await ReadAsync(await user.GetAsync($"/clients/{scenario.Client}/chat/availability"));

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("Text of Tone", (await ReadAsync(read)).GetProperty("content").GetProperty("text").GetString());
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync($"{url}/{BuiltInSkills.PrepareReviewId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"{url}/{disabled}")).StatusCode);
        var refused = await viewer.GetAsync($"{url}/{applied}");
        Assert.Equal((HttpStatusCode.Forbidden, "chat_role"), (refused.StatusCode, (await ReadAsync(refused)).GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"{url}/{applied}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{url}/{applied}")).StatusCode);
        var definitions = listed.GetProperty("definitions");
        Assert.Equal("Tone", Assert.Single(definitions.GetProperty("instructions").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(2, definitions.GetProperty("skills").GetArrayLength());
    }

    [Fact]
    public async Task AMessageShowsItsAgentAndItsSkillLater_AndAnUnknownOneIsRefused()
    {
        var scenario = await this.ScenarioAsync();
        var agent = await this.DefineAsync(scenario, AiDefinitionKind.Agent, "Reviewer");
        using var user = this.ClientFor(scenario.User, AppUserRole.User, aiChat: true);
        var url = await NewConversationAsync(user, scenario);

        var unknownAgent = await user.PostAsJsonAsync($"{url}/messages", new { text = "Check this.", agentId = Guid.NewGuid() });
        var unknownSkill = await user.PostAsJsonAsync($"{url}/messages", new { text = "Check this.", skillId = agent });
        var sent = await user.PostAsJsonAsync($"{url}/messages", new { text = "Check this.", agentId = agent, skillId = BuiltInSkills.PrepareReviewId });

        Assert.Equal(
            (HttpStatusCode.Conflict, "agent_not_available"), (unknownAgent.StatusCode, (await ReadAsync(unknownAgent)).GetProperty("code").GetString()));
        Assert.Equal(
            (HttpStatusCode.Conflict, "skill_not_available"), (unknownSkill.StatusCode, (await ReadAsync(unknownSkill)).GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var detail = await ReadAsync(await user.GetAsync(url));
        Assert.Equal(agent, detail.GetProperty("conversation").GetProperty("lastAgentId").GetGuid());
        var message = Assert.Single(detail.GetProperty("messages").EnumerateArray());
        Assert.Equal("Reviewer", message.GetProperty("agent").GetProperty("name").GetString());
        Assert.Equal("Prepare a review", message.GetProperty("skill").GetProperty("name").GetString());
    }

    private async Task<Guid> DefineAsync(Scenario scenario, AiDefinitionKind kind, string name, bool enabled = true)
    {
        using var scope = this.Host().Services.CreateScope();
        var agent = kind == AiDefinitionKind.Agent
            ? new AiAgentSettings([ChatToolGroup.PullRequests], AiAgentSkillMode.All, [], null, null)
            : null;
        var (_, id) = await scope.ServiceProvider.GetRequiredService<IAiDefinitionStore>().CreateAsync(
            new AiDefinitionWrite(
                new AiDefinitionOwner(scenario.Tenant, scenario.Client, "Acme client"),
                kind,
                enabled,
                new AiDefinitionContent(name, "Description", $"Text of {name}", [], agent, []),
                1,
                null));
        return id!.Value;
    }
}
