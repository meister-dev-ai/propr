// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatTurnServiceTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ConversationId = Guid.Parse("40000000-0000-0000-0000-000000000001");

    private readonly IChatTurnStore _turns = Substitute.For<IChatTurnStore>();
    private readonly IChatConversationStore _conversations = Substitute.For<IChatConversationStore>();
    private readonly IExecutionAdmission _admission = Substitute.For<IExecutionAdmission>();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-10T08:00:00Z"));
    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IBudgetCapsProvider _caps = Substitute.For<IBudgetCapsProvider>();
    private readonly IReviewSpendAccumulator _spend = Substitute.For<IReviewSpendAccumulator>();
    private readonly IUserAccountAuditLog _audit = Substitute.For<IUserAccountAuditLog>();
    private readonly ChatTurnQueue _queue = new();
    private readonly DefinitionsFake _definitions = new();
    private readonly ChatTurnCancellationRegistry _cancellations = new();
    private IReadOnlyList<ChatModelUseRow> _models = [];
    private AiConfiguredModelDto _defaultModel = null!;
    private AiConnectionDto _connection = null!;

    public ChatTurnServiceTests()
    {
        this._settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        this._settings.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(_ => new ChatStoredSettings(this._models, ChatScopeSelection.Default, null, null));
        this._settings.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([Scope("organization", Repository("acme/shop"))]);
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByTenantAsync(TenantId, Arg.Any<CancellationToken>()).Returns([]);
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ClientRole> { [ClientId] = ClientRole.ClientUser });
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(BudgetCaps.None);
        this._turns.CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>())
            .Returns(call => new ChatTurnCreateResult(ChatTurnCreateOutcome.Created, call.Arg<ChatTurnCreate>().TurnId, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AMessageWithoutTextIsInvalid(string text)
    {
        this.GivenModels();

        var refused = await this.SendAsync(text);

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
        Assert.Equal(ChatCodes.MessageInvalid, refused.Refusal.Code);
        await this._turns.DidNotReceive().CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AMessageLongerThan16000CharactersIsInvalid()
    {
        this.GivenModels();

        var accepted = await this.SendAsync(new string('a', 16_000));
        var refused = await this.SendAsync(new string('a', 16_001));

        Assert.NotNull(accepted.Value);
        Assert.Equal(ChatCodes.MessageInvalid, refused.Refusal!.Code);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData(null, "src/cart.ts", 10, 20)]
    [InlineData("changes", null, 10, null)]
    [InlineData("changes", "src/cart.ts", 0, 3)]
    [InlineData("changes", "src/cart.ts", 20, 10)]
    public async Task AMalformedViewContextIsInvalid(string? tab, string? path, int? startLine, int? endLine)
    {
        this.GivenModels();

        var refused = await this.SendAsync("Explain this", viewContext: new ChatViewContext(tab, path, startLine, endLine));

        Assert.Equal(ChatCodes.MessageInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public async Task WithoutAChatModelTheMessageGetsNoChatModel()
    {
        var refused = await this.SendAsync("Hello");

        Assert.Equal(ChatRefusalKind.Conflict, refused.Refusal!.Kind);
        Assert.Equal(ChatCodes.NoChatModel, refused.Refusal.Code);
    }

    [Fact]
    public async Task AModelThatIsNoChatModelOfTheClientGetsModelNotAllowed()
    {
        this.GivenModels();

        var refused = await this.SendAsync("Hello", Guid.NewGuid());

        Assert.Equal(ChatCodes.ModelNotAllowed, refused.Refusal!.Code);
        await this._turns.DidNotReceive().CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>());
    }

    // The store receives the default model with its reasoning level, and the worker of the instance receives the turn.
    [Fact]
    public async Task WithoutAModelTheDefaultChatModelAnswersAndTheWorkerReceivesTheTurn()
    {
        this.GivenModels(reasoningLevel: "low");

        var accepted = await this.SendAsync("Which pull requests are open?");

        Assert.NotNull(accepted.Value);
        await this._turns.Received(1).CreateAsync(
            Arg.Is<ChatTurnCreate>(turn =>
                turn.Model == new ChatModelReference(this._connection.Id, this._defaultModel.Id)
                && turn.ReasoningLevel == "low"
                && turn.Text == "Which pull requests are open?"
                && turn.UserId == UserId
                && turn.TenantId == TenantId
                && turn.ClientId == ClientId
                && turn.ConversationId == ConversationId),
            Arg.Any<CancellationToken>());
        Assert.True(this._queue.Reader.TryRead(out var queued));
        Assert.Equal(accepted.Value!.TurnId, queued);
    }

    [Fact]
    public async Task TheTurnKeepsTheSelectedAgentTheSkillAndTheVersionsOfTheMessage()
    {
        this.GivenModels(reasoningLevel: "low");
        var instruction = this._definitions.Instruction("Tone");
        var skill = this._definitions.Skill("Migration");
        this._definitions.Change(skill, "A later text");
        var agent = this._definitions.Agent("Reviewer", modelId: this._defaultModel.Id, reasoningLevel: "high");

        var accepted = await this.SendAsync("Check this.", agentId: agent, skillId: skill);

        Assert.NotNull(accepted.Value);
        var stored = this.Created();
        Assert.Equal(("Reviewer", "Migration"), (stored.Selection!.AgentName, stored.Selection.SkillName));
        Assert.Equal(
            [new AiDefinitionVersionReference(agent, 1), new(skill, 2), new(instruction, 1)],
            [stored.Selection.Definitions.Agent!, stored.Selection.Definitions.Skill!, .. stored.Selection.Definitions.Instructions]);
        Assert.Equal("high", stored.ReasoningLevel);
    }

    // The reasoning level of an agent belongs to its preferred model. With another model, the level of the chat settings applies.
    [Fact]
    public async Task TheReasoningLevelOfAnAgentAppliesOnlyToItsPreferredModel()
    {
        this.GivenModels(reasoningLevel: "low");
        var agent = this._definitions.Agent("Reviewer", modelId: Guid.NewGuid(), reasoningLevel: "high");

        await this.SendAsync("Check this.", agentId: agent);

        Assert.Equal("low", this.Created().ReasoningLevel);
    }

    [Fact]
    public async Task AnAgentOrASkillThatDoesNotApplyRefusesTheMessage()
    {
        this.GivenModels();
        var agent = this._definitions.Agent("Reviewer");
        this._definitions.Disable(agent);

        var withAgent = await this.SendAsync("Check this.", agentId: agent);
        var withSkill = await this.SendAsync("Check this.", skillId: Guid.NewGuid());

        Assert.Equal((ChatRefusalKind.Conflict, ChatCodes.AgentNotAvailable), (withAgent.Refusal!.Kind, withAgent.Refusal.Code));
        Assert.Equal((ChatRefusalKind.Conflict, ChatCodes.SkillNotAvailable), (withSkill.Refusal!.Kind, withSkill.Refusal.Code));
        await this._turns.DidNotReceive().CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>());
    }

    // A pull request cap does not apply to chat, so only the monthly cap of the client refuses the message.
    [Fact]
    public async Task AReachedMonthlyHardCapGetsBudgetExhaustedAndAPullRequestCapDoesNot()
    {
        this.GivenModels();
        this._spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewSpendBaseline(
                    new ReviewScopeSpend(5m, false), new ReviewScopeSpend(9m, false), new ReviewScopeSpend(9m, false), ReviewScopeSpend.None));
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, 1m, null, 1m));

        var underPullRequestCap = await this.SendAsync("Hello");
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, 5m, null, null, null, null));
        var refused = await this.SendAsync("Hello");

        Assert.NotNull(underPullRequestCap.Value);
        Assert.Equal(ChatCodes.BudgetExhausted, refused.Refusal!.Code);
        await this._spend.Received().GetBaselineAsync(
            Arg.Is<ReviewSpendSubject>(subject => !subject.HasPullRequest && subject.ClientId == ClientId),
            Arg.Any<DateOnly>(),
            Arg.Any<CancellationToken>());
    }

    // The monthly hard cap of the tenant counts the spend of every client of the tenant, and it refuses the message of a
    // client whose own spend is below its cap.
    [Theory]
    [InlineData(4.99, false)]
    [InlineData(5.00, true)]
    public async Task AReachedTenantHardCapGetsBudgetExhausted(decimal tenantSpend, bool refused)
    {
        this.GivenModels();
        this._spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewSpendBaseline(
                    new ReviewScopeSpend(1m, false), ReviewScopeSpend.None, ReviewScopeSpend.None, new ReviewScopeSpend(tenantSpend, false)));
        this._caps.GetCapsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new BudgetCaps(null, 10m, null, null, null, null, TenantMonthlyHardCapUsd: 5m));

        var result = await this.SendAsync("Hello");

        Assert.Equal(refused ? ChatCodes.BudgetExhausted : null, result.Refusal?.Code);
    }

    [Theory]
    [InlineData(ChatTurnCreateOutcome.TurnRunning, ChatRefusalKind.Conflict, ChatCodes.TurnRunning)]
    [InlineData(ChatTurnCreateOutcome.ConversationFull, ChatRefusalKind.Conflict, ChatCodes.ConversationFull)]
    [InlineData(ChatTurnCreateOutcome.ConversationNotFound, ChatRefusalKind.NotFound, ChatCodes.ConversationNotFound)]
    public async Task TheOutcomeOfTheStoreGivesTheCode(ChatTurnCreateOutcome outcome, ChatRefusalKind kind, string code)
    {
        this.GivenModels();
        this._turns.CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>()).Returns(new ChatTurnCreateResult(outcome));

        var refused = await this.SendAsync("Hello");

        Assert.Equal(kind, refused.Refusal!.Kind);
        Assert.Equal(code, refused.Refusal.Code);
        Assert.False(this._queue.Reader.TryRead(out _));
    }

    // The flag reaches a worker of another instance through its heartbeat; the worker of this instance stops at once.
    [Fact]
    public async Task AStopOfARunningTurnCancelsTheRunOfThisInstance()
    {
        var turnId = Guid.NewGuid();
        var run = this._cancellations.Register(turnId, 1);
        this._turns.StopAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(new ChatTurnStopResult(ChatTurnStopOutcome.StopRequested, turnId));

        var stopped = await this.Sut().StopAsync(await this.GrantAsync(), ConversationId);

        Assert.Equal(turnId, stopped.Value!.TurnId);
        Assert.True(run.IsCancellationRequested);
    }

    // No worker runs a queued turn, so the service writes the audit event that a worker writes at the end of its run.
    [Fact]
    public async Task AStopOfAQueuedTurnIsWrittenToTheAuditLog()
    {
        var ended = new ChatTurnAudit(
            UserId, ClientId, ConversationId, Guid.NewGuid(), new ChatModelReference(Guid.NewGuid(), Guid.NewGuid()), "stopped",
            new ChatTurnTotals(1, 2, 300, 40, 0.1m), 0, ["git.example.test/17"]);
        this._turns.StopAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(new ChatTurnStopResult(ChatTurnStopOutcome.Stopped, ended.TurnId, ended));

        await this.Sut().StopAsync(await this.GrantAsync(), ConversationId);

        this._audit.Received(1).ChatTurnCompleted(ended);
    }

    // The run of the second lease generation registered first, and the run of the first generation, which still unwinds,
    // registered after it. The stop reaches the current run, and the end of the old run leaves the signal of the current
    // run in place.
    [Fact]
    public async Task AStopReachesTheCurrentRunWhenAnOlderRunOfTheTurnRegistersLater()
    {
        var turnId = Guid.NewGuid();
        var current = this._cancellations.Register(turnId, 2);
        var older = this._cancellations.Register(turnId, 1);
        this._cancellations.Remove(turnId, 1, older);
        this._turns.StopAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(new ChatTurnStopResult(ChatTurnStopOutcome.StopRequested, turnId));

        await this.Sut().StopAsync(await this.GrantAsync(), ConversationId);

        Assert.True(current.IsCancellationRequested);
    }

    [Fact]
    public async Task AStopWithoutAnActiveTurnHasNoValueAndAStopInAnotherUsersConversationGetsNotFound()
    {
        this._turns.StopAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(new ChatTurnStopResult(ChatTurnStopOutcome.NoActiveTurn));
        var other = Guid.NewGuid();
        this._turns.StopAsync(UserId, ClientId, other, Arg.Any<CancellationToken>())
            .Returns(new ChatTurnStopResult(ChatTurnStopOutcome.ConversationNotFound));

        var none = await this.Sut().StopAsync(await this.GrantAsync(), ConversationId);
        var missing = await this.Sut().StopAsync(await this.GrantAsync(), other);

        Assert.Null(none.Value);
        Assert.Null(none.Refusal);
        Assert.Equal(ChatCodes.ConversationNotFound, missing.Refusal!.Code);
    }

    // Without an authority, ProPR reads no conversation before it stores the message.
    [Fact]
    public async Task WithoutAnExecutionAuthorityNothingIsAsked()
    {
        this.GivenModels();

        var accepted = await this.SendAsync("What is open?");

        Assert.NotNull(accepted.Value);
        Assert.Empty(this._conversations.ReceivedCalls());
        await this._admission.DidNotReceive()
            .AdmitChatTurnAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ExecutionPullRequest?>(), Arg.Any<CancellationToken>());
    }

    // The authority learns the identifier under which the turn is stored and later reports its usage, and the pull request
    // of a PR chat.
    [Fact]
    public async Task AnAdmittedTurnIsStoredUnderTheIdentifierOfItsAdmission()
    {
        this.GivenModels();
        var pullRequest = new ChatPullRequest(ScmProvider.Forgejo, "https://git.example.test", "17", 7);
        var listed = new ChatIndexedPullRequest(Guid.NewGuid(), new ChatRepository("acme", "acme", "17", "acme/shop"), pullRequest);
        this.GivenConversation(pullRequest, null);
        this._conversations.FindIndexedPullRequestsAsync(
                ClientId, new PullRequestIdentity(pullRequest.Provider, pullRequest.HostBaseUrl, pullRequest.RepositoryId, pullRequest.Number),
                Arg.Any<CancellationToken>())
            .Returns([listed]);
        this.GivenAdmission(ExecutionAdmissionResult.Allowed);

        var accepted = await this.SendAsync("What is open?");

        Assert.NotNull(accepted.Value);
        var stored = (ChatTurnCreate)this._turns.ReceivedCalls().Single().GetArguments()[0]!;
        Assert.Equal(stored.TurnId, accepted.Value.TurnId);
        await this._admission.Received(1).AdmitChatTurnAsync(
            stored.TurnId,
            ClientId,
            new ExecutionPullRequest(pullRequest.Provider, pullRequest.HostBaseUrl, "acme", "acme", pullRequest.RepositoryId, "acme/shop", pullRequest.Number),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AHeldTurnIsNotStoredAndStatesWhenToSendTheMessageAgain()
    {
        this.GivenModels();
        this.GivenConversation(null, null);
        this.GivenAdmission(ExecutionAdmissionResult.HoldUntil(this._time.GetUtcNow().AddSeconds(90), "plan_busy", "The plan is busy."));

        var refused = await this.SendAsync("What is open?");

        Assert.Equal(new ChatRefusal(ChatRefusalKind.Held, ChatCodes.AdmissionHeld, "The plan is busy.", TimeSpan.FromSeconds(90)), refused.Refusal);
        await this._turns.DidNotReceive().CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARefusedTurnIsNotStoredAndCarriesTheTextOfTheAuthority()
    {
        this.GivenModels();
        this.GivenConversation(null, null);
        this.GivenAdmission(ExecutionAdmissionResult.Refused("no_chat", "The plan has no chat."));

        var refused = await this.SendAsync("What is open?");

        Assert.Equal(new ChatRefusal(ChatRefusalKind.Conflict, ChatCodes.ExecutionRefused, "The plan has no chat."), refused.Refusal);
        await this._turns.DidNotReceive().CreateAsync(Arg.Any<ChatTurnCreate>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ChatCodes.TurnRunning)]
    [InlineData(ChatCodes.ConversationFull)]
    [InlineData(ChatCodes.ConversationNotFound)]
    public async Task AConversationThatCannotTakeTheMessageIsRefusedBeforeTheAuthorityIsAsked(string code)
    {
        this.GivenModels();
        if (code != ChatCodes.ConversationNotFound)
        {
            var running = code == ChatCodes.TurnRunning ? new ChatActiveTurn(Guid.NewGuid(), ChatTurnStatus.Running, this._time.GetUtcNow(), null, 1) : null;
            this.GivenConversation(null, running, code != ChatCodes.ConversationFull);
        }

        this.GivenAdmission(ExecutionAdmissionResult.Allowed);

        var refused = await this.SendAsync("What is open?");

        Assert.Equal(code, refused.Refusal!.Code);
        await this._admission.DidNotReceive()
            .AdmitChatTurnAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ExecutionPullRequest?>(), Arg.Any<CancellationToken>());
    }

    private ChatTurnCreate Created() =>
        (ChatTurnCreate)Assert.Single(this._turns.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(IChatTurnStore.CreateAsync)).GetArguments()[0]!;

    private void GivenAdmission(ExecutionAdmissionResult result)
    {
        this._admission.IsActive.Returns(true);
        this._admission.AdmitChatTurnAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ExecutionPullRequest?>(), Arg.Any<CancellationToken>()).Returns(result);
    }

    private void GivenConversation(ChatPullRequest? pullRequest, ChatActiveTurn? running, bool acceptsTurn = true) =>
        this._conversations.FindAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>())
            .Returns(
                new ChatConversationSummary(
                    ConversationId,
                    pullRequest is null ? ChatConversationKind.General : ChatConversationKind.PullRequest,
                    pullRequest,
                    null,
                    this._time.GetUtcNow(),
                    this._time.GetUtcNow(),
                    0,
                    0,
                    0,
                    null,
                    null,
                    running,
                    AcceptsTurn: acceptsTurn));

    private void GivenModels(string? reasoningLevel = null)
    {
        this._defaultModel = Model("gpt-default");
        var other = Model("gpt-other");
        this._connection = ClientConnection(this._defaultModel);
        var otherConnection = ClientConnection(other);
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([this._connection, otherConnection]);
        this._models =
        [
            new ChatModelUseRow(other.Id, otherConnection.Id, false, null),
            new ChatModelUseRow(this._defaultModel.Id, this._connection.Id, true, reasoningLevel),
        ];
    }

    private async Task<ChatConversationResult<ChatTurnAccepted>> SendAsync(
        string text,
        Guid? modelId = null,
        ChatViewContext? viewContext = null,
        Guid? agentId = null,
        Guid? skillId = null) =>
        await this.Sut().SendAsync(await this.GrantAsync(), ConversationId, new ChatMessageDraft(text, modelId, viewContext, agentId, skillId), null);

    private async Task<ChatConversationGrant> GrantAsync() =>
        (await new ChatConversationService(
                Substitute.For<IChatConversationStore>(),
                this._settings,
                this.Availability(),
                Substitute.For<IUserAccountAuditLog>())
            .AuthorizeAsync(ClientId, UserId)).Value!;

    private ChatAvailabilityService Availability() =>
        new(
            this._settings,
            new ChatModelCatalog(this._connections, Substitute.For<IAiConnectionScopeGuard>()),
            this._users,
            Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions()),
            CapabilityService(),
            this._definitions.Catalog(),
            Substitute.For<IProCursorGateway>());

    private ChatTurnService Sut() =>
        new(
            this._turns,
            this._conversations,
            this._settings,
            this.Availability(),
            this._definitions.Catalog(),
            new ChatBudgetCheck(TimeProvider.System, this._caps, this._spend),
            this._queue,
            this._cancellations,
            this._time,
            this._admission,
            audit: this._audit);
}
