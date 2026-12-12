// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Repositories;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatSettingsServiceTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");

    private readonly IChatSettingsStore _store = Substitute.For<IChatSettingsStore>();
    private readonly IAiConnectionRepository _connections = Substitute.For<IAiConnectionRepository>();
    private readonly IAiConnectionScopeGuard _guard = Substitute.For<IAiConnectionScopeGuard>();
    private readonly List<AiConnectionDto> _clientConnections = [];
    private readonly List<AiConnectionDto> _tenantConnections = [];
    private readonly List<ChatScopeCandidate> _scopes = [];

    public ChatSettingsServiceTests()
    {
        this._store.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Allowed));
        this._store.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new ChatStoredSettings([], ChatScopeSelection.Default, null, null));
        this._store.ListScopeCandidatesAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => this._scopes.ToList());
        this._store.ListProCursorSourcesAsync(ClientId, Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(_ => this._clientConnections.ToList());
        this._connections.GetByTenantAsync(TenantId, Arg.Any<CancellationToken>()).Returns(_ => this._tenantConnections.ToList());
    }

    [Fact]
    public async Task ATenantThatForbidsChatRefusesTheReplacementAndHidesTheSettings()
    {
        this._store.GetClientAsync(ClientId, Arg.Any<CancellationToken>()).Returns(Client(ChatPolicy.Forbidden));
        var model = this.GivenClientModel();

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true)], AllScopes, UserId);
        var settings = await this.Sut().GetAsync(ClientId);

        Assert.Equal(ChatSettingsWriteOutcome.ChatDisabled, result.Outcome);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
        Assert.False(settings!.ChatAllowed);
        Assert.Empty(settings.Models);
        Assert.Null(settings.Scope);
    }

    [Fact]
    public async Task AReplacementStoresTheModelsWithTheirConnectionsAndTheRepositoriesWithTheIndexedPaths()
    {
        var clientModel = this.GivenClientModel();
        var tenantModel = Model("tenant-model");
        var tenantConnection = TenantConnection(tenantModel);
        this._tenantConnections.Add(tenantConnection);
        var scope = Scope("organization", new ChatRepository("acme", "acme", "r-1", "acme/shop"), Repository("acme/billing"));
        this._scopes.Add(scope);
        ChatSettingsReplacement? stored = null;
        _ = this._store.ReplaceAsync(Arg.Do<ChatSettingsReplacement>(replacement => stored = replacement), Arg.Any<CancellationToken>());

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [new ChatModelSelection(clientModel.Id, true, " High "), new ChatModelSelection(tenantModel.Id, false)],
            ScopeRequest(
                new ChatScopeSelection(
                    ChatScmScopeMode.Selected,
                    [new ChatScmScopeSelection(scope.ScopeId, [new ChatRepository("acme", "acme", "r-1", "wrong/path")])],
                    ChatProCursorSourceMode.None,
                    [])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Saved, result.Outcome);
        Assert.NotNull(stored);
        Assert.Equal(UserId, stored.ActorUserId);
        Assert.Collection(
            stored.Models,
            first =>
            {
                Assert.Equal(clientModel.Id, first.ConfiguredModelId);
                Assert.Equal(this._clientConnections[0].Id, first.ConnectionId);
                Assert.True(first.IsDefault);
                Assert.Equal("high", first.ReasoningLevel);
            },
            second =>
            {
                Assert.Equal(tenantConnection.Id, second.ConnectionId);
                Assert.False(second.IsDefault);
            });
        var repository = Assert.Single(Assert.Single(stored.Scope.ScmScopes).Repositories);
        Assert.Equal("acme/shop", repository.DisplayPath);
        Assert.Contains("gpt-chat (default) [reasoning high]", stored.AuditDetail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task AListWithoutExactlyOneDefaultIsRefused(int defaults)
    {
        var first = this.GivenClientModel("first");
        var second = this.GivenClientModel("second");

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [new ChatModelSelection(first.Id, defaults > 0), new ChatModelSelection(second.Id, defaults > 1)],
            AllScopes,
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Equal("Exactly one chat model must be the default.", result.Error);
    }

    [Fact]
    public async Task AnEmptyModelListIsStored()
    {
        var result = await this.Sut().ReplaceAsync(ClientId, [], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Saved, result.Outcome);
        await this._store.Received(1).ReplaceAsync(
            Arg.Is<ChatSettingsReplacement>(replacement => replacement.Models.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AModelThatBreaksARuleIsRefusedWithTheReason()
    {
        var model = Model(toolUse: false);
        this._clientConnections.Add(ClientConnection(model));

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true)], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Equal("The model 'gpt-chat' cannot be a chat model. The model does not support tool calls.", result.Error);
    }

    [Fact]
    public async Task AModelOfNoConnectionOfTheClientOrTenantIsRefused()
    {
        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(Guid.NewGuid(), true)], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task AReasoningLevelOutsideTheLevelsOfTheModelIsRefused()
    {
        var model = Model(reasoningLevels: ["low"]);
        this._clientConnections.Add(ClientConnection(model));

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true, "high")], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Contains("does not accept the reasoning level 'high'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScopesListedWithModeAllAreRefused()
    {
        var scope = Scope();
        this._scopes.Add(scope);

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            ScopeRequest(new ChatScopeSelection(ChatScmScopeMode.All, [new ChatScmScopeSelection(scope.ScopeId, [])], ChatProCursorSourceMode.All, [])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task AScopeThatIsNoEnabledScopeOfTheClientIsRefused()
    {
        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            ScopeRequest(new ChatScopeSelection(ChatScmScopeMode.Selected, [new ChatScmScopeSelection(Guid.NewGuid(), [])], ChatProCursorSourceMode.All, [])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task RepositoriesOfARepositoryScopeAreRefused()
    {
        var scope = Scope("repository", Repository("acme/shop"));
        this._scopes.Add(scope);

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            ScopeRequest(
                new ChatScopeSelection(
                    ChatScmScopeMode.Selected,
                    [new ChatScmScopeSelection(scope.ScopeId, [Repository("acme/shop")])],
                    ChatProCursorSourceMode.All,
                    [])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task ARepositoryThatTheIndexDoesNotListUnderTheScopeIsRefused()
    {
        var scope = Scope("organization", Repository("acme/shop"));
        this._scopes.Add(scope);

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            ScopeRequest(
                new ChatScopeSelection(
                    ChatScmScopeMode.Selected,
                    [new ChatScmScopeSelection(scope.ScopeId, [Repository("acme/billing")])],
                    ChatProCursorSourceMode.All,
                    [])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Contains("acme/billing", result.Error, StringComparison.Ordinal);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
    }

    // A non-nullable mode would read a missing value as its zero value, all, and widen a restricted scope.
    [Theory]
    [InlineData(true, false, "scope.scmScopeMode is required: all or selected.")]
    [InlineData(false, true, "scope.proCursorSourceMode is required: all, selected or none.")]
    public async Task AScopeWithoutBothModesIsRefusedAndNothingIsStored(bool withoutScmMode, bool withoutSourceMode, string error)
    {
        var request = new ChatScopeRequest(
            withoutScmMode ? null : ChatScmScopeMode.Selected,
            [],
            withoutSourceMode ? null : ChatProCursorSourceMode.None,
            []);

        var result = await this.Sut().ReplaceAsync(ClientId, [], request, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Equal(error, result.Error);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
    }

    // JSON can carry a number for an enum, so a mode outside the defined values reaches the service.
    [Fact]
    public async Task AModeOutsideTheDefinedValuesIsRefused()
    {
        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            new ChatScopeRequest((ChatScmScopeMode)5, [], ChatProCursorSourceMode.All, []),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
    }

    [Fact]
    public async Task AnEmptyModelEntryIsRefused()
    {
        var model = this.GivenClientModel();

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true), null], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Equal("An entry of models is empty.", result.Error);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
    }

    // The tenant forbade chat after the service checked the policy; the store found the change inside its transaction.
    [Fact]
    public async Task APolicyChangeThatTheStoreFindsRefusesTheReplacement()
    {
        var model = this.GivenClientModel();
        this._store.ReplaceAsync(Arg.Any<ChatSettingsReplacement>(), Arg.Any<CancellationToken>()).Returns(ChatSettingsWriteOutcome.ChatDisabled);

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true)], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.ChatDisabled, result.Outcome);
        Assert.Equal(ChatCodes.ChatDisabledMessage, result.Error);
        Assert.Null(result.Settings);
    }

    // A selected model, connection, scope or source was deleted after the validation; the store refused the insert. The
    // administrator gets a validation refusal that says to reload the settings.
    [Fact]
    public async Task ARowDeletedDuringTheSaveRefusesTheReplacementWithAReloadHint()
    {
        var model = this.GivenClientModel();
        this._store.ReplaceAsync(Arg.Any<ChatSettingsReplacement>(), Arg.Any<CancellationToken>()).Returns(ChatSettingsWriteOutcome.Invalid);

        var result = await this.Sut().ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true)], AllScopes, UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Null(result.Settings);
        Assert.EndsWith("Reload the chat settings and save them again.", result.Error, StringComparison.Ordinal);
    }

    // The store checks the policy again with the installation value that the service passes.
    [Fact]
    public async Task TheReplacementCarriesTheInstallationDefault()
    {
        ChatSettingsReplacement? stored = null;
        _ = this._store.ReplaceAsync(Arg.Do<ChatSettingsReplacement>(replacement => stored = replacement), Arg.Any<CancellationToken>());

        await this.Sut(allowedByDefault: true).ReplaceAsync(ClientId, [], AllScopes, UserId);

        Assert.True(stored!.InstallationAllowsChat);
    }

    // The real scope guard applies the tenant's list of provider families; the settings show its reason and the
    // replacement is refused with it.
    [Fact]
    public async Task AProviderThatTheTenantDoesNotPermitIsRefusedWithTheReasonOfThePolicy()
    {
        var model = this.GivenClientModel();
        var clients = Substitute.For<IClientRegistry>();
        clients.GetTenantIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns(TenantId);
        var policies = Substitute.For<ITenantProviderPolicyProvider>();
        var families = new AiProviderRegistry([]);

        // The list names a family that this installation does not have, so it permits no installed family.
        policies.GetForTenantAsync(TenantId, Arg.Any<CancellationToken>())
            .Returns(TenantProviderPolicy.FromStored(["Acme.Llm"], [], families));
        var guard = new AiConnectionScopeGuard(clients, policies, families);
        var sut = this.Sut(guard: guard);

        var settings = await sut.GetAsync(ClientId);
        var result = await sut.ReplaceAsync(ClientId, [new ChatModelSelection(model.Id, true)], AllScopes, UserId);

        var candidate = Assert.Single(settings!.Models);
        Assert.False(candidate.Selectable);
        Assert.Contains(
            "permitted provider list (permitted: none; entries no loaded provider family claims: 'Acme.Llm')", candidate.Reason, StringComparison.Ordinal);
        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
        Assert.Contains(candidate.Reason!, result.Error, StringComparison.Ordinal);
        await this._store.DidNotReceiveWithAnyArgs().ReplaceAsync(default!, default);
    }

    // A client can select many models with long names; the detail stays within the column of the audit history.
    [Fact]
    public async Task TheAuditDetailOfManyLongNamesStaysWithinTheColumn()
    {
        var models = Enumerable.Range(0, 40).Select(index => this.GivenClientModel($"model-{index:D2}-{new string('x', 180)}")).ToList();
        ChatSettingsReplacement? stored = null;
        _ = this._store.ReplaceAsync(Arg.Do<ChatSettingsReplacement>(replacement => stored = replacement), Arg.Any<CancellationToken>());

        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [.. models.Select((model, index) => new ChatModelSelection(model.Id, index == 0))],
            AllScopes,
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Saved, result.Outcome);
        Assert.True(
            stored!.AuditDetail.Length <= ChatAuditText.MaxDetailLength, stored.AuditDetail.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.StartsWith($"clientId={ClientId:D}; chatModels=40: model-00-", stored.AuditDetail, StringComparison.Ordinal);
        Assert.Matches(@"… \(\+\d+ more\); scmScopes=all; proCursorSources=all$", stored.AuditDetail);
    }

    [Fact]
    public async Task AProCursorSourceThatIsNoEnabledSourceOfTheClientIsRefused()
    {
        var result = await this.Sut().ReplaceAsync(
            ClientId,
            [],
            ScopeRequest(new ChatScopeSelection(ChatScmScopeMode.All, [], ChatProCursorSourceMode.Selected, [Guid.NewGuid()])),
            UserId);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task TheSettingsListTheChatModelsWithTheReasonForAModelThatCannotBeSelected()
    {
        var usable = this.GivenClientModel("usable");
        var withoutTools = Model("without-tools", toolUse: false) with { MaxInputTokens = 50_000, MaxContextTokens = 60_000 };
        var embedding = Model("embedding", chat: false);
        this._clientConnections.Add(ClientConnection(withoutTools));
        this._clientConnections.Add(ClientConnection(embedding));
        this._store.GetSettingsAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(
                new ChatStoredSettings([new ChatModelUseRow(usable.Id, this._clientConnections[0].Id, true, null)], ChatScopeSelection.Default, null, null));

        var settings = await this.Sut().GetAsync(ClientId);

        Assert.True(settings!.ChatAllowed);
        Assert.Equal(2, settings.Models.Count);
        var selected = Assert.Single(settings.Models, candidate => candidate.ConfiguredModelId == usable.Id);
        Assert.True(selected is { Selected: true, IsDefault: true, Selectable: true });
        var refused = Assert.Single(settings.Models, candidate => candidate.ConfiguredModelId == withoutTools.Id);
        Assert.False(refused.Selectable);
        Assert.Equal("The model does not support tool calls.", refused.Reason);
        Assert.Equal(50_000, refused.ContextTokens);
        Assert.Equal(ChatScopeSelection.Default.ScmScopeMode, settings.Scope!.ScmScopeMode);
    }

    private AiConfiguredModelDto GivenClientModel(string name = "gpt-chat")
    {
        var model = Model(name);
        this._clientConnections.Add(ClientConnection(model));
        return model;
    }

    private ChatSettingsService Sut(bool allowedByDefault = false, IAiConnectionScopeGuard? guard = null) =>
        new(
            this._store,
            new ChatModelCatalog(this._connections, guard ?? this._guard),
            Microsoft.Extensions.Options.Options.Create(new ChatInstallationOptions { AllowedByDefault = allowedByDefault }),
            null);
}
