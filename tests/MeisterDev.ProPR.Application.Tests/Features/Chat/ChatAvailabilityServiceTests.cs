// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Tests.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The availability check returns the code of the first check that fails. Each test leaves every later check failing
///     as well, so a check that ran too late would report the later code.
/// </summary>
public sealed class ChatAvailabilityServiceTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");

    private readonly IChatSettingsStore _store = Substitute.For<IChatSettingsStore>();
    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly IAiConnectionScopeGuard _guard = Substitute.For<IAiConnectionScopeGuard>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IProCursorGateway _proCursor = Substitute.For<IProCursorGateway>();
    private readonly DefinitionsFake _definitions = new();

    public ChatAvailabilityServiceTests()
    {
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByTenantAsync(TenantId, Arg.Any<CancellationToken>()).Returns([]);
        this._store.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new ChatStoredSettings([], ChatScopeSelection.Default, null, null));
        this._store.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._store.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._proCursor.IsConfigured.Returns(true);
    }

    // The tenant forbids chat, the caller holds no membership, and the client has no chat model and no scope, so a check of
    // the license that ran after another check would report the code of that check.
    [Fact]
    public async Task WithoutTheCapabilityTheAvailabilityAnswersChatUnlicensedBeforeEveryOtherCheck()
    {
        this.GivenClient(ChatPolicy.Forbidden, retentionDays: 14);

        var answer = await this.Sut(allowedByDefault: true, aiChat: false).GetAsync(ClientId, UserId);

        Assert.False(answer!.Available);
        Assert.Equal(ChatCodes.ChatUnlicensed, answer.Code);
        Assert.Equal(UnlicensedMessage, answer.Message);
        Assert.Empty(answer.Models);
        Assert.Null(answer.Scope);
        Assert.Equal(14, answer.RetentionDays);
        await this._users.DidNotReceiveWithAnyArgs().GetUserClientRolesAsync(default, default);
        await this._store.DidNotReceiveWithAnyArgs().GetSettingsAsync(default, default);
    }

    // A member who could chat with the capability reads chat_unlicensed without it, so no other condition makes up for the
    // license.
    [Fact]
    public async Task WithoutTheCapabilityAMemberWhoCouldChatReadsChatUnlicensed()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        this.GivenScope();
        var model = Model();
        var connection = ClientConnection(model);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        var licensed = await this.Sut().GetAsync(ClientId, UserId);
        var unlicensed = await this.Sut(aiChat: false).GetAsync(ClientId, UserId);

        Assert.True(licensed!.Available);
        Assert.False(unlicensed!.Available);
        Assert.Equal(ChatCodes.ChatUnlicensed, unlicensed.Code);
        Assert.Empty(unlicensed.Models);
        Assert.Null(unlicensed.Scope);
    }

    [Fact]
    public async Task AnUnknownClientHasNoAvailability()
    {
        this._store.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns((ChatClientContext?)null);

        Assert.Null(await this.Sut().GetAsync(ClientId, UserId));
    }

    [Fact]
    public async Task ATenantThatForbidsChatAnswersChatDisabledBeforeTheRole()
    {
        this.GivenClient(ChatPolicy.Forbidden);
        this.GivenRole(ClientRole.ClientViewer);

        var answer = await this.Sut(allowedByDefault: true).GetAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.ChatDisabled, answer!.Code);
        Assert.False(answer.Available);
        Assert.Empty(answer.Models);
        Assert.Null(answer.Scope);
    }

    [Fact]
    public async Task TheInstallationDefaultDecidesForATenantWithoutAPolicy()
    {
        this.GivenClient(ChatPolicy.InstallationDefault);
        this.GivenRole(ClientRole.ClientViewer);

        Assert.Equal(ChatCodes.ChatDisabled, (await this.Sut(allowedByDefault: false).GetAsync(ClientId, UserId))!.Code);
        Assert.Equal(ChatCodes.ChatRole, (await this.Sut(allowedByDefault: true).GetAsync(ClientId, UserId))!.Code);
    }

    [Fact]
    public async Task ATenantThatAllowsChatPassesWhenTheInstallationDefaultIsOff()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientViewer);

        Assert.Equal(ChatCodes.ChatRole, (await this.Sut(allowedByDefault: false).GetAsync(ClientId, UserId))!.Code);
    }

    // A platform administrator or a tenant administrator holds roles in the request without a stored membership.
    [Fact]
    public async Task ACallerWithoutAMembershipAnswersMembershipRequired()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, ClientRole>());

        Assert.Equal(ChatCodes.MembershipRequired, (await this.Sut().GetAsync(ClientId, UserId))!.Code);
        Assert.Equal(ChatCodes.MembershipRequired, (await this.Sut().GetAsync(ClientId, null))!.Code);
    }

    [Fact]
    public async Task AClientViewerAnswersChatRoleBeforeTheModels()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientViewer);

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.ChatRole, answer!.Code);
        Assert.Empty(answer.Models);
    }

    [Fact]
    public async Task AClientWithoutAChatModelAnswersNoChatModelBeforeTheScope()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.NoChatModel, answer!.Code);
        Assert.Equal(new ChatScopeSummary(0, 0, 0), answer.Scope);
    }

    // A stored model whose connection lost its verification is no chat model the user can use any more.
    [Fact]
    public async Task AStoredModelThatLostItsVerificationCountsAsNoChatModel()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        this.GivenScope();
        var model = Model();
        var connection = ClientConnection(model, verified: false);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        Assert.Equal(ChatCodes.NoChatModel, (await this.Sut().GetAsync(ClientId, UserId))!.Code);
    }

    [Fact]
    public async Task AClientWithAModelAndNoScopeAnswersScopeEmpty()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        var model = Model();
        var connection = ClientConnection(model);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.ScopeEmpty, answer!.Code);
        Assert.Single(answer.Models);
    }

    // ProCursor sources count only on an installation that runs ProCursor.
    [Fact]
    public async Task ProCursorSourcesWithoutProCursorDoNotFillTheScope()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        var model = Model();
        var connection = ClientConnection(model);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));
        this._store.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns([new ChatProCursorSourceCandidate(Guid.NewGuid(), "Docs", ProCursorSourceKind.Repository)]);

        this._proCursor.IsConfigured.Returns(false);
        Assert.Equal(ChatCodes.ScopeEmpty, (await this.Sut().GetAsync(ClientId, UserId))!.Code);

        this._proCursor.IsConfigured.Returns(true);
        var answer = await this.Sut().GetAsync(ClientId, UserId);
        Assert.True(answer!.Available);
        Assert.Equal(new ChatScopeSummary(0, 0, 1), answer.Scope);
    }

    [Fact]
    public async Task AClientUserWithAModelAndAScopeCanChat()
    {
        this.GivenClient(ChatPolicy.Allowed, retentionDays: 14);
        this.GivenRole(ClientRole.ClientUser);
        this.GivenScope();
        var model = Model("gpt-chat");
        var connection = ClientConnection(model);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.True(answer!.Available);
        Assert.Null(answer.Code);
        var listed = Assert.Single(answer.Models);
        Assert.Equal(model.Id, listed.Id);
        Assert.Equal("gpt-chat", listed.Name);
        Assert.True(listed.IsDefault);
        Assert.Equal(ChatPrompt.DefaultContextTokens, listed.ContextTokens);
        Assert.Equal(new ChatScopeSummary(1, 2, 0), answer.Scope);
        Assert.Equal(14, answer.RetentionDays);
        Assert.Equal(ChatInstallationOptions.MaxMessageCharacters, answer.MaxMessageCharacters);
    }

    // The chat shows the input of the last model call as a share of the input tokens that the model accepts.
    [Theory]
    [InlineData(200_000, 400_000, 200_000)]
    [InlineData(null, 400_000, 400_000)]
    public async Task AModelNamesTheInputTokensThatItAccepts(int? maxInputTokens, int? maxContextTokens, int expected)
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        this.GivenScope();
        var model = Model("gpt-chat") with { MaxInputTokens = maxInputTokens, MaxContextTokens = maxContextTokens };
        var connection = ClientConnection(model);
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal(expected, Assert.Single(answer!.Models).ContextTokens);
    }

    // The memberships of the caller list another client of the tenant; that membership gives no chat in this client.
    [Fact]
    public async Task AMembershipInAnotherClientDoesNotCount()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ClientRole> { [OtherClientId] = ClientRole.ClientAdministrator });

        var answer = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal(ChatCodes.MembershipRequired, answer!.Code);
        Assert.Empty(answer.Models);
        Assert.Null(answer.Scope);
    }

    // The runtime factory refuses a connection that is unavailable as it is stored, so its stored model is no usable
    // chat model.
    [Fact]
    public async Task AStoredModelOfAnUnavailableConnectionCountsAsNoChatModel()
    {
        this.GivenClient(ChatPolicy.Allowed);
        this.GivenRole(ClientRole.ClientUser);
        this.GivenScope();
        var model = Model();
        var connection = ClientConnection(model) with
        {
            Availability = new AiConnectionAvailabilityDto(
                AiConnectionAvailabilityState.Unavailable,
                AiConnectionUnavailableReason.ProviderFamilyAbsent,
                "acme/llm",
                []),
        };
        this.GivenModels(connection, new ChatModelUseRow(model.Id, connection.Id, true, null));

        Assert.Equal(ChatCodes.NoChatModel, (await this.Sut().GetAsync(ClientId, UserId))!.Code);
    }

    // The scope guard checks all connections with one call and is asked for a reason only for a connection that it
    // refuses.
    [Fact]
    public async Task TheCatalogChecksTheConnectionsWithOneCallOfTheScopeGuard()
    {
        var first = ClientConnection(Model("first"));
        var second = TenantConnection(Model("second"));
        var refused = ClientConnection(Model("refused"));
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([first, refused]);
        this._connections.GetByTenantAsync(TenantId, Arg.Any<CancellationToken>()).Returns([second]);
        this._guard.ValidateManyAsync(Arg.Any<IReadOnlyList<AiConnectionDto>>(), TenantId, Arg.Any<CancellationToken>())
            .Returns(new HashSet<Guid> { first.Id, second.Id });
        this._guard.ValidateAsync(refused, TenantId, Arg.Any<CancellationToken>()).Returns("connection 'refused' cannot be used.");

        var candidates = await new ChatModelCatalog(this._connections, this._guard).ListAsync(Client(ChatPolicy.Allowed), []);

        await this._guard.Received(1).ValidateManyAsync(
            Arg.Is<IReadOnlyList<AiConnectionDto>>(list => list.Count == 3),
            TenantId,
            Arg.Any<CancellationToken>());
        await this._guard.Received(1).ValidateAsync(Arg.Any<AiConnectionDto>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        Assert.Equal("Connection 'refused' cannot be used.", Assert.Single(candidates, candidate => !candidate.Selectable).Reason);
        Assert.Equal(2, candidates.Count(candidate => candidate.Selectable));
    }

    private void GivenClient(ChatPolicy policy, int? retentionDays = null) =>
        this._store.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(policy, retentionDays));

    private void GivenRole(ClientRole role) =>
        this._users.GetUserClientRolesAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ClientRole> { [ClientId] = role });

    private void GivenScope() =>
        this._store.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns([Scope("organization", Repository("acme/shop"), Repository("acme/billing"))]);

    private void GivenModels(AiConnectionDto connection, params ChatModelUseRow[] rows)
    {
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns([connection]);
        this._store.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new ChatStoredSettings(rows, ChatScopeSelection.Default, null, null));
    }

    // A caller who may not chat reads no names of instructions, skills and agents. A member reads them while the client has
    // no chat model, because the missing model does not hide the settings.
    [Fact]
    public async Task TheAnswerListsTheDefinitionsOnceTheCallerPassesTheRoleChecks()
    {
        this._store.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        this.GivenModels(ClientConnection(Model()));
        this._definitions.Instruction("Tone");
        this._definitions.Skill("Migration");
        this.GivenRole(ClientRole.ClientViewer);

        var viewer = await this.Sut().GetAsync(ClientId, UserId);
        this.GivenRole(ClientRole.ClientUser);
        var member = await this.Sut().GetAsync(ClientId, UserId);

        Assert.Equal((ChatCodes.ChatRole, 0, 0), (viewer!.Code, viewer.Definitions.Instructions.Count, viewer.Definitions.Skills.Count));
        Assert.Equal((ChatCodes.NoChatModel, "Tone"), (member!.Code, Assert.Single(member.Definitions.Instructions).Name));
        Assert.Contains("Migration", member.Definitions.Skills.Select(skill => skill.Name));
    }

    private ChatAvailabilityService Sut(bool allowedByDefault = false, bool aiChat = true) =>
        new(
            this._store,
            new ChatModelCatalog(this._connections, this._guard),
            this._users,
            Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions { AllowedByDefault = allowedByDefault }),
            CapabilityService(aiChat),
            this._definitions.Catalog(),
            this._proCursor);
}
