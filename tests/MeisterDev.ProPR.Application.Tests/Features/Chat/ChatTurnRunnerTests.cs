// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Runtime.CompilerServices;
using System.Text.Json;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Resilience;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The runner of a turn that the model answers without a tool call: the checks at the claim, the answer, the record of the model
///     call, the reasoning level, the limit of an assistant message, the failures of the provider, the signals that end a
///     run, the streaming with its fallback for drivers without streaming, and the estimated usage of a stream that ended
///     early.
/// </summary>
public sealed class ChatTurnRunnerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T08:00:00Z");
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ConversationId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid UserMessageId = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly ChatModelReference TurnModel = new(Guid.NewGuid(), Guid.NewGuid());

    // A run that does not end within this time does not react to its signal, and the bound turns the hang into a failure.
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(30);

    // The estimator counts 100 tokens for each of the 4 messages of the request and 7 tokens for this streamed text.
    private const string StreamedText = "The first part";

    // The clock stands still, so the batcher writes pending text only when an event is full or the run ends.
    private readonly FakeTimeProvider _time = new(Now);
    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetCapsProvider _caps = Substitute.For<IBudgetCapsProvider>();
    private readonly IReviewSpendAccumulator _spend = Substitute.For<IReviewSpendAccumulator>();
    private readonly IAiRuntimeResolver _runtimes = Substitute.For<IAiRuntimeResolver>();
    private readonly IResolvedAiChatRuntime _runtime = Substitute.For<IResolvedAiChatRuntime>();
    private readonly IChatClient _chat = Substitute.For<IChatClient>();
    private readonly IChatConversationStore _conversations = Substitute.For<IChatConversationStore>();
    private readonly IChatTurnEventWriter _writer = Substitute.For<IChatTurnEventWriter>();
    private readonly List<ChatTurnEnd> _ends = [];
    private readonly List<ChatTurnModelCall> _calls = [];
    private readonly List<IReadOnlyList<ChatTurnEventWrite>> _appended = [];
    private readonly IChatTokenEstimator _tokens = Substitute.For<IChatTokenEstimator>();
    private readonly IChatToolProvider _toolProvider = Substitute.For<IChatToolProvider>();
    private readonly DefinitionsFake _definitions = new();
    private bool _aiChat = true;

    public ChatTurnRunnerTests()
    {
        this._settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        this.GivenRole(ClientRole.ClientUser);
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(BudgetCaps.None);
        this._runtime.ChatClient.Returns(this._chat);
        var model = Model() with { InputCostPer1MUsd = 1m, OutputCostPer1MUsd = 2m };
        this._runtime.Model.Returns(model);
        this._runtime.Connection.Returns(ClientConnection(model));
        this._runtimes.ResolveChatRuntimeForUseAsync(
                ClientId,
                TurnModel.ConfiguredModelId,
                ClientAiModelUse.Chat,
                Arg.Any<AiReasoningLevelOverride?>(),
                Arg.Any<CancellationToken>())
            .Returns(this._runtime);
        this._conversations.GetAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(
                Conversation(
                    Message(Guid.NewGuid(), ChatMessageRole.User, "What is open?"),
                    Message(Guid.NewGuid(), ChatMessageRole.Assistant, "Two pull requests."),
                    Message(Guid.NewGuid(), ChatMessageRole.Assistant, null, ChatMessageStatus.Failed),
                    Message(UserMessageId, ChatMessageRole.User, "And which one is older?")));
        this._writer.StartAsync(Arg.Any<ChatTurnClaim>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Do<ChatTurnEnd>(this._ends.Add), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<ChatTurnEnd>(1));
        this._writer.RecordModelCallAsync(Arg.Do<ChatTurnModelCall>(this._calls.Add), Arg.Any<CancellationToken>()).Returns((ChatTurnTotals?)null);
        this._toolProvider.OpenAsync(Arg.Any<ChatToolContext>(), Arg.Any<CancellationToken>()).Returns(new ChatToolSet([], 0, null));
        this._writer.AppendAsync(
                Arg.Any<ChatTurnLease>(), Arg.Do<IReadOnlyList<ChatTurnEventWrite>>(events => this._appended.Add([.. events])), Arg.Any<CancellationToken>())
            .Returns(true);
        this._tokens.EstimateTokens(Arg.Any<string?>(), Arg.Any<string?>()).Returns(call => call.ArgAt<string?>(1) == StreamedText ? 7 : 100);
    }

    // The text of 4,000 characters goes out while the model streams, and the end writes the remaining 2,000 characters
    // before the usage and the final event.
    [Fact]
    public async Task ADriverWithStreamingWritesTheTextWhileTheModelStreams()
    {
        this.GivenStreaming(true);
        var textMissingBeforeLastUpdate = false;
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Stream(
                () => textMissingBeforeLastUpdate = this._ends.Count > 0 || this._appended.Count == 0,
                new ChatResponseUpdate(ChatRole.Assistant, new string('a', 3_000)),
                new ChatResponseUpdate(ChatRole.Assistant, new string('b', 3_000)),
                new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 500_000 })])));

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.False(textMissingBeforeLastUpdate);
        var streamed = Assert.Single(this._appended);
        Assert.Equal(new string('a', 3_000) + new string('b', 1_000), TextOf(Assert.Single(streamed)));
        var end = Assert.Single(this._ends);
        Assert.Equal(new string('a', 3_000) + new string('b', 3_000), end.Text);
        Assert.Equal(4_000, end.WrittenCharacters);
        Assert.Equal(new ChatTurnUsage(1_000_000, 500_000, 0, 0, 2m, false), end.CallUsage);
        var endEvents = ChatTurnEvents.ForEnd(end, new ChatTurnTotals(1, 0, 1_000_000, 500_000, 2m));
        Assert.Equal([ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Usage, ChatTurnEventTypes.Completed], endEvents.Select(e => e.Type));
        Assert.Equal(new string('b', 2_000), TextOf(endEvents[0]));
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
        var call = Assert.Single(this._calls);
        Assert.Equal((1_000_000L, 500_000L, false), (call.InputTokens, call.OutputTokens, call.CostIsApproximate));
    }

    // A driver without streaming refuses a streaming request, so the runner calls GetResponseAsync, and the end writes the
    // text of the model call as one event.
    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task ADriverWithoutStreamingLeadsToOneTextEventPerModelCall(bool? supportsStreaming)
    {
        if (supportsStreaming is { } flag)
        {
            this.GivenStreaming(flag);
        }

        this.GivenAnswer("The first one.");

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal(0, end.WrittenCharacters);
        var text = Assert.Single(ChatTurnEvents.ForEnd(end, ChatTurnTotals.None), e => e.Type == ChatTurnEventTypes.TextDelta);
        Assert.Equal("The first one.", TextOf(text));
        Assert.Empty(this._appended);
        this._chat.DidNotReceiveWithAnyArgs().GetStreamingResponseAsync(default!, default, default);
    }

    // The user sees the streamed text up to the stop, so the stopped message keeps it, and the end writes the part that
    // was still pending.
    [Fact]
    public async Task AStopDuringAStreamedAnswerStoresTheTextUpToTheStop()
    {
        this.GivenStreaming(true);
        using var stop = new CancellationTokenSource();
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => StreamUntilCancelled(call.ArgAt<CancellationToken>(2), stop, StreamedText));

        var outcome = await this.Sut().RunAsync(Claim(), Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnStatus.Stopped, end.Status);
        Assert.Equal(StreamedText, end.Text);
        Assert.Equal(0, end.WrittenCharacters);
        Assert.Equal(StreamedText, TextOf(ChatTurnEvents.ForEnd(end, ChatTurnTotals.None)[0]));
    }

    // The provider reports the usage at the end of the stream, so a stop before the end leaves the call without usage. The
    // record of the call carries the estimate of the request and the streamed text and marks it as estimated, and the
    // stopped answer and the event usage carry it with an approximate cost: 400 input tokens at 1 USD and 7 output tokens
    // at 2 USD per million tokens.
    [Fact]
    public async Task AStopDuringAStreamedAnswerRecordsAnEstimatedUsageWithAnApproximateCost()
    {
        this.GivenStreaming(true);
        using var stop = new CancellationTokenSource();
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => StreamUntilCancelled(call.ArgAt<CancellationToken>(2), stop, StreamedText));
        var claim = Claim();

        await this.Sut().RunAsync(claim, Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        var call = Assert.Single(this._calls);
        Assert.Equal(
            (claim.TurnId, 400L, 7L, (decimal?)0.000414m, true),
            (call.TurnId, call.InputTokens, call.OutputTokens, call.CostUsd, call.CostIsApproximate));
        var end = Assert.Single(this._ends);
        Assert.Equal(new ChatTurnUsage(400, 7, 0, 0, 0.000414m, CostIsApproximate: true), end.CallUsage);
        var usage = ChatTurnEvents.ForEnd(end, new ChatTurnTotals(1, 0, 400, 7, 0.000414m, CostIsApproximate: true))
            .Single(write => write.Type == ChatTurnEventTypes.Usage);
        using var data = JsonDocument.Parse(usage.Data);
        Assert.Equal(400, data.RootElement.GetProperty("inputTokens").GetInt64());
        Assert.Equal(7, data.RootElement.GetProperty("outputTokens").GetInt64());
        Assert.True(data.RootElement.GetProperty("costIsApproximate").GetBoolean());
    }

    // The call waits for the throttle of its connection when the user stops the turn, so the provider received no request
    // and the turn and the budget record none.
    [Fact]
    public async Task AStopBeforeTheCallIsSentRecordsNoModelCall()
    {
        this.GivenStreaming(true);
        using var stop = new CancellationTokenSource();
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Waiting(call.ArgAt<CancellationToken>(2)));

        var outcome = await this.Sut().RunAsync(Claim(), Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.Empty(this._calls);
        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Stopped, (ChatTurnUsage?)null), (end.Status, end.CallUsage));

        async IAsyncEnumerable<ChatResponseUpdate> Waiting([EnumeratorCancellation] CancellationToken token)
        {
            await stop.CancelAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException cancellation)
            {
                throw new ProviderCallNotSentException(cancellation);
            }

            yield break;
        }
    }

    // A lost lease and a stop of the instance write nothing more to the turn, but the provider charged the call, so the
    // record carries the estimate into the totals of the turn and the usage samples that the budget reads.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostLeaseOrAStopOfTheInstanceDuringAStreamedAnswerRecordsTheEstimate(bool leaseLost)
    {
        this.GivenStreaming(true);
        using var signal = new CancellationTokenSource();
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => StreamUntilCancelled(call.ArgAt<CancellationToken>(2), signal, StreamedText));

        var outcome = await this.Sut().RunAsync(Claim(), leaseLost ? Signals(leaseLost: signal.Token) : Signals(host: signal.Token)).WaitAsync(RunTimeout);

        Assert.Equal(leaseLost ? ChatTurnRunOutcome.LeaseLost : ChatTurnRunOutcome.Interrupted, outcome);
        Assert.Empty(this._ends);
        var call = Assert.Single(this._calls);
        Assert.Equal((400L, 7L, true), (call.InputTokens, call.OutputTokens, call.CostIsApproximate));
    }

    // A usage that the provider reported before the stop is the measured usage, so the runner records it without an
    // estimate.
    [Fact]
    public async Task AStopAfterTheProviderReportedTheUsageRecordsTheReportedUsage()
    {
        this.GivenStreaming(true);
        using var stop = new CancellationTokenSource();
        var reported = new UsageDetails { InputTokenCount = 30, OutputTokenCount = 5 };
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => StreamUntilCancelled(call.ArgAt<CancellationToken>(2), stop, StreamedText, reported));

        await this.Sut().RunAsync(Claim(), Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        Assert.Equal(new ChatTurnUsage(30, 5, 0, 0, 0.00004m, CostIsApproximate: false), Assert.Single(this._ends).CallUsage);
        Assert.False(Assert.Single(this._calls).CostIsApproximate);
        this._tokens.DidNotReceive().EstimateTokens(Arg.Any<string?>(), StreamedText);
    }

    // The provider charged the tokens of a streamed answer until its failure, so the turn fails and the record carries the
    // estimate of the request and the streamed text. A failure before the first text leaves nothing to record.
    [Theory]
    [InlineData("provider", true, ChatCodes.ModelUnavailable)]
    [InlineData("timeout", true, ChatCodes.ModelUnavailable)]
    [InlineData("other", true, ChatCodes.InternalError)]
    [InlineData("provider", false, ChatCodes.ModelUnavailable)]
    public async Task AFailureDuringAStreamedAnswerRecordsTheEstimateOfTheStreamedText(string failure, bool afterText, string code)
    {
        this.GivenStreaming(true);
        Exception thrown = failure switch
        {
            "provider" => new ProviderCallFailedException(new ProviderCallTarget("openai", "gpt-chat"), new ProviderFailureVerdict(true, "reset"), 1, null),
            "timeout" => new TaskCanceledException("timeout"),
            _ => new InvalidOperationException("stream"),
        };
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => StreamThatFails(thrown, afterText ? [new TextContent(StreamedText)] : []));

        var outcome = await this.Sut().RunAsync(Claim(), Signals()).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Failed, code), (end.Status, end.ErrorCode));
        if (!afterText)
        {
            Assert.Empty(this._calls);
            return;
        }

        var call = Assert.Single(this._calls);
        Assert.Equal((400L, 7L, true), (call.InputTokens, call.OutputTokens, call.CostIsApproximate));
    }

    // The end of the answer failed after the record of the call and after a stop of the user, so the run ends the turn as
    // stopped. Each record carries a new call id, so the stopped end keeps the recorded usage and records nothing more.
    [Fact]
    public async Task AFailedEndAfterAStopKeepsTheRecordedUsageAndRecordsTheCallOnce()
    {
        this.GivenStreaming(true);
        using var stop = new CancellationTokenSource();
        var ends = new List<ChatTurnEnd>();
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Stream(
                () => { },
                new ChatResponseUpdate(ChatRole.Assistant, StreamedText),
                new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 30, OutputTokenCount = 5 })])));
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnEnd>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ends.Add(call.ArgAt<ChatTurnEnd>(1));
                if (ends.Count > 1)
                {
                    return ends[1];
                }

                stop.Cancel();
                throw new InvalidOperationException("database");
            });

        var outcome = await this.Sut().RunAsync(Claim(), Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.Equal([ChatTurnStatus.Completed, ChatTurnStatus.Stopped], ends.Select(end => end.Status));
        Assert.Equal(new ChatTurnUsage(30, 5, 0, 0, 0.00004m, CostIsApproximate: false), ends[1].CallUsage);
        Assert.Single(this._calls);
    }

    // The provider charges the output of a tool call as it charges text.
    [Fact]
    public async Task AFailureAfterAStreamedToolCallRecordsTheCall()
    {
        this.GivenStreaming(true);
        var failure = new ProviderCallFailedException(new ProviderCallTarget("openai", "gpt-chat"), new ProviderFailureVerdict(true, "reset"), 1, null);
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => StreamThatFails(failure, new FunctionCallContent("c1", "lookup")));

        await this.Sut().RunAsync(Claim(), Signals()).WaitAsync(RunTimeout);

        var call = Assert.Single(this._calls);
        Assert.Equal((400L, true), (call.InputTokens, call.CostIsApproximate));
    }

    [Fact]
    public async Task ALostLeaseDuringAStreamedAnswerEndsTheRunWithoutTheEndAndRecordsTheEstimate()
    {
        this.GivenStreaming(true);
        this._writer.AppendAsync(Arg.Any<ChatTurnLease>(), Arg.Any<IReadOnlyList<ChatTurnEventWrite>>(), Arg.Any<CancellationToken>()).Returns(false);
        this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Stream(() => { }, new ChatResponseUpdate(ChatRole.Assistant, new string('a', 4_000))));

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, outcome);
        Assert.Empty(this._ends);
        var call = Assert.Single(this._calls);
        Assert.Equal((400L, 100L, true), (call.InputTokens, call.OutputTokens, call.CostIsApproximate));
    }

    // The system prompt comes first with its fixed first line, then the earlier messages with text, and the message of the
    // turn last; the failed answer without text stays out.
    [Fact]
    public async Task TheRunnerAnswersWithOneModelCallAndStoresTheAnswerWithItsUsage()
    {
        IList<ChatMessage>? sent = null;
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "The first one."))
        {
            Usage = new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 500_000 },
        };
        this._chat.GetResponseAsync(Arg.Do<IEnumerable<ChatMessage>>(messages => sent = [.. messages]), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(response);
        var claim = Claim();

        var outcome = await this.Sut().RunAsync(claim, Signals());

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.NotNull(sent);
        Assert.Equal(ChatRole.System, sent![0].Role);
        Assert.StartsWith(ChatSystemPrompt.FirstLine + "\n", sent[0].Text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(new[] { "What is open?", "Two pull requests.", "And which one is older?" }, sent.Skip(1).Select(message => message.Text));
        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnStatus.Completed, end.Status);
        Assert.Equal("The first one.", end.Text);
        Assert.Null(end.Limit);
        Assert.Equal(1_000_000, end.CallUsage!.InputTokens);
        Assert.Equal(2m, end.CallUsage.CostUsd);
        await this._writer.Received(1).StartAsync(Arg.Any<ChatTurnClaim>(), end.MessageId, Arg.Any<CancellationToken>());
        await this._chat.Received(1).GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>());
        var call = Assert.Single(this._calls);
        Assert.Equal(
            (claim.TurnId, ClientId, 1_000_000L, 500_000L, (decimal?)2m), (call.TurnId, call.ClientId, call.InputTokens, call.OutputTokens, call.CostUsd));
        Assert.Equal(this._runtime.Connection.Id, call.ConnectionId);
        Assert.Equal(this._runtime.Model.RemoteModelId, call.RemoteModelId);
    }

    // The provider charged the call before the worker stores the answer, so the record comes first and does not depend on
    // the end of the turn.
    [Fact]
    public async Task TheModelCallIsRecordedBeforeTheAnswerIsStored()
    {
        this.GivenAnswer("The first one.");

        await this.Sut().RunAsync(Claim(), Signals());

        Received.InOrder(() =>
        {
            this._writer.RecordModelCallAsync(Arg.Any<ChatTurnModelCall>(), Arg.Any<CancellationToken>());
            this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnEnd>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task ALeaseThatIsLostWhenTheAnswerIsStoredStillRecordsTheModelCall()
    {
        this.GivenAnswer("The first one.");
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnEnd>(), Arg.Any<CancellationToken>()).Returns((ChatTurnEnd?)null);

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, outcome);
        Assert.Single(this._calls);
    }

    // A failed attempt may have been committed with its answer lost, so every attempt carries the same call and the store
    // counts it once.
    [Fact]
    public async Task AFailedRecordIsRepeatedWithTheSameCallAndTheTurnEnds()
    {
        this.GivenAnswer("The first one.");
        var attempts = 0;
        this._writer.RecordModelCallAsync(Arg.Any<ChatTurnModelCall>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts < ChatTurnRunner.MaxRecordAttempts
                ? Task.FromException<ChatTurnTotals?>(new InvalidOperationException("database"))
                : Task.FromResult<ChatTurnTotals?>(null));

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.Equal(ChatTurnRunner.MaxRecordAttempts, this._calls.Count);
        Assert.Single(this._calls.Select(call => call.CallId).Distinct());
        Assert.Equal(ChatTurnStatus.Completed, Assert.Single(this._ends).Status);
    }

    [Fact]
    public async Task ARecordThatFailsEveryAttemptStillEndsTheTurnWithTheAnswer()
    {
        this.GivenAnswer("The first one.");
        this._writer.RecordModelCallAsync(Arg.Any<ChatTurnModelCall>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ChatTurnTotals?>(new InvalidOperationException("database")));

        await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunner.MaxRecordAttempts, this._calls.Count);
        Assert.Equal("The first one.", Assert.Single(this._ends).Text);
    }

    // The limit of the input tokens counts every call, so a call without a reported usage counts with an estimate.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResponseWithoutUsageIsRecordedWithAnEstimateAndAnApproximateCost(bool streaming)
    {
        this._tokens.EstimateTokens(Arg.Any<string?>(), "The first one.").Returns(7);
        if (streaming)
        {
            this.GivenStreaming(true);
            this._chat.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
                .Returns(_ => Stream(() => { }, new ChatResponseUpdate(ChatRole.Assistant, "The first one.")));
        }
        else
        {
            this.GivenAnswer("The first one.");
        }

        await this.Sut().RunAsync(Claim(), Signals());

        var call = Assert.Single(this._calls);
        Assert.True(call.InputTokens > 0);
        Assert.InRange(call.OutputTokens, 7, 107);
        Assert.True(call.CostIsApproximate);
        Assert.Equal(call.CostUsd, Assert.Single(this._ends).CallUsage!.CostUsd);
    }

    // The turn stored the level of the permission when it was queued, and the model answers with that level, also when a
    // client administrator changed the level of the permission meanwhile.
    [Theory]
    [InlineData("low")]
    [InlineData(null)]
    public async Task TheModelAnswersWithTheReasoningLevelThatTheTurnStored(string? level)
    {
        this.GivenAnswer("The first one.");

        await this.Sut().RunAsync(Claim() with { ReasoningLevel = level }, Signals());

        await this._runtimes.Received(1)
            .ResolveChatRuntimeForUseAsync(
                ClientId,
                TurnModel.ConfiguredModelId,
                ClientAiModelUse.Chat,
                Arg.Is<AiReasoningLevelOverride?>(stored => stored != null && stored.Level == level),
                Arg.Any<CancellationToken>());
    }

    // The store returns no conversation when the owner lost the role between the check at the claim and the read. The end
    // of the turn needs the conversation, so a deleted conversation refuses the end, which counts as a lost lease.
    [Theory]
    [InlineData(true, ChatTurnRunOutcome.Ended)]
    [InlineData(false, ChatTurnRunOutcome.LeaseLost)]
    public async Task AConversationThatTheStoreNoLongerReturnsEndsTheTurnWithTheRoleRefusal(bool exists, ChatTurnRunOutcome expected)
    {
        this._conversations.GetAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>()).Returns((ChatStoredConversation?)null);
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnEnd>(), Arg.Any<CancellationToken>())
            .Returns(call => exists ? call.ArgAt<ChatTurnEnd>(1) : null);

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(expected, outcome);
        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Failed, ChatCodes.ChatRole), (end.Status, end.ErrorCode));
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
    }

    [Fact]
    public async Task AnAnswerLongerThanAnAssistantMessageEndsWithTheLimitOutput()
    {
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', ChatTurnLimits.MaxAssistantCharacters + 5))));

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnLimits.Output, end.Limit);
        Assert.Equal(ChatTurnLimits.MaxAssistantCharacters, end.Text.Length);
    }

    // The last character within the limit is an emoji, which takes two UTF-16 code units, and the limit falls between them,
    // so the answer ends before the emoji.
    [Fact]
    public async Task TheCutAtTheLimitOfAnAssistantMessageKeepsASurrogatePairWhole()
    {
        var kept = new string('x', ChatTurnLimits.MaxAssistantCharacters - 1);
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, kept + "\U0001F600 and more text")));

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnLimits.Output, end.Limit);
        Assert.Equal(kept, end.Text);
    }

    // A queued turn can wait through a change of the tenant policy or of the role, so the runner checks again at the claim
    // and ends the turn without resolving a model.
    [Theory]
    [InlineData("policy", ChatCodes.ChatDisabled)]
    [InlineData("viewer", ChatCodes.ChatRole)]
    [InlineData("membership", ChatCodes.ChatRole)]
    [InlineData("license", ChatCodes.ChatUnlicensed)]
    public async Task ARefusedCheckAtTheClaimEndsTheTurnWithoutAModelCall(string change, string code)
    {
        switch (change)
        {
            case "policy":
                this._settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Forbidden));
                break;
            case "viewer":
                this.GivenRole(ClientRole.ClientViewer);
                break;
            case "membership":
                this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, ClientRole>());
                break;
            default:
                this._aiChat = false;
                break;
        }

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnStatus.Failed, end.Status);
        Assert.Equal(code, end.ErrorCode);
        await this._runtimes.DidNotReceiveWithAnyArgs().ResolveChatRuntimeForUseAsync(default, default, default, default, default);
        await this._writer.DidNotReceiveWithAnyArgs().StartAsync(default!, default, default);
    }

    [Fact]
    public async Task AReachedHardCapAtTheClaimEndsTheTurnWithBudgetExhausted()
    {
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, 3m, null, null, null, null));
        this._spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewSpendBaseline(new ReviewScopeSpend(3m, false), ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None));

        await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatCodes.BudgetExhausted, Assert.Single(this._ends).ErrorCode);
        await this._runtimes.DidNotReceiveWithAnyArgs().ResolveChatRuntimeForUseAsync(default, default, default, default, default);
    }

    [Fact]
    public async Task AModelThatLostItsPermissionEndsTheTurnWithModelNotAllowed()
    {
        this._runtimes.ResolveChatRuntimeForUseAsync(
                ClientId,
                TurnModel.ConfiguredModelId,
                ClientAiModelUse.Chat,
                Arg.Any<AiReasoningLevelOverride?>(),
                Arg.Any<CancellationToken>())
            .Throws(new ChatModelNotAllowedException(TurnModel.ConfiguredModelId, "The client does not allow this model for chat."));

        await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatCodes.ModelNotAllowed, Assert.Single(this._ends).ErrorCode);
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
    }

    // The reason of the verdict holds text that a token service wrote, and the provider wrote its own message as well. The
    // user sees the message that ProPR derives from the classification: whether the failure is temporary, the HTTP status
    // and the advice of ProPR for that status.
    [Theory]
    [InlineData(false, 403, ChatCodes.ModelRefused, ChatCodes.ModelRefusedMessage)]
    [InlineData(true, 503, ChatCodes.ModelUnavailable, ChatCodes.ModelUnavailableMessage)]
    public async Task AFailedProviderCallEndsTheTurnWithoutTheTextOfTheProvider(bool transient, int status, string code, string start)
    {
        var verdict = new ProviderFailureVerdict(transient, "invalid_grant: account ops@example.com is disabled", HttpStatus: status)
        {
            ProviderMessage = "invalid key sk-provider-secret-1234",
        };
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Throws(new ProviderCallFailedException(new ProviderCallTarget("openai", "gpt-chat"), verdict, 1, "Ask ops@example.com for a new key."));

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal(code, end.ErrorCode);
        Assert.Equal($"{start} The provider answered with HTTP status {status}. {DriverFailureMapper.ActionHintFor(status)}", end.ErrorMessage);
    }

    // A failure without a response, such as an address that does not resolve, has no HTTP status.
    [Fact]
    public async Task AFailedProviderCallWithoutAStatusEndsTheTurnWithTheMessageOfItsCode()
    {
        var verdict = new ProviderFailureVerdict(true, "Name or service not known (gateway.internal.example)");
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Throws(new ProviderCallFailedException(new ProviderCallTarget("openai", "gpt-chat"), verdict, 3, null));

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal((ChatCodes.ModelUnavailable, ChatCodes.ModelUnavailableMessage), (end.ErrorCode, end.ErrorMessage));
    }

    // The model call returns no text before its answer, so the stopped answer has no text.
    [Fact]
    public async Task AStopDuringTheModelCallStoresAStoppedMessageWithoutText()
    {
        using var stop = new CancellationTokenSource();
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => WaitForCancellationAsync(call.ArgAt<CancellationToken>(2), stop));

        var outcome = await this.Sut().RunAsync(Claim(), Signals(stop: stop.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        var end = Assert.Single(this._ends);
        Assert.Equal(ChatTurnStatus.Stopped, end.Status);
        Assert.Equal(ChatTurnStopReasons.User, end.StopReason);
        Assert.Empty(end.Text);
        Assert.Null(end.ErrorCode);
    }

    [Fact]
    public async Task ALostLeaseDuringTheModelCallEndsTheRunWithoutAWrite()
    {
        using var lost = new CancellationTokenSource();
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => WaitForCancellationAsync(call.ArgAt<CancellationToken>(2), lost));

        var outcome = await this.Sut().RunAsync(Claim(), Signals(leaseLost: lost.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, outcome);
        Assert.Empty(this._ends);
    }

    // The worker hands the turn back, and the next run calls the model again.
    [Fact]
    public async Task AStopOfTheInstanceDuringTheModelCallInterruptsTheRunWithoutAWrite()
    {
        using var host = new CancellationTokenSource();
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => WaitForCancellationAsync(call.ArgAt<CancellationToken>(2), host));

        var outcome = await this.Sut().RunAsync(Claim(), Signals(host: host.Token)).WaitAsync(RunTimeout);

        Assert.Equal(ChatTurnRunOutcome.Interrupted, outcome);
        Assert.Empty(this._ends);
    }

    // The user stopped the turn while it waited for another worker after the loss of an instance.
    [Fact]
    public async Task AClaimWithTheStopFlagEndsTheTurnAsStoppedWithoutAModelCall()
    {
        await this.Sut().RunAsync(Claim() with { StopRequested = true }, Signals());

        Assert.Equal(ChatTurnStatus.Stopped, Assert.Single(this._ends).Status);
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
    }

    [Fact]
    public async Task ALeaseThatIsGoneAtTheStartEndsTheRunWithoutAModelCall()
    {
        this._writer.StartAsync(Arg.Any<ChatTurnClaim>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);

        var outcome = await this.Sut().RunAsync(Claim(), Signals());

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, outcome);
        Assert.Empty(this._ends);
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
    }

    private void GivenStreaming(bool supported) =>
        this._runtime.Capabilities.Returns(new AgentReviewRuntimeCapabilities(false, false, false, false, SupportsStreaming: supported));

    private static string TextOf(ChatTurnEventWrite write)
    {
        Assert.Equal(ChatTurnEventTypes.TextDelta, write.Type);
        using var data = JsonDocument.Parse(write.Data);
        return data.RootElement.GetProperty("text").GetString()!;
    }

    // Yields the updates and calls the callback before the last one.
    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(Action beforeLast, params ChatResponseUpdate[] updates)
    {
        for (var index = 0; index < updates.Length; index++)
        {
            await Task.Yield();
            if (index == updates.Length - 1)
            {
                beforeLast();
            }

            yield return updates[index];
        }
    }

    // Yields the contents, when given, and then fails.
    private static async IAsyncEnumerable<ChatResponseUpdate> StreamThatFails(Exception failure, params AIContent[] contents)
    {
        await Task.Yield();
        if (contents.Length > 0)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, contents);
        }

        throw failure;
    }

    // Yields the text and the usage, when given, and then signals the trigger and waits for the cancellation of the call.
    private static async IAsyncEnumerable<ChatResponseUpdate> StreamUntilCancelled(
        CancellationToken token,
        CancellationTokenSource trigger,
        string text,
        UsageDetails? usage = null,
        [EnumeratorCancellation] CancellationToken enumeration = default)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        if (usage is not null)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]);
        }

        await trigger.CancelAsync();
        await Task.Delay(Timeout.Infinite, token);
        _ = enumeration;
    }

    private void GivenAnswer(string text) =>
        this._chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

    private static async Task<ChatResponse> WaitForCancellationAsync(CancellationToken token, CancellationTokenSource trigger)
    {
        await trigger.CancelAsync();
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("The call was not cancelled.");
    }

    [Fact]
    public async Task TheModelReceivesTheInstructionsTheAgentAndTheSelectedSkill()
    {
        this.GivenAnswer("Done.");
        this._definitions.Instruction("Tone", text: "INSTRUCTION-TEXT");
        var skill = this._definitions.Skill("Migration", text: "SKILL-TEXT");
        var agent = this._definitions.Agent("Reviewer", tools: [ChatToolGroup.PullRequests]);
        IList<ChatMessage>? sent = null;
        await this._chat.GetResponseAsync(
            Arg.Do<IEnumerable<ChatMessage>>(messages => sent = [.. messages]), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>());
        var (selection, _) = await this._definitions.Catalog().SelectAsync(Client(), agent, skill);

        await this.Sut().RunAsync(Claim() with { Definitions = selection!.Definitions }, Signals());

        Assert.Equal(ChatTurnStatus.Completed, Assert.Single(this._ends).Status);
        Assert.Contains("INSTRUCTION-TEXT", sent![0].Text, StringComparison.Ordinal);
        Assert.Contains("Text of Reviewer", sent[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SKILL-TEXT", sent[0].Text, StringComparison.Ordinal);
        Assert.Contains("SKILL-TEXT", sent[^1].Text, StringComparison.Ordinal);
        await this._toolProvider.Received(1).OpenAsync(
            Arg.Is<ChatToolContext>(context => context.Setup!.Allows(ChatToolGroup.PullRequests) && !context.Setup.Allows(ChatToolGroup.Repositories)),
            Arg.Any<CancellationToken>());
    }

    // Without its agent, the turn could use tools that the user did not choose, so it ends before the first model call.
    [Fact]
    public async Task ATurnWhoseAgentIsDeletedFailsWithoutAModelCall()
    {
        var agent = this._definitions.Agent("Reviewer");
        var (selection, _) = await this._definitions.Catalog().SelectAsync(Client(), agent, null);
        this._definitions.Delete(agent);

        await this.Sut().RunAsync(Claim() with { Definitions = selection!.Definitions }, Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Failed, ChatCodes.AgentNotAvailable), (end.Status, end.ErrorCode));
        Assert.Empty(this._calls);
        await this._chat.DidNotReceiveWithAnyArgs().GetResponseAsync(default!, default, default);
    }

    // The estimator counts 100 tokens for the system prompt and 100 for the message, and a tenth of the limit stays free.
    [Theory]
    [InlineData(222, ChatTurnStatus.Failed)]
    [InlineData(223, ChatTurnStatus.Completed)]
    public async Task InstructionsThatExceedTheContextOfTheModelFailTheTurnWithoutAModelCall(int contextTokens, ChatTurnStatus expected)
    {
        this.GivenAnswer("Done.");
        var model = Model() with { MaxInputTokens = contextTokens };
        this._runtime.Model.Returns(model);

        await this.Sut().RunAsync(Claim(), Signals());

        var end = Assert.Single(this._ends);
        Assert.Equal(expected, end.Status);
        Assert.Equal(expected == ChatTurnStatus.Failed ? ChatCodes.InstructionsTooLong : null, end.ErrorCode);
        Assert.Equal(expected == ChatTurnStatus.Failed ? 0 : 1, this._calls.Count);
    }

    private static ChatTurnRunSignals Signals(
        CancellationToken leaseLost = default,
        CancellationToken stop = default,
        CancellationToken host = default) =>
        new(leaseLost, stop, host);

    private static ChatTurnClaim Claim() =>
        new(
            new ChatTurnLease(Guid.NewGuid(), ConversationId, "host:1", 1, Now.AddSeconds(30)),
            TenantId,
            ClientId,
            UserId,
            UserMessageId,
            TurnModel,
            null,
            0,
            null,
            false,
            Now,
            Now,
            ChatTurnTotals.None);

    private static ChatStoredMessage Message(Guid id, ChatMessageRole role, string? text, ChatMessageStatus status = ChatMessageStatus.Completed) =>
        new(id, 1, null, role, status, new ChatMessageContent(text), null, null, Now);

    private static ChatStoredConversation Conversation(params ChatStoredMessage[] messages) =>
        new(
            new ChatConversationSummary(ConversationId, ChatConversationKind.General, null, null, Now, Now, messages.Length, 0, 0, null, null),
            messages);

    private void GivenRole(ClientRole role) =>
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, ClientRole> { [ClientId] = role });

    private ChatTurnRunner Sut() =>
        new(
            new ChatAvailabilityService(
                this._settings,
                new ChatModelCatalog(Substitute.For<IAiConnectionRepository>(), Substitute.For<IAiConnectionScopeGuard>()),
                this._users,
                Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions()),
                CapabilityService(this._aiChat),
                this._definitions.Catalog()),
            new ChatBudgetCheck(this._time, this._caps, this._spend),
            new ChatExecutionScopes(),
            this._runtimes,
            this._conversations,
            this._writer,
            this._toolProvider,
            this._definitions.Catalog(),
            Microsoft.Extensions.Options.Options.Create(new ChatTurnOptions()),
            NullLogger<ChatTurnRunner>.Instance,
            this._tokens,
            time: this._time);
}
