// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using Microsoft.Extensions.AI;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>The traces, the metrics and the audit event of a run.</summary>
public sealed partial class ChatTurnToolLoopTests
{
    private readonly List<ChatTurnAudit> _audits = [];

    [Fact]
    public async Task TheRunWritesASpanThatLinksToTheRequestAndHoldsASpanPerToolCall()
    {
        var spans = new List<Activity>();
        using var listener = Listen(spans);
        var request = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("One is open."));

        await this.RunAsync(Claim() with { TraceParent = $"00-{request.TraceId}-{request.SpanId}-01", ResumeCount = 1 });

        var turn = Assert.Single(spans, span => span.OperationName == "chat.turn");
        var link = Assert.Single(turn.Links).Context;
        Assert.Equal((request.TraceId, request.SpanId), (link.TraceId, link.SpanId));
        Assert.NotEqual(request.TraceId, turn.TraceId);
        Assert.Equal(
            new object?[] { "pull_request", 2, 1, 1, "completed" },
            Tags(turn, "chat.conversation.kind", "chat.turn.model_calls", "chat.turn.tool_calls", "chat.turn.resumes", "chat.turn.outcome"));
        var tool = Assert.Single(spans, span => span.OperationName == "chat.tool");
        Assert.Equal(turn.SpanId, tool.ParentSpanId);
        Assert.Equal(new object?[] { "lookup", "ok", 12 }, Tags(tool, "chat.tool.name", "chat.tool.outcome", "chat.tool.result_characters"));
    }

    [Fact]
    public async Task AFailedTurnMarksItsSpanWithTheCode()
    {
        var spans = new List<Activity>();
        using var listener = Listen(spans);

        // The model has no answer to give, so its client throws.
        await this.RunAsync(Claim());

        var turn = Assert.Single(spans);
        Assert.Equal((ActivityStatusCode.Error, ChatCodes.InternalError), (turn.Status, turn.StatusDescription));
        Assert.Equal(ChatCodes.InternalError, turn.GetTagItem("chat.turn.error_code"));
    }

    // A tool that the model invents is counted under one name, so the model cannot create a metric series per answer.
    [Fact]
    public async Task TheMetricsCountTheTurnItsToolsAndItsTimes()
    {
        using var measured = new ChatMeasurements();
        this._telemetry = measured.Telemetry;
        this._duringLookup = () =>
        {
            Assert.Equal(1, measured["meisterpropr_chat_turns_running"]);
            this._time.Advance(TimeSpan.FromSeconds(4));
        };
        var invented = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "invented")]));
        this._chat.Answers(Calls(null, ("c1", "shop")), invented, Text("Done."));

        await this.RunAsync(Claim() with { CreatedAt = this._time.GetUtcNow().AddSeconds(-3) });

        Assert.Equal(1, measured["meisterpropr_chat_turns_total:completed"]);
        Assert.Equal(1, measured["meisterpropr_chat_tool_calls_total:lookup,ok"]);
        Assert.Equal(1, measured["meisterpropr_chat_tool_calls_total:unknown,failed"]);
        Assert.Equal(4, measured["meisterpropr_chat_turn_duration_seconds:completed"]);
        Assert.Equal(3, measured["meisterpropr_chat_turn_queue_seconds"]);
        Assert.Equal(0, measured["meisterpropr_chat_turns_running"]);
    }

    // Only the first claim waited for the whole queue time of the turn.
    [Fact]
    public async Task ALaterClaimRecordsNoQueueTime()
    {
        using var measured = new ChatMeasurements();
        this._telemetry = measured.Telemetry;
        this._chat.Answers(Text("Done."));
        var claim = Claim();

        await this.RunAsync(claim with { Lease = claim.Lease with { Generation = 2 } });

        Assert.Null(measured["meisterpropr_chat_turn_queue_seconds"]);
    }

    // A model call sends the results of earlier turns again, so their repositories are part of the event. The refused call
    // of the earlier turn is not.
    [Fact]
    public async Task TheAuditEventNamesTheModelTheTotalsAndTheRepositoriesOfTheConversation()
    {
        this._options.MaxToolCallsPerTurn = 1;
        this.GivenMessages(
            Message(
                    Guid.NewGuid(),
                    ChatMessageRole.Tool,
                    new ChatMessageContent(ToolResult: new ChatToolResult("c0", "lookup", "data", "Read", Repositories: ["9", "17"]))) with
                {
                    TurnId = Guid.NewGuid()
                },
            Message(
                    Guid.NewGuid(),
                    ChatMessageRole.Tool,
                    new ChatMessageContent(ToolResult: new ChatToolResult("c0", "lookup", "no", "No", ChatToolOutcome.Refused))) with
                {
                    TurnId = Guid.NewGuid()
                },
            Message(UserMessageId, ChatMessageRole.User, new ChatMessageContent("What is open?")));
        this._chat.Answers(Calls(null, ("c1", "shop"), ("c2", "web")), Text("Done."));

        await this.RunAsync(Claim());

        var audit = Assert.Single(this._audits);
        Assert.Equal((UserId, ClientId, ConversationId, TurnId), (audit.UserId, audit.ClientId, audit.ConversationId, audit.TurnId));
        Assert.Equal((TurnModel, "completed", 1), (audit.Model, audit.Outcome, audit.RefusedToolCalls));
        Assert.Equal((2, 1, 20L, 10L), (audit.Totals.ModelCalls, audit.Totals.ToolCalls, audit.Totals.InputTokens, audit.Totals.OutputTokens));
        Assert.Equal(["17", "9"], audit.Repositories);
    }

    // The deletion of the conversation ends the run as a lost lease and removes the stored tool results.
    [Fact]
    public async Task ARunThatCalledTheModelAndLostTheTurnStillWritesTheAuditEvent()
    {
        using var lost = new CancellationTokenSource();
        this._duringLookup = () =>
        {
            if (this._lookups.Count == 2)
            {
                lost.Cancel();
            }
        };
        this._chat.Answers(Calls(null, ("c1", "shop")), Calls(null, ("c2", "web")), Text("Never asked."));

        var outcome = await this.RunAsync(Claim(), new ChatTurnRunSignals(lost.Token, CancellationToken.None, CancellationToken.None));

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, outcome);
        var audit = Assert.Single(this._audits);
        Assert.Equal((ChatTurnAudit.Lost, 2), (audit.Outcome, audit.Totals.ModelCalls));
        Assert.Equal(["17"], audit.Repositories);
    }

    // A stop that arrives before the store writes the end turns the completed turn into a stopped one.
    [Fact]
    public async Task TheAuditEventAndTheSpanHoldTheEndThatTheStoreWrote()
    {
        var spans = new List<Activity>();
        using var listener = Listen(spans);
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnEnd>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<ChatTurnEnd>(1) with { Status = ChatTurnStatus.Stopped, StopReason = ChatTurnStopReasons.User });
        this._chat.Answers(Text("Done."));

        await this.RunAsync(Claim());

        Assert.Equal("stopped", Assert.Single(this._audits).Outcome);
        Assert.Equal(new object?[] { "stopped", "user" }, Tags(Assert.Single(spans), "chat.turn.outcome", "chat.turn.stop_reason"));
    }

    // The totals of the database lack the first call. The limits and the audit event still count it.
    [Fact]
    public async Task ACallWhoseRecordFailedStaysInTheTotalsOfTheRun()
    {
        var attempts = 0;
        this._writer.RecordModelCallAsync(Arg.Any<ChatTurnModelCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts <= ChatTurnRunner.MaxRecordAttempts
                ? Task.FromException<ChatTurnTotals?>(new InvalidOperationException("database"))
                : Task.FromResult<ChatTurnTotals?>(new ChatTurnTotals(1, 1, 10, 5, 0.1m)));
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("Done."));

        await this.RunAsync(Claim());

        var totals = Assert.Single(this._audits).Totals;
        Assert.Equal((2, 20L, 10L), (totals.ModelCalls, totals.InputTokens, totals.OutputTokens));
    }

    [Fact]
    public async Task ARunThatLostTheTurnBeforeTheModelCallOrHandsItBackWritesNoAuditEvent()
    {
        using var stopping = new CancellationTokenSource();
        this._duringLookup = stopping.Cancel;
        this._chat.Answers(Calls(null, ("c1", "shop")), Text("Never asked."));
        Assert.Equal(
            ChatTurnRunOutcome.Interrupted,
            await this.RunAsync(Claim(), new ChatTurnRunSignals(CancellationToken.None, CancellationToken.None, stopping.Token)));

        this._writer.StartAsync(Arg.Any<ChatTurnClaim>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
        Assert.Equal(ChatTurnRunOutcome.LeaseLost, await this.RunAsync(Claim()));

        Assert.Empty(this._audits);
    }

    private IUserAccountAuditLog AuditLog()
    {
        var log = Substitute.For<IUserAccountAuditLog>();
        log.When(target => target.ChatTurnCompleted(Arg.Any<ChatTurnAudit>())).Do(call => this._audits.Add(call.Arg<ChatTurnAudit>()));
        return log;
    }

    private static object?[] Tags(Activity span, params string[] names) => [.. names.Select(span.GetTagItem)];

    // Other tests run turns at the same time, so the listener samples only the spans of the flow that created it.
    private static ActivityListener Listen(List<Activity> spans)
    {
        var flow = new AsyncLocal<bool> { Value = true };
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ChatTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => flow.Value ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
