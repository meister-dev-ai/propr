// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Interfaces;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

public sealed class ChatModelRulesTests
{
    [Fact]
    public void AVerifiedToolModelOfAnActiveClientConnectionIsAccepted()
    {
        var model = Model();

        Assert.Null(ChatModelRules.Refusal(ClientConnection(model), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AVerifiedToolModelOfATenantConnectionWithChatAllowedIsAccepted()
    {
        var model = Model();

        Assert.Null(ChatModelRules.Refusal(TenantConnection(model), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelWithoutToolUseIsRefused()
    {
        var model = Model(toolUse: false);

        Assert.Equal("The model does not support tool calls.", ChatModelRules.Refusal(ClientConnection(model), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelWithoutTheChatOperationKindIsRefused()
    {
        var model = Model(chat: false);

        Assert.Equal("The model does not support chat.", ChatModelRules.Refusal(ClientConnection(model), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelOfAConnectionWithoutVerificationIsRefused()
    {
        var model = Model();

        Assert.Equal(
            "The connection is not verified.",
            ChatModelRules.Refusal(ClientConnection(model, verified: false), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelOfAnInactiveClientConnectionIsRefused()
    {
        var model = Model();

        Assert.Equal(
            "The connection is not active.",
            ChatModelRules.Refusal(ClientConnection(model, active: false), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelOfATenantConnectionWithoutChatUseIsRefused()
    {
        var model = Model();

        Assert.Equal(
            "The tenant does not allow chat on this connection.",
            ChatModelRules.Refusal(TenantConnection(model, chatUseAllowed: false), model, ClientId, TenantId, null));
    }

    [Fact]
    public void AModelOfAnotherTenantOrAnotherClientIsRefused()
    {
        var model = Model();

        Assert.Equal(
            "The connection belongs to another tenant.",
            ChatModelRules.Refusal(TenantConnection(model, tenantId: OtherTenantId), model, ClientId, TenantId, null));
        Assert.Equal(
            "The connection belongs to another client.",
            ChatModelRules.Refusal(ClientConnection(model, clientId: OtherClientId), model, ClientId, TenantId, null));
    }

    // The scope guard applies the tenant's list of provider families and endpoint hosts, so its refusal refuses the model.
    [Fact]
    public async Task AModelOnAProviderThatTheTenantListDoesNotPermitIsRefused()
    {
        var model = Model();
        var connection = ClientConnection(model);
        var guard = Substitute.For<IAiConnectionScopeGuard>();
        guard.ValidateAsync(connection, TenantId, Arg.Any<CancellationToken>())
            .Returns("connection 'Mock' cannot be used because the tenant does not permit the provider family meisterdev/openAiCompatible.");

        var refusal = await ChatModelRules.RefusalAsync(connection, model, ClientId, TenantId, guard, CancellationToken.None);

        Assert.Equal("Connection 'Mock' cannot be used because the tenant does not permit the provider family meisterdev/openAiCompatible.", refusal);
    }

    // The runtime factory refuses a connection that is unavailable as it is stored, so the rules refuse it as well and
    // the settings, the availability and the runtime resolution agree with the factory.
    [Theory]
    [InlineData(AiConnectionUnavailableReason.ProviderFamilyAbsent, "The provider family 'acme/llm' of the connection is not installed.")]
    [InlineData(AiConnectionUnavailableReason.ProviderFamilyNotPermitted, "The tenant does not permit the provider family 'acme/llm' of the connection.")]
    [InlineData(AiConnectionUnavailableReason.EndpointNotPermitted, "The tenant does not permit an endpoint of the connection.")]
    [InlineData(AiConnectionUnavailableReason.StoredValueUnresolved, "The connection holds a stored value that this installation cannot resolve.")]
    public void AModelOfAnUnavailableConnectionIsRefusedWithTheReason(AiConnectionUnavailableReason reason, string expected)
    {
        var model = Model();
        var connection = ClientConnection(model) with
        {
            Availability = new AiConnectionAvailabilityDto(AiConnectionAvailabilityState.Unavailable, reason, "acme/llm", []),
        };

        Assert.Equal(expected, ChatModelRules.Refusal(connection, model, ClientId, TenantId, null));
    }

    [Fact]
    public void AReasoningLevelOutsideTheLevelsOfTheModelIsRefused()
    {
        var model = Model(reasoningLevels: ["low", "medium"]);

        Assert.NotNull(ChatModelRules.ReasoningLevelRefusal("high", model));
        Assert.Null(ChatModelRules.ReasoningLevelRefusal("medium", model));
        Assert.Null(ChatModelRules.ReasoningLevelRefusal(null, model));
    }
}
