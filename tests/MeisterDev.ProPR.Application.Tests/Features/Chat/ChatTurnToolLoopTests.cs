// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The runner of a turn whose model calls tools: the steps with their events, the limits of a turn with the final call,
///     the time limit, the continuation after a lost instance, and the data that goes back to the provider.
/// </summary>
public sealed partial class ChatTurnToolLoopTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ConversationId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid UserMessageId = Guid.Parse("50000000-0000-0000-0000-000000000001");
    private static readonly Guid TurnId = Guid.Parse("60000000-0000-0000-0000-000000000001");
    private static readonly ChatModelReference TurnModel = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-10T08:00:00Z"));
    private readonly ChatTurnOptions _options = new();
    private readonly IChatConversationStore _conversations = Substitute.For<IChatConversationStore>();
    private readonly IChatTurnEventWriter _writer = Substitute.For<IChatTurnEventWriter>();
    private readonly IChatTokenEstimator _tokens = Substitute.For<IChatTokenEstimator>();
    private readonly List<ChatTurnEnd> _ends = [];
    private readonly List<ChatTurnStep> _steps = [];
    private readonly List<ChatTurnEventWrite> _events = [];
    private readonly List<string> _lookups = [];
    private readonly ScriptedChatClient _chat = new();
    private readonly IBudgetCapsProvider _caps = Substitute.For<IBudgetCapsProvider>();
    private readonly IReviewSpendAccumulator _spend = Substitute.For<IReviewSpendAccumulator>();
    private readonly BudgetScopeAccessor _budgetScopes = new();
    private readonly ExecutionScopeAccessor _executionScopes = new();
    private readonly IExecutionAdmission _admission = Substitute.For<IExecutionAdmission>();
    private IChatClient? _decorated;
    private Action? _duringLookup;
    private ChatTelemetry? _telemetry;
    private bool _streaming;
    private string[] _scope = ["17"];

    public ChatTurnToolLoopTests()
    {
        this._writer.StartAsync(Arg.Any<ChatTurnClaim>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        this._writer.FinishAsync(Arg.Any<ChatTurnLease>(), Arg.Do<ChatTurnEnd>(this._ends.Add), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<ChatTurnEnd>(1));
        this._writer.StoreStepAsync(Arg.Any<ChatTurnLease>(), Arg.Do<ChatTurnStep>(this._steps.Add), Arg.Any<CancellationToken>()).Returns(true);
        this._writer.RecordModelCallAsync(Arg.Any<ChatTurnModelCall>(), Arg.Any<CancellationToken>()).Returns((ChatTurnTotals?)null);
        this._writer.AppendAsync(Arg.Any<ChatTurnLease>(), Arg.Do<IReadOnlyList<ChatTurnEventWrite>>(this._events.AddRange), Arg.Any<CancellationToken>())
            .Returns(true);
        this._tokens.EstimateTokens(Arg.Any<string?>(), Arg.Any<string?>()).Returns(1);
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(BudgetCaps.None);
        this.GivenMessages(Message(UserMessageId, ChatMessageRole.User, new ChatMessageContent("What is open?")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoToolRoundsLeadToTwoStoredStepsAndTheAnswer(bool streaming)
    {
        this._streaming = streaming;
        this._chat.Answers(Calls("I look it up.", ("c1", "shop")), Calls(null, ("c2", "billing"), ("c3", "web")), Text("Three are open."));

        var outcome = await this.RunAsync(Claim());

        Assert.Equal(ChatTurnRunOutcome.Ended, outcome);
        Assert.Equal(["shop", "billing", "web"], this._lookups);
        Assert.Equal([1, 2], this._steps.Select(step => step.ToolCalls));
        Assert.Equal("I look it up.", this._steps[0].Content.Text);
        Assert.Equal("""{"name":"shop"}""", Assert.Single(this._steps[0].Content.ToolCalls!).Arguments);
        var result = Assert.Single(this._steps[0].Tools).Result;
        Assert.Equal(
            ("c1", "lookup", "data of shop", "Read shop", ChatToolOutcome.Ok), (result.CallId, result.ToolName, result.Result, result.Summary, result.Outcome));

        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Completed, "Three are open.", null), (end.Status, end.Text, end.Limit));
        Assert.Equal(this._steps[0].NextMessageId, this._steps[1].MessageId);
        Assert.Equal(this._steps[1].NextMessageId, end.MessageId);

        // The second request holds the first step, and the tools stay declared without a ban.
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool], this._chat.Requests[1].Messages.Select(message => message.Role));
        Assert.Equal("data of shop", ResultIn(this._chat.Requests[1].Messages[3]).Result);
        Assert.All(this._chat.Requests, request => Assert.Null(request.Options!.ToolMode));
        Assert.All(this._chat.Requests, request => Assert.Equal("lookup", Assert.Single(request.Options!.Tools!).Name));
    }

    // The text of a step stands in front of its tool events, the usage carries the totals of the turn so far, and both
    // events of a call carry the identifier of the tool message that the step stores.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepWritesItsTextThenTheUsageThenTheToolEvents(bool streaming)
    {
        this._streaming = streaming;
        this._chat.Answers(Calls("I look it up.", ("c1", "shop")), Text("One is open."));

        await this.RunAsync(Claim() with { Totals = new ChatTurnTotals(1, 1, 100, 10, 0.5m, false, 40, 4) });

        Assert.Equal(
            [ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Usage, ChatTurnEventTypes.ToolStarted, ChatTurnEventTypes.ToolCompleted],
            this._events.Take(4).Select(written => written.Type));
        Assert.Equal("I look it up.", Data(this._events[0]).GetProperty("text").GetString());
        var usage = Data(this._events[1]);
        Assert.Equal(
            (110L, 15L, 42L, 5L), (
                usage.GetProperty("inputTokens").GetInt64(),
                usage.GetProperty("outputTokens").GetInt64(),
                usage.GetProperty("cachedInputTokens").GetInt64(),
                usage.GetProperty("reasoningTokens").GetInt64()));
        var step = Assert.Single(this._steps);
        var tool = Assert.Single(step.Tools);
        var started = Data(this._events[2]);
        var completed = Data(this._events[3]);
        Assert.Equal(
            (step.MessageId, tool.MessageId, "Looking up shop"), (
                started.GetProperty("messageId").GetGuid(), started.GetProperty("callId").GetGuid(), started.GetProperty("summary").GetString()));
        Assert.Equal(
            (step.MessageId, tool.MessageId, "ok", "Read shop", 12), (
                completed.GetProperty("messageId").GetGuid(),
                completed.GetProperty("callId").GetGuid(),
                completed.GetProperty("outcome").GetString(),
                completed.GetProperty("summary").GetString(),
                completed.GetProperty("characters").GetInt32()));
        Assert.DoesNotContain("data of shop", this._events[3].Data, StringComparison.Ordinal);
        Assert.True(this._events[2].HasContent);
        Assert.True(this._events[3].HasContent);
    }

    // The third call of the step exceeds the limit of two, so the model receives a refusal for it, and the next model call
    // forbids tools and answers.
    [Fact]
    public async Task TheToolCallLimitRefusesTheRestOfTheStepAndLeadsToTheFinalCall()
    {
        this._options.MaxToolCallsPerTurn = 2;
        this._chat.Answers(Calls(null, ("c1", "a"), ("c2", "b"), ("c3", "c")), Text("Two of three."));

        await this.RunAsync(Claim());

        Assert.Equal(["a", "b"], this._lookups);
        var step = Assert.Single(this._steps);
        Assert.Equal(2, step.ToolCalls);
        Assert.Equal([ChatToolOutcome.Ok, ChatToolOutcome.Ok, ChatToolOutcome.Refused], step.Tools.Select(tool => tool.Result.Outcome));
        Assert.Equal(2, this._chat.Requests.Count);
        Assert.Equal(ChatToolMode.None, this._chat.Requests[1].Options!.ToolMode);
        Assert.Single(this._chat.Requests[1].Options!.Tools!);
        var end = Assert.Single(this._ends);
        Assert.Equal(("Two of three.", ChatTurnLimits.ToolCalls), (end.Text, end.Limit));
    }

    [Fact]
    public async Task TheLastModelCallOfTheLimitAnswersWithoutTools()
    {
        this._options.MaxModelCallsPerTurn = 3;
        this._chat.Answers(Calls(null, ("c1", "a")), Calls(null, ("c2", "b")), Text("Done."));

        await this.RunAsync(Claim());

        Assert.Equal([null, null, ChatToolMode.None], this._chat.Requests.Select(request => request.Options!.ToolMode));
        Assert.Equal(ChatTurnLimits.ModelCalls, Assert.Single(this._ends).Limit);
    }

    // One model call of the script costs 10 input tokens.
    [Fact]
    public async Task TheInputTokenLimitLeadsToTheFinalCall()
    {
        this._options.MaxInputTokensPerTurn = 20;
        this._chat.Answers(Calls(null, ("c1", "a")), Calls(null, ("c2", "b")), Text("Done."));

        await this.RunAsync(Claim());

        Assert.Equal([null, null, ChatToolMode.None], this._chat.Requests.Select(request => request.Options!.ToolMode));
        Assert.Equal(ChatTurnLimits.InputTokens, Assert.Single(this._ends).Limit);
    }

    // A model that ignores the ban ends the turn with its text and runs no tool.
    [Fact]
    public async Task AToolCallInTheFinalCallDoesNotRun()
    {
        this._options.MaxToolCallsPerTurn = 1;
        this._chat.Answers(Calls(null, ("c1", "a")), Calls("Not complete.", ("c2", "b")));

        await this.RunAsync(Claim());

        Assert.Equal(["a"], this._lookups);
        Assert.Equal("Not complete.", Assert.Single(this._ends).Text);
    }

    [Fact]
    public async Task AnEmptyAnswerAfterAToolStepLeadsToOneMoreCallWithoutTools()
    {
        this._chat.Answers(Calls(null, ("c1", "a")), Text(string.Empty), Text("One is open."));

        await this.RunAsync(Claim());

        Assert.Equal([null, null, ChatToolMode.None], this._chat.Requests.Select(request => request.Options!.ToolMode));
        var end = Assert.Single(this._ends);
        Assert.Equal(("One is open.", null), (end.Text, end.Limit));
    }

    [Fact]
    public async Task AnEmptyAnswerOfTheFinalCallEndsTheTurn()
    {
        this._chat.Answers(Calls(null, ("c1", "a")), Text(string.Empty), Text(string.Empty));

        await this.RunAsync(Claim());

        Assert.Equal(3, this._chat.Requests.Count);
        Assert.Equal((ChatTurnStatus.Completed, string.Empty), (Assert.Single(this._ends).Status, this._ends[0].Text));
    }

    // The first start lies 290 seconds back, so the turn has 10 of its 300 seconds left, and the tool takes 11.
    [Fact]
    public async Task TheTimeLimitCountsFromTheFirstStartAndStopsTheTurn()
    {
        this._chat.Answers(Calls("I look it up.", ("c1", "a")), Text("Never read."));
        this._duringLookup = () => this._time.Advance(TimeSpan.FromSeconds(11));

        await this.RunAsync(Claim() with { StartedAt = this._time.GetUtcNow().AddSeconds(-290) });

        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Stopped, ChatTurnStopReasons.Time, "I look it up."), (end.Status, end.StopReason, end.Text));
        Assert.Empty(this._steps);
        Assert.Single(this._chat.Requests);
    }

    [Fact]
    public async Task ATurnWhoseTimeIsOverAtTheClaimStopsWithoutAModelCall()
    {
        await this.RunAsync(Claim() with { StartedAt = this._time.GetUtcNow().AddSeconds(-301) });

        Assert.Equal(ChatTurnStopReasons.Time, Assert.Single(this._ends).StopReason);
        Assert.Empty(this._chat.Requests);
    }

    // A stop of the user wins over the time limit when both hold.
    [Fact]
    public async Task AStopDuringAToolCallStoresTheTextOfTheStepAndNoStep()
    {
        using var stop = new CancellationTokenSource();
        this._chat.Answers(Calls("I look it up.", ("c1", "a")));
        this._duringLookup = () =>
        {
            this._time.Advance(TimeSpan.FromSeconds(400));
            stop.Cancel();
        };

        await this.RunAsync(Claim(), new ChatTurnRunSignals(CancellationToken.None, stop.Token, CancellationToken.None));

        var end = Assert.Single(this._ends);
        Assert.Equal((ChatTurnStatus.Stopped, ChatTurnStopReasons.User, "I look it up."), (end.Status, end.StopReason, end.Text));
        Assert.Equal(10, end.CallUsage!.InputTokens);
        Assert.Empty(this._steps);
    }

    [Fact]
    public async Task AStopOfTheInstanceDuringAToolCallWritesNothingMore()
    {
        using var host = new CancellationTokenSource();
        this._chat.Answers(Calls(null, ("c1", "a")));
        this._duringLookup = host.Cancel;

        var outcome = await this.RunAsync(Claim(), new ChatTurnRunSignals(CancellationToken.None, CancellationToken.None, host.Token));

        Assert.Equal(ChatTurnRunOutcome.Interrupted, outcome);
        Assert.Empty(this._steps);
        Assert.Empty(this._ends);
        Assert.DoesNotContain(this._events, written => written.Type == ChatTurnEventTypes.ToolCompleted);
    }

    [Fact]
    public async Task ALeaseThatIsLostWhenTheStepIsStoredEndsTheRun()
    {
        this._writer.StoreStepAsync(Arg.Any<ChatTurnLease>(), Arg.Any<ChatTurnStep>(), Arg.Any<CancellationToken>()).Returns(false);
        this._chat.Answers(Calls(null, ("c1", "a")), Text("Never read."));

        Assert.Equal(ChatTurnRunOutcome.LeaseLost, await this.RunAsync(Claim()));
        Assert.Single(this._chat.Requests);
        Assert.Empty(this._ends);
    }

    // The earlier run stored one step and used one of two tool calls. The continued run starts after the step, keeps the
    // counters, and the one remaining call exhausts the limit.
    [Fact]
    public async Task AContinuedTurnStartsAfterItsStoredStepAndKeepsTheCounters()
    {
        this._options.MaxToolCallsPerTurn = 2;
        this.GivenMessages(
            Message(UserMessageId, ChatMessageRole.User, new ChatMessageContent("What is open?")),
            Message(
                Guid.NewGuid(),
                ChatMessageRole.Assistant,
                new ChatMessageContent(
                    ToolCalls: [new ChatToolCall("c1", "lookup", """{"name":"a"}""", new Dictionary<string, string> { ["signature"] = "signed call" })],
                    Reasoning: [new ChatReasoning("thinking", "signed thinking")])),
            Message(Guid.NewGuid(), ChatMessageRole.Tool, new ChatMessageContent(ToolResult: new ChatToolResult("c1", "lookup", "data of a", "Read a"))));
        this._chat.Answers(Calls(null, ("c2", "b"), ("c3", "c")), Text("Two."));
        var interrupted = Guid.NewGuid();

        await this.RunAsync(Claim() with { CurrentMessageId = interrupted, ResumeCount = 1, Totals = new ChatTurnTotals(1, 1, 10, 5, null) });

        Assert.Equal(["b"], this._lookups);
        var first = this._chat.Requests[0].Messages;
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool], first.Select(message => message.Role));
        var reasoning = Assert.Single(first[2].Contents.OfType<TextReasoningContent>());
        Assert.Equal(("thinking", "signed thinking"), (reasoning.Text, reasoning.ProtectedData));
        var call = Assert.Single(first[2].Contents.OfType<FunctionCallContent>());
        Assert.Equal(("c1", "signed call"), (call.CallId, call.AdditionalProperties!["signature"]));
        Assert.Equal("a", call.Arguments!["name"]!.ToString());
        Assert.Equal("c1", ResultIn(first[3]).CallId);
        Assert.NotEqual(interrupted, Assert.Single(this._steps).MessageId);
        Assert.Equal(ChatTurnLimits.ToolCalls, Assert.Single(this._ends).Limit);
    }

    // An administrator removed the last skill between the two runs. Some providers refuse a stored call whose tool the request
    // does not declare, so the tool stays declared and a new call to it fails.
    [Fact]
    public async Task AContinuedTurnStillDeclaresTheToolOfAStoredCallThatHasNothingToReadAnyMore()
    {
        this.GivenMessages(
            Message(UserMessageId, ChatMessageRole.User, new ChatMessageContent("What is open?")),
            Message(Guid.NewGuid(), ChatMessageRole.Assistant, new ChatMessageContent(ToolCalls: [new ChatToolCall("c1", "use_skill", "{}")])),
            Message(
                Guid.NewGuid(), ChatMessageRole.Tool,
                new ChatMessageContent(ToolResult: new ChatToolResult("c1", "use_skill", "the procedure", "Read a skill"))));
        this._chat.Answers(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "use_skill", new Dictionary<string, object?>())])),
            Text("Done."));

        await this.RunAsync(Claim() with { CurrentMessageId = Guid.NewGuid(), ResumeCount = 1 });

        Assert.Equal(["lookup", "use_skill"], this._chat.Requests[0].Options!.Tools!.Select(tool => tool.Name));
        var result = Assert.Single(Assert.Single(this._steps).Tools).Result;
        Assert.Equal(ChatToolOutcome.Failed, result.Outcome);
        Assert.Contains("nothing to read any more", result.Result, StringComparison.Ordinal);
        Assert.Equal(ChatTurnStatus.Completed, Assert.Single(this._ends).Status);
    }

    // The limit was reached before the instance stopped, and the continued turn still answers.
    [Fact]
    public async Task AContinuedTurnAtTheLimitGetsItsFinalCall()
    {
        this._chat.Answers(Text("From the results."));

        await this.RunAsync(Claim() with { CurrentMessageId = Guid.NewGuid(), Totals = new ChatTurnTotals(12, 24, 500_000, 5, null) });

        Assert.Equal(ChatToolMode.None, Assert.Single(this._chat.Requests).Options!.ToolMode);
        Assert.Equal(("From the results.", ChatTurnLimits.ToolCalls), (Assert.Single(this._ends).Text, this._ends[0].Limit));
    }

    // The signed reasoning and the signed call of a provider go back to it with the results of the call.
    [Fact]
    public async Task TheReasoningAndTheProviderDataOfAStepGoBackToTheProvider()
    {
        this._chat.Answers(
            new ChatResponse(
                new ChatMessage(
                    ChatRole.Assistant,
                    [
                        new TextReasoningContent("thinking") { ProtectedData = "signed thinking" },
                        new FunctionCallContent("c1", "lookup", new Dictionary<string, object?> { ["name"] = "a" })
                        {
                            AdditionalProperties = new AdditionalPropertiesDictionary { ["signature"] = "signed call" },
                        },
                    ])),
            Text("One."));

        await this.RunAsync(Claim());

        var content = Assert.Single(this._steps).Content;
        Assert.Equal([new ChatReasoning("thinking", "signed thinking")], content.Reasoning!);
        Assert.Equal("signed call", Assert.Single(content.ToolCalls!).ProviderData!["signature"]);
        var replayed = this._chat.Requests[1].Messages[2].Contents;
        Assert.Equal("signed thinking", Assert.Single(replayed.OfType<TextReasoningContent>()).ProtectedData);
        Assert.Equal("signed call", Assert.Single(replayed.OfType<FunctionCallContent>()).AdditionalProperties!["signature"]);
    }

    // Two steps cut the context, and the user sees one notice.
    [Fact]
    public async Task ACutContextLeadsToOneNotice()
    {
        this._tokens.EstimateTokens(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(call => call.ArgAt<string?>(1)!.StartsWith("data of", StringComparison.Ordinal) ? 80_000 : 1);
        this._chat.Answers(Calls(null, ("c1", "a")), Calls(null, ("c2", "b")), Calls(null, ("c3", "c")), Text("Done."));

        await this.RunAsync(Claim());

        var notice = Assert.Single(this._events, written => written.Type == ChatTurnEventTypes.Notice);
        Assert.Equal(ChatCodes.ContextCut, Data(notice).GetProperty("code").GetString());
        var last = this._chat.Requests[3].Messages.Where(message => message.Role == ChatRole.Tool).Select(message => (string)ResultIn(message).Result!)
            .ToList();
        Assert.Equal("data of c", last[2]);
        Assert.All(last.Take(2), text => Assert.Contains("ProPR left out this result of lookup", text, StringComparison.Ordinal));
    }

    // The prompt states what the tools reach and names the repository of a PR chat as the tools name it.
    [Fact]
    public async Task TheSystemPromptNamesTheToolsTheScopeAndThePullRequest()
    {
        this._chat.Answers(Text("Yes."));

        await this.RunAsync(Claim());

        var prompt = this._chat.Requests[0].Messages[0].Text;
        Assert.Contains("lookup", prompt, StringComparison.Ordinal);
        Assert.Contains("3 repositories", prompt, StringComparison.Ordinal);
        Assert.Contains("pull request #7 in the repository acme/shop", prompt, StringComparison.Ordinal);
    }

    private void GivenMessages(params ChatStoredMessage[] messages) =>
        this._conversations.GetAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(
                new ChatStoredConversation(
                    new ChatConversationSummary(
                        ConversationId,
                        ChatConversationKind.PullRequest,
                        new ChatPullRequest(ScmProvider.Forgejo, "https://git.example.test", "17", 7),
                        null,
                        this._time.GetUtcNow(),
                        this._time.GetUtcNow(),
                        messages.Length,
                        0,
                        0,
                        null,
                        null),
                    messages));

    private async Task<ChatToolAnswer> LookupAsync([Description("The name.")] string name, CancellationToken ct)
    {
        this._lookups.Add(name);
        this._duringLookup?.Invoke();
        ct.ThrowIfCancellationRequested();
        await Task.Yield();
        return ChatToolAnswer.Ok($"data of {name}", $"Read {name}", "17");
    }

    private Task<ChatTurnRunOutcome> RunAsync(ChatTurnClaim claim, ChatTurnRunSignals? signals = null)
    {
        var settings = Substitute.For<IChatSettingsStore>();
        settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        var users = Substitute.For<IUserRepository>();
        users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ClientRole> { [ClientId] = ClientRole.ClientUser });
        var model = Model();
        var runtime = Substitute.For<IResolvedAiChatRuntime>();
        runtime.ChatClient.Returns(this._decorated ?? this._chat);
        runtime.Model.Returns(model);
        runtime.Connection.Returns(ClientConnection(model));
        runtime.Capabilities.Returns(new AgentReviewRuntimeCapabilities(false, false, false, false, SupportsStreaming: this._streaming));
        var runtimes = Substitute.For<IAiRuntimeResolver>();
        runtimes.ResolveChatRuntimeForUseAsync(
                ClientId, TurnModel.ConfiguredModelId, ClientAiModelUse.Chat, Arg.Any<AiReasoningLevelOverride?>(), Arg.Any<CancellationToken>())
            .Returns(runtime);
        var lookup = new ChatTool(
            AIFunctionFactory.Create(
                this.LookupAsync,
                new AIFunctionFactoryOptions { Name = "lookup", MarshalResult = static (result, _, _) => ValueTask.FromResult(result) }),
            arguments => $"Looking up {arguments["name"]}");
        var tools = Substitute.For<IChatToolProvider>();
        tools.OpenAsync(
                Arg.Is<ChatToolContext>(context =>
                    context.UserId == UserId && context.Role == ClientRole.ClientUser && context.EndsAt == claim.StartedAt + this._options.MaxTurnDuration),
                Arg.Any<CancellationToken>())
            .Returns(new ChatToolSet([lookup], 3, "acme/shop") { RepositoryKeys = this._scope });
        var sut = new ChatTurnRunner(
            new ChatAvailabilityService(
                settings,
                new ChatModelCatalog(Substitute.For<IAiConnectionRepository>(), Substitute.For<IAiConnectionScopeGuard>()),
                users,
                Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions()),
                CapabilityService(),
                new DefinitionsFake().Catalog()),
            new ChatBudgetCheck(this._time, this._caps, this._spend),
            new ChatExecutionScopes(this._budgetScopes, this._executionScopes, this._admission),
            runtimes,
            this._conversations,
            this._writer,
            tools,
            new DefinitionsFake().Catalog(),
            Microsoft.Extensions.Options.Options.Create(this._options),
            NullLogger<ChatTurnRunner>.Instance,
            this._tokens,
            this._time,
            this._telemetry,
            this.AuditLog());
        return sut.RunAsync(claim, signals ?? new ChatTurnRunSignals(CancellationToken.None, CancellationToken.None, CancellationToken.None))
            .WaitAsync(RunTimeout);
    }

    private ChatTurnClaim Claim() =>
        new(
            new ChatTurnLease(TurnId, ConversationId, "host:1", 1, this._time.GetUtcNow().AddSeconds(30)),
            TenantId,
            ClientId,
            UserId,
            UserMessageId,
            TurnModel,
            null,
            0,
            null,
            false,
            this._time.GetUtcNow(),
            this._time.GetUtcNow(),
            ChatTurnTotals.None);

    private static ChatStoredMessage Message(Guid id, ChatMessageRole role, ChatMessageContent content) =>
        new(id, 1, TurnId, role, ChatMessageStatus.Completed, content, null, null, DateTimeOffset.UnixEpoch);

    private static JsonElement Data(ChatTurnEventWrite written) => JsonDocument.Parse(written.Data).RootElement;

    private static FunctionResultContent ResultIn(ChatMessage message) => Assert.Single(message.Contents.OfType<FunctionResultContent>());

    private static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static ChatResponse Calls(string? text, params (string Id, string Name)[] calls) =>
        new(
            new ChatMessage(
                ChatRole.Assistant,
                [
                    .. text is null ? Array.Empty<AIContent>() : [new TextContent(text)],
                    .. calls.Select(call => new FunctionCallContent(call.Id, "lookup", new Dictionary<string, object?> { ["name"] = call.Name })),
                ]));

    /// <summary>A model that gives its answers in order and keeps the requests. Each answer costs 10 input and 5 output tokens.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _answers = new();

        public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = [];

        public void Answers(params ChatResponse[] answers)
        {
            foreach (var answer in answers)
            {
                answer.Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, CachedInputTokenCount = 2, ReasoningTokenCount = 1 };
                this._answers.Enqueue(answer);
            }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.Requests.Add(([.. messages], options));
            return Task.FromResult(this._answers.Dequeue());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await this.GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
