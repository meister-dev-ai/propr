// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatConversationServiceTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ConversationId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly ChatRepository Shop = Repository("acme/shop");
    private static readonly ChatRepository Billing = Repository("acme/billing");

    private readonly IChatConversationStore _conversations = Substitute.For<IChatConversationStore>();
    private readonly IChatSettingsStore _settings = Substitute.For<IChatSettingsStore>();
    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IProCursorGateway _proCursor = Substitute.For<IProCursorGateway>();
    private readonly IUserAccountAuditLog _audit = Substitute.For<IUserAccountAuditLog>();
    private readonly ChatScopeCandidate _scope = Scope("organization", Shop, Billing);
    private ChatScopeSelection _selection = ChatScopeSelection.Default;
    private IReadOnlyList<ChatModelUseRow> _models = [];

    public ChatConversationServiceTests()
    {
        this._settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        this._settings.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(_ => new ChatStoredSettings(this._models, this._selection, null, null));
        this._settings.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => [this._scope]);
        this._settings.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByTenantAsync(TenantId, Arg.Any<CancellationToken>()).Returns([]);
        this._proCursor.IsConfigured.Returns(true);
        this._conversations.CreateAsync(Arg.Any<ChatConversationCreate>(), Arg.Any<CancellationToken>())
            .Returns(call => Summary(call.Arg<ChatConversationCreate>().Kind, call.Arg<ChatConversationCreate>().PullRequest));
        this.GivenRole(ClientRole.ClientUser);
    }

    // Without the capability, the request has no kind and the caller holds the role Client viewer, so a later check
    // would answer with another code.
    [Fact]
    public async Task WithoutTheCapabilityEveryRequestAnswersChatUnlicensedBeforeTheOtherChecks()
    {
        this.GivenRole(ClientRole.ClientViewer);

        var refused = await this.Sut(aiChat: false).AuthorizeAsync(ClientId, UserId);

        Assert.Equal(ChatRefusalKind.Forbidden, refused.Refusal!.Kind);
        Assert.Equal(ChatCodes.ChatUnlicensed, refused.Refusal.Code);
        Assert.Null(refused.Value);
    }

    [Fact]
    public async Task AClientViewerGetsChatRole()
    {
        this.GivenRole(ClientRole.ClientViewer);

        var refused = await this.Sut().AuthorizeAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.ChatRole, refused.Refusal!.Code);
    }

    // A platform administrator reaches the action without a membership, so the membership check refuses it.
    [Fact]
    public async Task ACallerWithoutMembershipGetsMembershipRequired()
    {
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, ClientRole>());

        var refused = await this.Sut().AuthorizeAsync(ClientId, UserId);
        var withoutUser = await this.Sut().AuthorizeAsync(ClientId, null);

        Assert.Equal(ChatCodes.MembershipRequired, refused.Refusal!.Code);
        Assert.Equal(ChatCodes.MembershipRequired, withoutUser.Refusal!.Code);
    }

    [Fact]
    public async Task AnUnknownClientIsNotFound()
    {
        this._settings.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns((ChatClientContext?)null);

        var refused = await this.Sut().AuthorizeAsync(ClientId, UserId);

        Assert.Equal(ChatRefusalKind.NotFound, refused.Refusal!.Kind);
        Assert.Null(refused.Refusal.Code);
    }

    [Fact]
    public async Task CreatingAConversationNeedsAUsableChatModel()
    {
        var sut = this.Sut();
        var grant = await this.GrantAsync(sut);

        var refused = await sut.CreateAsync(grant, ChatConversationKind.General, null);

        Assert.Equal(ChatRefusalKind.Conflict, refused.Refusal!.Kind);
        Assert.Equal(ChatCodes.NoChatModel, refused.Refusal.Code);
        await this._conversations.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    // The client has no chat model, so the chat is not available, and the user still reads, renames and deletes the own
    // conversations.
    [Fact]
    public async Task ReadingRenamingAndDeletingNeedNoChatModel()
    {
        this._conversations.ListAsync(UserId, ClientId, Arg.Any<ChatConversationQuery>(), Arg.Any<CancellationToken>())
            .Returns([Summary(ChatConversationKind.General, null)]);
        this._conversations.RenameAsync(UserId, ClientId, ConversationId, "Renamed", Arg.Any<CancellationToken>())
            .Returns(Summary(ChatConversationKind.General, null));
        this._conversations.DeleteAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>()).Returns(true);
        var sut = this.Sut();
        var grant = await this.GrantAsync(sut);

        var listed = await sut.ListAsync(grant, null, null, null, null, null);
        var renamed = await sut.RenameAsync(grant, ConversationId, "Renamed");
        var deleted = await sut.DeleteAsync(grant, ConversationId);

        Assert.Single(listed.Value!);
        Assert.NotNull(renamed.Value);
        Assert.Null(deleted);
    }

    [Fact]
    public async Task AGeneralChatIsCreatedForTheUserInTheTenantOfTheClient()
    {
        this.GivenModel();
        var sut = this.Sut();

        var created = await sut.CreateAsync(await this.GrantAsync(sut), ChatConversationKind.General, null);

        Assert.Equal(ChatConversationKind.General, created.Value!.Kind);
        await this._conversations.Received(1).CreateAsync(
            new ChatConversationCreate(TenantId, ClientId, UserId, ChatConversationKind.General, null),
            Arg.Any<CancellationToken>());
    }

    // The request names the host with a trailing slash and the repository in other case. The conversation stores the
    // values of the pull request list.
    [Fact]
    public async Task APrChatInTheScopeStoresTheIdentityOfThePullRequestList()
    {
        this.GivenModel();
        var listed = new ChatPullRequest(ScmProvider.Forgejo, "https://forgejo.example.test", "Acme/Shop", 1);
        this.GivenIndexed(new ChatIndexedPullRequest(this._scope.ConnectionId, Shop, listed));
        var sut = this.Sut();

        var created = await sut.CreateAsync(
            await this.GrantAsync(sut),
            ChatConversationKind.PullRequest,
            new ChatPullRequestReference(ScmProvider.Forgejo, "https://forgejo.example.test/", "acme/shop", 1));

        Assert.Equal(listed, created.Value!.PullRequest);
        await this._conversations.Received(1).CreateAsync(
            new ChatConversationCreate(TenantId, ClientId, UserId, ChatConversationKind.PullRequest, listed),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APrChatOfAPullRequestThatTheListDoesNotListIsNotInScope()
    {
        this.GivenModel();
        this.GivenIndexed();
        var sut = this.Sut();

        var refused = await sut.CreateAsync(await this.GrantAsync(sut), ChatConversationKind.PullRequest, PullRequestOne());

        Assert.Equal(ChatRefusalKind.Conflict, refused.Refusal!.Kind);
        Assert.Equal(ChatCodes.PullRequestNotInScope, refused.Refusal.Code);
        await this._conversations.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    // The chat scope lists the repository billing of the organization scope, and the pull request lies in shop.
    [Fact]
    public async Task APrChatOfARepositoryOutsideTheChatScopeIsNotInScope()
    {
        this.GivenModel();
        this._selection = new ChatScopeSelection(
            ChatScmScopeMode.Selected,
            [new ChatScmScopeSelection(this._scope.ScopeId, [Billing])],
            ChatProCursorSourceMode.None,
            []);
        this.GivenIndexed(
            new ChatIndexedPullRequest(
                this._scope.ConnectionId,
                Shop,
                new ChatPullRequest(ScmProvider.Forgejo, "https://forgejo.example.test", "acme/shop", 1)));
        var sut = this.Sut();

        var refused = await sut.CreateAsync(await this.GrantAsync(sut), ChatConversationKind.PullRequest, PullRequestOne());

        Assert.Equal(ChatCodes.PullRequestNotInScope, refused.Refusal!.Code);
    }

    // The index lists the repository under a connection that no SCM scope of the chat scope belongs to.
    [Fact]
    public async Task APrChatOfAnotherConnectionIsNotInScope()
    {
        this.GivenModel();
        this.GivenIndexed(
            new ChatIndexedPullRequest(
                Guid.NewGuid(),
                Shop,
                new ChatPullRequest(ScmProvider.Forgejo, "https://forgejo.example.test", "acme/shop", 1)));
        var sut = this.Sut();

        var refused = await sut.CreateAsync(await this.GrantAsync(sut), ChatConversationKind.PullRequest, PullRequestOne());

        Assert.Equal(ChatCodes.PullRequestNotInScope, refused.Refusal!.Code);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(ChatConversationKind.General, true)]
    [InlineData(ChatConversationKind.PullRequest, false)]
    public async Task AnInvalidCreateRequestIsRefusedBeforeTheAvailability(ChatConversationKind? kind, bool withPullRequest)
    {
        var sut = this.Sut();

        var refused = await sut.CreateAsync(await this.GrantAsync(sut), kind, withPullRequest ? PullRequestOne() : null);

        // The client has no chat model, so a check of the availability before the body would answer no_chat_model.
        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
        Assert.Null(refused.Refusal.Code);
    }

    [Theory]
    [InlineData("http", "acme/shop", 1)]
    [InlineData("https://forgejo.example.test", " ", 1)]
    [InlineData("https://forgejo.example.test", "acme/shop", 0)]
    [InlineData("https://user@forgejo.example.test", "acme/shop", 1)]
    public async Task APrChatNeedsACompletePullRequest(string host, string repository, int number)
    {
        this.GivenModel();
        var sut = this.Sut();

        var refused = await sut.CreateAsync(
            await this.GrantAsync(sut),
            ChatConversationKind.PullRequest,
            new ChatPullRequestReference(ScmProvider.Forgejo, host, repository, number));

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task TheListRefusesALimitOutsideTheRange(int limit)
    {
        var sut = this.Sut();

        var refused = await sut.ListAsync(await this.GrantAsync(sut), null, null, limit, null, null);

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
    }

    [Fact]
    public async Task TheListPassesTheFiltersAndTheDefaultPageSize()
    {
        this._conversations.ListAsync(UserId, ClientId, Arg.Any<ChatConversationQuery>(), Arg.Any<CancellationToken>()).Returns([]);
        var before = DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var sut = this.Sut();

        await sut.ListAsync(await this.GrantAsync(sut), ChatConversationKind.PullRequest, PullRequestOne(), null, before, ConversationId);

        await this._conversations.Received(1).ListAsync(
            UserId,
            ClientId,
            new ChatConversationQuery(
                ChatConversationKind.PullRequest,
                new PullRequestIdentity(ScmProvider.Forgejo, "https://forgejo.example.test", "acme/shop", 1),
                ChatConversationLimits.DefaultPageSize,
                new ChatConversationCursor(before, ConversationId)),
            Arg.Any<CancellationToken>());
    }

    // The identifier of the cursor separates conversations of the same time, so it has no meaning without the time.
    [Fact]
    public async Task TheListRefusesBeforeIdWithoutBefore()
    {
        var sut = this.Sut();

        var refused = await sut.ListAsync(await this.GrantAsync(sut), null, null, null, null, ConversationId);

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
        await this._conversations.DidNotReceiveWithAnyArgs().ListAsync(default, default, default!, default);
    }

    [Fact]
    public async Task TheListRefusesAnIncompleteFilterByPullRequest()
    {
        var sut = this.Sut();

        var refused = await sut.ListAsync(
            await this.GrantAsync(sut),
            null,
            new ChatPullRequestReference(ScmProvider.Forgejo, null, "acme/shop", null),
            null,
            null,
            null);

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \t ")]
    public async Task ARenameNeedsATitle(string? title)
    {
        var sut = this.Sut();

        var refused = await sut.RenameAsync(await this.GrantAsync(sut), ConversationId, title);

        Assert.Equal(ChatRefusalKind.Invalid, refused.Refusal!.Kind);
        await this._conversations.DidNotReceiveWithAnyArgs().RenameAsync(default, default, default, default!, default);
    }

    [Fact]
    public async Task ARenameStoresTheNormalizedTitle()
    {
        this._conversations.RenameAsync(UserId, ClientId, ConversationId, "Release notes", Arg.Any<CancellationToken>())
            .Returns(Summary(ChatConversationKind.General, null));
        var sut = this.Sut();

        var renamed = await sut.RenameAsync(await this.GrantAsync(sut), ConversationId, "  Release \n notes ");

        Assert.NotNull(renamed.Value);
    }

    [Fact]
    public async Task TheConversationOfAnotherUserIsNotFound()
    {
        var sut = this.Sut();
        var grant = await this.GrantAsync(sut);

        var read = await sut.GetAsync(grant, ConversationId);
        var renamed = await sut.RenameAsync(grant, ConversationId, "Title");
        var deleted = await sut.DeleteAsync(grant, ConversationId);

        Assert.Equal(ChatCodes.ConversationNotFound, read.Refusal!.Code);
        Assert.Equal(ChatRefusalKind.NotFound, read.Refusal.Kind);
        Assert.Equal(ChatCodes.ConversationNotFound, renamed.Refusal!.Code);
        Assert.Equal(ChatCodes.ConversationNotFound, deleted!.Code);
        this._audit.DidNotReceiveWithAnyArgs().ChatConversationDeleted(default, default, default);

        // The store looked for the conversation of the requesting user in the requesting client and found none.
        await this._conversations.Received(1).GetAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>());
        await this._conversations.Received(1).RenameAsync(UserId, ClientId, ConversationId, "Title", Arg.Any<CancellationToken>());
        await this._conversations.Received(1).DeleteAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>());
        await this._conversations.DidNotReceive().GetAsync(Arg.Is<Guid>(id => id != UserId), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await this._conversations.DidNotReceive().GetAsync(Arg.Any<Guid>(), Arg.Is<Guid>(id => id != ClientId), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADiscardedCommentAnswersWithItsStateAndAMissingOneWithARefusal()
    {
        var (posted, missing) = (Guid.NewGuid(), Guid.NewGuid());
        this._conversations.DiscardCommentAsync(UserId, ClientId, ConversationId, posted, Arg.Any<CancellationToken>())
            .Returns(ChatPreparedCommentState.Posted);
        this._conversations.DiscardCommentAsync(UserId, ClientId, ConversationId, missing, Arg.Any<CancellationToken>())
            .Returns((ChatPreparedCommentState?)null);
        var sut = this.Sut();
        var grant = await this.GrantAsync(sut);

        Assert.Equal(ChatPreparedCommentState.Posted, (await sut.DiscardCommentAsync(grant, ConversationId, posted)).Value!.State);
        Assert.Equal(ChatCodes.ConversationNotFound, (await sut.DiscardCommentAsync(grant, ConversationId, missing)).Refusal!.Code);
    }

    [Fact]
    public async Task ADeletionIsRecordedInTheAuditLog()
    {
        this._conversations.DeleteAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>()).Returns(true);
        var sut = this.Sut();

        var refused = await sut.DeleteAsync(await this.GrantAsync(sut), ConversationId);

        Assert.Null(refused);
        this._audit.Received(1).ChatConversationDeleted(UserId, ClientId, ConversationId);
    }

    // The arguments of a tool call and the result of a tool stay out of the answer.
    [Fact]
    public async Task TheReadReturnsTheTextsAndTheStepsWithoutToolArgumentsAndResults()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new ChatModelReference(Guid.NewGuid(), Guid.NewGuid());
        var turn = Guid.NewGuid();
        this._conversations.GetAsync(UserId, ClientId, ConversationId, Arg.Any<CancellationToken>()).Returns(
            new ChatStoredConversation(
                Summary(ChatConversationKind.General, null),
                [
                    new ChatStoredMessage(
                        Guid.NewGuid(), 1, turn, ChatMessageRole.User, ChatMessageStatus.Completed,
                        new ChatMessageContent("Why?", new ChatViewContext("changes", "src/a.cs", 3, 9)), null, null, now),
                    new ChatStoredMessage(
                        Guid.NewGuid(), 2, turn, ChatMessageRole.Assistant, ChatMessageStatus.Completed,
                        new ChatMessageContent(ToolCalls: [new ChatToolCall("c1", "read_file", "{\"path\":\"src/secret.cs\",\"marker\":\"arguments-only\"}")]),
                        new ChatMessageUsage(model, 10, 2, 0.01m), null, now),
                    new ChatStoredMessage(
                        Guid.NewGuid(), 3, turn, ChatMessageRole.Tool, ChatMessageStatus.Completed,
                        new ChatMessageContent(
                            ToolResult: new ChatToolResult("c1", "read_file", "file body", "Read src/secret.cs", ChatToolOutcome.Failed, 40)),
                        null, null, now),
                ]));
        var sut = this.Sut();

        var read = await sut.GetAsync(await this.GrantAsync(sut), ConversationId);

        var messages = read.Value!.Messages;
        Assert.Equal("Why?", messages[0].Text);
        Assert.Equal("src/a.cs", messages[0].ViewContext!.Path);
        Assert.Equal(model, messages[1].Usage!.Model);
        Assert.Null(messages[2].Text);
        Assert.Equal("read_file", messages[2].ToolName);
        Assert.Equal("Read src/secret.cs", messages[2].ToolSummary);
        Assert.Equal((ChatToolOutcome.Failed, 40L, 9), (messages[2].ToolOutcome, messages[2].ToolDurationMs, messages[2].ToolCharacters));
        Assert.Equal((null, null, null), (messages[1].ToolOutcome, messages[1].ToolDurationMs, messages[1].ToolCharacters));

        // The answer as the API writes it holds no field for the arguments or the result, and none of their values.
        var json = JsonSerializer.Serialize(messages, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        string[] fields =
        [
            "id", "sequence", "turnId", "role", "status", "text", "viewContext", "toolName", "toolSummary", "toolOutcome", "toolDurationMs", "toolCharacters",
            "usage", "errorCode", "createdAt", "agent", "skill", "comment",
        ];
        Assert.All(
            document.RootElement.EnumerateArray(),
            message => Assert.Equal(fields, message.EnumerateObject().Select(property => property.Name)));
        Assert.DoesNotContain("file body", json, StringComparison.Ordinal);
        Assert.DoesNotContain("arguments-only", json, StringComparison.Ordinal);
    }

    private static ChatPullRequestReference PullRequestOne() =>
        new(ScmProvider.Forgejo, "https://forgejo.example.test", "acme/shop", 1);

    private static ChatConversationSummary Summary(ChatConversationKind kind, ChatPullRequest? pullRequest) =>
        new(ConversationId, kind, pullRequest, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 0, 0, null, null);

    private void GivenRole(ClientRole role) =>
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ClientRole> { [ClientId] = role });

    private void GivenModel()
    {
        var model = Model();
        AiConnectionDto connection = ClientConnection(model);
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([connection]);
        this._models = [new ChatModelUseRow(model.Id, connection.Id, true, null)];
    }

    private void GivenIndexed(params ChatIndexedPullRequest[] indexed) =>
        this._conversations.FindIndexedPullRequestsAsync(ClientId, Arg.Any<PullRequestIdentity>(), Arg.Any<CancellationToken>())
            .Returns(indexed);

    private async Task<ChatConversationGrant> GrantAsync(ChatConversationService sut) =>
        (await sut.AuthorizeAsync(ClientId, UserId)).Value!;

    private ChatConversationService Sut(bool aiChat = true)
    {
        var availability = new ChatAvailabilityService(
            this._settings,
            new ChatModelCatalog(this._connections, Substitute.For<IAiConnectionScopeGuard>()),
            this._users,
            Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions()),
            CapabilityService(aiChat),
            new DefinitionsFake().Catalog(),
            this._proCursor);
        return new ChatConversationService(this._conversations, this._settings, availability, this._audit);
    }
}
