// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>The message endpoint when the execution authority does not admit the turn or the monthly budget is used up.</summary>
public sealed partial class ChatConversationsApiTests
{
    [Fact]
    public async Task AHeldTurnAnswers503WithRetryAfterAndStoresNoMessage()
    {
        var scenario = await this.ScenarioAsync();
        await using var host = this.HostWith(
            Admission(ExecutionAdmissionResult.HoldUntil(DateTimeOffset.UtcNow.AddSeconds(90), "plan_busy", "The plan is busy.")));
        using var user = ClientOf(host, scenario.User);
        var url = await NewConversationAsync(user, scenario);

        var held = await user.PostAsJsonAsync($"{url}/messages", new { text = "What is open?" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, held.StatusCode);
        Assert.InRange(held.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 60, 90);
        var body = await ReadAsync(held);
        Assert.Equal(ChatCodes.AdmissionHeld, body.GetProperty("code").GetString());
        Assert.Equal("The plan is busy.", body.GetProperty("error").GetString());
        Assert.Empty((await ReadAsync(await user.GetAsync(url))).GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task ARefusedTurnAnswers409WithTheTextOfTheAuthority()
    {
        var scenario = await this.ScenarioAsync();
        await using var host = this.HostWith(Admission(ExecutionAdmissionResult.Refused("no_chat", "The plan has no chat.")));
        using var user = ClientOf(host, scenario.User);
        var url = await NewConversationAsync(user, scenario);

        var refused = await user.PostAsJsonAsync($"{url}/messages", new { text = "What is open?" });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await ReadAsync(refused);
        Assert.Equal((ChatCodes.ExecutionRefused, "The plan has no chat."), (body.GetProperty("code").GetString(), body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task AReachedHardCapAnswers409BudgetExhausted()
    {
        var scenario = await this.ScenarioAsync();
        var caps = Substitute.For<IBudgetCapsProvider>();
        caps.GetCapsAsync(scenario.Client, Arg.Any<CancellationToken>()).Returns(BudgetCaps.None with { MonthlyHardCapUsd = 5m });
        var spend = Substitute.For<IReviewSpendAccumulator>();
        var spent = new ReviewScopeSpend(5m, false);
        spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewSpendBaseline(spent, ReviewScopeSpend.None, ReviewScopeSpend.None, spent));
        await using var host = this.HostWith(services =>
        {
            services.RemoveAll<IBudgetCapsProvider>();
            services.AddSingleton(caps);
            services.RemoveAll<IReviewSpendAccumulator>();
            services.AddSingleton(spend);
        });
        using var user = ClientOf(host, scenario.User);
        var url = await NewConversationAsync(user, scenario);

        var refused = await user.PostAsJsonAsync($"{url}/messages", new { text = "What is open?" });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(ChatCodes.BudgetExhausted, (await ReadAsync(refused)).GetProperty("code").GetString());
    }

    private static Action<IServiceCollection> Admission(ExecutionAdmissionResult result)
    {
        var admission = Substitute.For<IExecutionAdmission>();
        admission.IsActive.Returns(true);
        admission.AdmitChatTurnAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ChatIndexedPullRequest?>(), Arg.Any<CancellationToken>()).Returns(result);
        return services =>
        {
            services.RemoveAll<IExecutionAdmission>();
            services.AddSingleton(admission);
        };
    }

    private WebApplicationFactory<Program> HostWith(Action<IServiceCollection> configure) =>
        this.Host().WithWebHostBuilder(builder => builder.ConfigureTestServices(configure));

    private HttpClient ClientOf(WebApplicationFactory<Program> host, Guid userId)
    {
        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, AppUserRole.User));
        return http;
    }

    // Returns the address of the new conversation.
    private static async Task<string> NewConversationAsync(HttpClient http, Scenario scenario)
    {
        var url = $"/clients/{scenario.Client}/chat/conversations";
        return $"{url}/{(await ReadAsync(await http.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid()}";
    }
}
