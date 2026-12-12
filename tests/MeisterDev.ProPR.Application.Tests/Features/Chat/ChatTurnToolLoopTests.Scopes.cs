// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Extensibility.Execution;
using MeisterDev.ProPR.Infrastructure.AI;
using Microsoft.Extensions.AI;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The monthly caps and the execution authority during a run, with the decorators that the runtime puts around the chat
///     client. Each model call costs 1 USD.
/// </summary>
public sealed partial class ChatTurnToolLoopTests
{
    private static readonly ModelPricing OneDollarPerCall = new(125_000m, 0m, 0m, 0m);

    // The first call brings the spend of the client or the tenant from 9 to 10 USD, so the second call does not start. The
    // step of the first call stays stored.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AHardCapThatTheFirstCallReachesRefusesTheSecond(bool streaming, bool tenantCap)
    {
        this._streaming = streaming;
        this.GivenBudget(
            tenantCap ? BudgetCaps.None with { TenantMonthlyHardCapUsd = 10m } : BudgetCaps.None with { MonthlyHardCapUsd = 10m },
            9m);
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("Never asked."));

        await this.RunAsync(Claim());

        Assert.Single(this._chat.Requests);
        Assert.Single(this._steps);
        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Failed, ChatCodes.BudgetExhausted, ChatCodes.BudgetExhaustedMessage), (end.Status, end.ErrorCode, end.ErrorMessage));
        Assert.Null(this._budgetScopes.Current);
    }

    // The caps of a pull request and an increment bound the automatic work on a pull request and not the chat.
    [Fact]
    public async Task TheCapsOfAPullRequestAndAnIncrementDoNotApply()
    {
        this.GivenBudget(
            BudgetCaps.None with { PullRequestHardCapUsd = 0.5m, IncrementHardCapUsd = 0.5m, PullRequestSoftCapUsd = 0.5m, MonthlyHardCapUsd = 100m },
            9m);
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("Done."));

        await this.RunAsync(Claim());

        Assert.Equal(ChatTurnStatus.Completed, Assert.Single(this._ends).Status);
        Assert.DoesNotContain(this._events, written => written.Type == ChatTurnEventTypes.Notice);
    }

    // The soft cap is reached after the first call, so the notice stands before the second call, once, and the turn answers.
    [Fact]
    public async Task ASoftCapLeadsToOneNoticeAndTheAnswer()
    {
        this.GivenBudget(BudgetCaps.None with { MonthlySoftCapUsd = 10m }, 9m);
        this._chat.Answers(Calls(null, ("c1", "a")), Calls(null, ("c2", "b")), Text("Done."));

        await this.RunAsync(Claim());

        var notice = Assert.Single(this._events, written => written.Type == ChatTurnEventTypes.Notice);
        Assert.Equal(ChatCodes.BudgetSoftCap, Data(notice).GetProperty("code").GetString());
        Assert.InRange(
            this._events.IndexOf(notice),
            this._events.FindIndex(written => written.Type == ChatTurnEventTypes.ToolCompleted),
            this._events.FindLastIndex(written => written.Type == ChatTurnEventTypes.ToolStarted));
        Assert.Equal((ChatTurnStatus.Completed, "Done."), (this._ends[0].Status, this._ends[0].Text));
    }

    // The authority answers the usage of the first call with a stop. The tools of the step run, because they cost nothing,
    // and the next model call does not start.
    [Fact]
    public async Task AStopOfTheExecutionAuthorityEndsTheTurnBeforeItsNextModelCall()
    {
        var identities = new List<ExecutionIdentity>();
        this._admission.IsActive.Returns(true);
        var sink = Substitute.For<IExecutionUsageSink>();
        sink.IsActive.Returns(true);
        sink.When(target => target.RecordAsync(Arg.Any<AiCallUsage>(), Arg.Any<CancellationToken>())).Do(_ =>
        {
            var scope = this._executionScopes.Current!;
            Assert.Equal((TenantId, ClientId), (scope.TenantId, scope.ClientId));
            identities.Add(scope.Identity);
            scope.RequestStop("The plan allows no further answers.");
        });
        this._decorated = new ExecutionAuthorityChatClient(
            this._chat,
            this._executionScopes,
            sink,
            new ExecutionAuthorityConnection(TurnModel.ConnectionId, 1, ClientId, null, "openai", "model"),
            this._time);
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("Never asked."));

        await this.RunAsync(Claim());

        Assert.Equal([new ExecutionIdentity(ExecutionKind.ChatTurn, TurnId, 1)], identities);
        Assert.Single(this._chat.Requests);
        Assert.Single(this._steps);
        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Failed, ChatCodes.ExecutionStopped), (end.Status, end.ErrorCode));
        Assert.Equal($"{ChatCodes.ExecutionStoppedMessage} The plan allows no further answers.", end.ErrorMessage);
        Assert.Null(this._executionScopes.Current);
        await this._admission.DidNotReceive()
            .AdmitChatTurnAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ChatIndexedPullRequest?>(), Arg.Any<CancellationToken>());
    }

    private void GivenBudget(BudgetCaps caps, decimal spentUsd)
    {
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(caps);
        this._spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewSpendBaseline(Spend(spentUsd), Spend(spentUsd), Spend(spentUsd), Spend(spentUsd)));
        this._decorated = new BudgetEnforcingChatClient(this._chat, this._budgetScopes, OneDollarPerCall);

        static ReviewScopeSpend Spend(decimal usd) => new(usd, false);
    }
}
