// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Repositories;
using Microsoft.Extensions.AI;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

/// <summary>
///     The resolver decides WHICH connection, model, and protocol a purpose maps to; building the runtime is the
///     factory's single responsibility. These tests therefore assert the selection and the hand-off, not the
///     driver interactions that now happen one layer down.
/// </summary>
public sealed class AiRuntimeResolverTests
{
    private const string UnlicensedMessage = "This installation's license does not cover the AI chat.";

    private static readonly Guid ClientId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000042");

    private readonly IAiConnectionRepository _repository = Substitute.For<IAiConnectionRepository>();
    private readonly IAiRuntimeFactory _runtimeFactory = Substitute.For<IAiRuntimeFactory>();

    [Fact]
    public async Task ResolveChatRuntimeAsync_UsesPurposeBindingWithoutReadingGenericActiveProfile()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut().ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
        this._runtimeFactory.Received(1).CreateChatRuntime(connection, model, binding, Arg.Any<string?>());
        await this._repository.DidNotReceive().GetActiveForClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveChatRuntimeForModelAsync_BuildsRuntimeFromModelBinding()
    {
        var (connection, model, binding) = Chat("gpt-5.3-codex");
        this._repository.GetModelBindingAsync(ClientId, model.Id, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut().ResolveChatRuntimeForModelAsync(ClientId, model.Id, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_NoBinding_ThrowsWithoutFallingBackToActiveProfile()
    {
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns((AiResolvedPurposeBindingDto?)null);

        // The distinct type is the contract callers act on: an optional purpose degrades to non-AI behaviour on this
        // exception alone, so a fault must not arrive wearing the same type and be mistaken for an unmapped purpose.
        var exception = await Assert.ThrowsAsync<AiPurposeBindingNotConfiguredException>(() => this.Sut().ResolveChatRuntimeAsync(
            ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Equal(AiPurpose.ReviewDefault, exception.Purpose);
        Assert.Contains("No active AI binding is configured", exception.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<InvalidOperationException>(exception);
        await this._repository.DidNotReceive().GetActiveForClientAsync(ClientId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_ModelWithoutChatSupport_DoesNotBuildARuntime()
    {
        var model = AiConnectionTestFactory.CreateEmbeddingModel("text-embedding-3-small", 1536);
        var binding = AiConnectionTestFactory.CreateBinding(AiPurpose.ReviewDefault, model);
        var connection = AiConnectionTestFactory.CreateConnection(ClientId, [model], [binding]);
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => this.Sut().ResolveChatRuntimeAsync(
            ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Contains("does not support chat", exception.Message, StringComparison.Ordinal);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    // A purpose mapped to a logical model resolves through the catalog, bypassing the purpose-binding path.
    [Fact]
    public async Task ResolveChatRuntimeAsync_MappedPurpose_ResolvesViaLogicalModel()
    {
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        var runtime = Substitute.For<IResolvedAiChatRuntime>();
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.ReviewTriage, Arg.Any<CancellationToken>()).Returns("triage-role");
        logicalResolver
            .ResolveChatRuntimeAsync(ClientId, "triage-role", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelChatRuntime(runtime, "triage-role", LogicalModelLayer.ClientOverride, "medium"));

        var result = await this.Sut(logicalResolver, catalog).ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewTriage, CancellationToken.None);

        Assert.Same(runtime, result);
        await this._repository.DidNotReceive()
            .GetActiveBindingForPurposeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>());
    }

    // An embedding purpose mapped to a logical model resolves through the catalog.
    [Fact]
    public async Task ResolveEmbeddingRuntimeAsync_MappedPurpose_ResolvesViaLogicalModel()
    {
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        var runtime = Substitute.For<IResolvedAiEmbeddingRuntime>();
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.EmbeddingDefault, Arg.Any<CancellationToken>()).Returns("embed-role");
        logicalResolver
            .ResolveEmbeddingRuntimeAsync(
                ClientId, "embed-role", Arg.Any<int?>(), Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelEmbeddingRuntime(runtime, "embed-role", LogicalModelLayer.TenantCatalog));

        var result = await this.Sut(logicalResolver, catalog)
            .ResolveEmbeddingRuntimeAsync(ClientId, AiPurpose.EmbeddingDefault, 1536, CancellationToken.None);

        Assert.Same(runtime, result);
        await this._repository.DidNotReceive()
            .GetActiveBindingForPurposeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>());
    }

    // With the logical-model layer available but the purpose unmapped, resolution uses the purpose-binding path
    // unchanged.
    [Fact]
    public async Task ResolveChatRuntimeAsync_UnmappedPurposeWithLayerPresent_UsesBindingPath()
    {
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>()).Returns((string?)null);
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut(logicalResolver, catalog)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
        await logicalResolver.DidNotReceive().ResolveChatRuntimeAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    // A purpose that resolves through a binding takes the level of the binding in the place of a logical model's level:
    // a call that states no level runs at it, and the evidence judge keeps its own level above it.
    [Fact]
    public async Task ResolveChatRuntimeAsync_AppliesTheLevelOfThePurposeBinding()
    {
        var (connection, model, binding) = Chat("gpt-6.1-terra");
        var levelled = binding with { ReasoningLevel = "high" };
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewHighEffort, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, levelled));
        var inner = Substitute.For<IChatClient>();
        ChatOptions? sent = null;
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Do<ChatOptions?>(options => sent = options), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        this._runtimeFactory.CreateChatRuntime(connection, model, levelled, Arg.Any<string?>()).Returns(
            new ResolvedAiChatRuntime(connection, model, levelled, inner, new AgentReviewRuntimeCapabilities(false, false, false, PrefersResponsesApi: true)));

        var runtime = await this.Sut().ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewHighEffort, CancellationToken.None);
        await runtime.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "review")], new ChatOptions());

        Assert.Equal("high", runtime.LogicalModelReasoningLevel);
        Assert.Null(runtime.PurposeReasoningLevel);
        Assert.Equal("high", runtime.Capabilities.ConfiguredReasoningLevel);
        Assert.Equal("high", sent!.ShapedReasoningLevel());
    }

    private static (AiConnectionDto Connection, AiConfiguredModelDto Model, AiPurposeBindingDto Binding) Chat(string remoteModelId)
    {
        var model = AiConnectionTestFactory.CreateChatModel(remoteModelId);
        var binding = AiConnectionTestFactory.CreateBinding(AiPurpose.ReviewDefault, model);
        return (AiConnectionTestFactory.CreateConnection(ClientId, [model], [binding]), model, binding);
    }

    // Defence in depth for the allow-list: the legacy purpose-binding path consults no connection scope guard, so
    // a profile bound before the policy changed would otherwise still run on a provider the tenant has forbidden.
    [Fact]
    public async Task ResolveChatRuntimeAsync_RefusesAProviderTheTenantNoLongerPermits()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var policies = Substitute.For<ITenantProviderPolicyProvider>();
        policies.GetForClientAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new TenantProviderPolicy(["meisterdev/openAiCompatible"]));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => this.Sut(providerPolicies: policies)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Contains("permitted provider list", exception.Message, StringComparison.Ordinal);
        // Refused before the runtime is built, so no credential is used.
        this._runtimeFactory.DidNotReceive().CreateChatRuntime(
            Arg.Any<AiConnectionDto>(),
            Arg.Any<AiConfiguredModelDto>(),
            Arg.Any<AiPurposeBindingDto>(),
            Arg.Any<string?>());
    }

    // A tenant whose allow-list entries this build cannot name permits nothing, so the runtime path refuses every
    // profile. The refusal has to name the entry, or the operator sees a review stop with no way to find out why.
    [Fact]
    public async Task ResolveChatRuntimeAsync_RefusesWhenTheAllowListNamesNoFamilyThisBuildKnows()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        // The policy is read before the substitute policy provider is configured: building one inside
        // Returns() would attach the return value to the substitute registry's own call.
        var unreadable = TenantProviderPolicy.FromStored(["Acme.Llm"], [], DeclaringProviderFamilies.None());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => this
            .Sut(providerPolicies: Policies(unreadable))
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Contains("Acme.Llm", exception.Message, StringComparison.Ordinal);
        this._runtimeFactory.DidNotReceive().CreateChatRuntime(
            Arg.Any<AiConnectionDto>(),
            Arg.Any<AiConfiguredModelDto>(),
            Arg.Any<AiPurposeBindingDto>(),
            Arg.Any<string?>());
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_PermittedProviderStillResolves()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);
        var policies = Substitute.For<ITenantProviderPolicyProvider>();
        policies.GetForClientAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(new TenantProviderPolicy([connection.ProviderKind]));

        var runtime = await this.Sut(providerPolicies: policies)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    // The destination half of the same policy, on the same path. A provider family says how the traffic is
    // shaped and not who receives it, so a profile pointed at a host the tenant has not permitted is refused
    // here as well; otherwise a permitted family reaches a forbidden endpoint.
    [Fact]
    public async Task ResolveChatRuntimeAsync_RefusesAnEndpointHostTheTenantDoesNotPermit()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.Sut(providerPolicies: Policies(new TenantProviderPolicy([], ["opencode.ai"])))
                .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Contains("api.test.com", exception.Message, StringComparison.Ordinal);
        Assert.Contains("permitted endpoint list", exception.Message, StringComparison.Ordinal);
        // Refused before the runtime is built, so no credential is used.
        this._runtimeFactory.DidNotReceive().CreateChatRuntime(
            Arg.Any<AiConnectionDto>(),
            Arg.Any<AiConfiguredModelDto>(),
            Arg.Any<AiPurposeBindingDto>(),
            Arg.Any<string?>());
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_PermittedEndpointHostStillResolves()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut(providerPolicies: Policies(new TenantProviderPolicy([], ["api.test.com"])))
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    // Every host the family reaches has to be permitted, not just the one the connection was pointed at. A
    // permitted base URL carrying the family's other hosts in with it would leave the restriction naming one
    // destination and admitting several.
    [Fact]
    public async Task ResolveChatRuntimeAsync_RefusesADeclaredHostTheTenantDoesNotPermit()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.Sut(
                    providerPolicies: Policies(new TenantProviderPolicy([], ["api.test.com"])),
                    providerDrivers: Reaching(connection.ProviderKind, "auth.vendor.example"))
                .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None));

        Assert.Contains("auth.vendor.example", exception.Message, StringComparison.Ordinal);
        Assert.Contains("permitted endpoint list", exception.Message, StringComparison.Ordinal);

        // Refused before the runtime is built, so no credential is used.
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_ADeclaredHostTheTenantPermitsStillResolves()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut(
                providerPolicies: Policies(new TenantProviderPolicy([], ["api.test.com", "auth.vendor.example"])),
                providerDrivers: Reaching(connection.ProviderKind, "auth.vendor.example"))
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    // The other two entry points share the same refusal, so a forbidden host is refused whichever one resolves
    // the connection.
    [Fact]
    public async Task ResolveChatRuntimeForModelAsync_RefusesAnEndpointHostTheTenantDoesNotPermit()
    {
        var (connection, model, binding) = Chat("gpt-4.1");
        this._repository.GetModelBindingAsync(ClientId, model.Id, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.Sut(providerPolicies: Policies(new TenantProviderPolicy([], ["opencode.ai"])))
                .ResolveChatRuntimeForModelAsync(ClientId, model.Id, CancellationToken.None));

        Assert.Contains("permitted endpoint list", exception.Message, StringComparison.Ordinal);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    [Fact]
    public async Task ResolveEmbeddingRuntimeAsync_RefusesAnEndpointHostTheTenantDoesNotPermit()
    {
        var model = AiConnectionTestFactory.CreateEmbeddingModel("text-embedding-3-small");
        var binding = AiConnectionTestFactory.CreateBinding(AiPurpose.EmbeddingDefault, model);
        var connection = AiConnectionTestFactory.CreateConnection(ClientId, [model], [binding]);
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.EmbeddingDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.Sut(providerPolicies: Policies(new TenantProviderPolicy([], ["opencode.ai"])))
                .ResolveEmbeddingRuntimeAsync(ClientId, AiPurpose.EmbeddingDefault, 1536, CancellationToken.None));

        Assert.Contains("permitted endpoint list", exception.Message, StringComparison.Ordinal);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateEmbeddingRuntime(null!, null!, null!, null!, 0);
    }

    // The endpoint restriction reads the profile's base URL, and a profile that carries none is not refused for
    // that alone: under a family-only policy it resolves exactly as before. What a host restriction does with a
    // base URL it cannot read is the policy's own rule, asserted where the policy is tested.
    [Fact]
    public async Task ResolveChatRuntimeAsync_ConnectionWithNoBaseUrl_IsNotRefusedByTheEndpointLeg()
    {
        var model = AiConnectionTestFactory.CreateChatModel("gpt-4.1");
        var binding = AiConnectionTestFactory.CreateBinding(AiPurpose.ReviewDefault, model);
        var connection = AiConnectionTestFactory.CreateConnection(ClientId, [model], [binding], baseUrl: string.Empty);
        this._repository.GetActiveBindingForPurposeAsync(ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(new AiResolvedPurposeBindingDto(connection, model, binding));
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(connection, model, binding, Arg.Any<string?>()).Returns(expected);

        var runtime = await this.Sut(providerPolicies: Policies(new TenantProviderPolicy([connection.ProviderKind])))
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.ReviewDefault, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_WithNoBindingAnywhere_FallsBackToARelatedPurposesLogicalModel()
    {
        // The failure this closes: a client that configures models exclusively as logical models has no connection
        // binding for the binding-side chain to walk, so a purpose it has not mapped resolved to nothing at all,
        // which is how a newly introduced purpose ends up unusable on an installation that has every model it needs.
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.InsightsClassification, Arg.Any<CancellationToken>())
            .Returns((string?)null);
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.ReviewTriage, Arg.Any<CancellationToken>())
            .Returns("triage-role");
        this._repository
            .GetActiveBindingForPurposeAsync(ClientId, AiPurpose.InsightsClassification, Arg.Any<CancellationToken>())
            .Returns((AiResolvedPurposeBindingDto?)null);

        var expected = Substitute.For<IResolvedAiChatRuntime>();
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        logicalResolver.ResolveChatRuntimeAsync(ClientId, "triage-role", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelChatRuntime(expected, "triage-role", LogicalModelLayer.ClientOverride, "medium"));

        var runtime = await this.Sut(logicalResolver, catalog)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.InsightsClassification, CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_TheFallbackIsALastResortAndNeverOvertakesADirectMapping()
    {
        // Strictly additive: a purpose that resolves today must resolve to exactly the same model afterwards.
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.InsightsClassification, Arg.Any<CancellationToken>())
            .Returns("insights-role");
        catalog.GetPurposeRoleAsync(ClientId, AiPurpose.ReviewTriage, Arg.Any<CancellationToken>())
            .Returns("triage-role");

        var expected = Substitute.For<IResolvedAiChatRuntime>();
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        logicalResolver.ResolveChatRuntimeAsync(ClientId, "insights-role", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelChatRuntime(expected, "insights-role", LogicalModelLayer.ClientOverride, "medium"));

        var runtime = await this.Sut(logicalResolver, catalog)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.InsightsClassification, CancellationToken.None);

        Assert.Same(expected, runtime);
        // The binding lookup is not even reached, let alone the fallback chain.
        await this._repository.DidNotReceive().GetActiveBindingForPurposeAsync(
            Arg.Any<Guid>(),
            Arg.Any<AiPurpose>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveChatRuntimeAsync_WithNothingMappedAnywhereStillReportsTheUnconfiguredPurpose()
    {
        var catalog = Substitute.For<ILogicalModelCatalogRepository>();
        catalog.GetPurposeRoleAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        this._repository
            .GetActiveBindingForPurposeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns((AiResolvedPurposeBindingDto?)null);

        await Assert.ThrowsAsync<AiPurposeBindingNotConfiguredException>(() => this.Sut(Substitute.For<ILogicalModelResolver>(), catalog)
            .ResolveChatRuntimeAsync(ClientId, AiPurpose.InsightsClassification, CancellationToken.None));
    }

    /// <summary>A registry whose one family declares <paramref name="hostPatterns" /> as what it reaches.</summary>
    /// <param name="providerKind">The family the declaration belongs to.</param>
    /// <param name="hostPatterns">The hosts it declares.</param>
    private static IAiProviderDriverRegistry Reaching(string providerKind, params string[] hostPatterns)
    {
        return DeclaringProviderFamilies.Declaring(
            providerKind,
            DeclaringProviderFamilies.DeclarationWith(providerKind) with { ReachedHostPatterns = hostPatterns });
    }

    private static ITenantProviderPolicyProvider Policies(TenantProviderPolicy? policy = null)
    {
        var policies = Substitute.For<ITenantProviderPolicyProvider>();
        policies.GetForClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(policy ?? TenantProviderPolicy.Unrestricted);
        return policies;
    }

    // Every resolver is built against a stated policy. A test that is not about the policy states an unrestricted
    // one, so nothing here depends on what an absent policy provider would have done. The registry defaults to
    // one that serves no family, so a test about the base URL is not also a test about a declaration.
    // A client uses a model of a tenant connection for chat: the resolver loads the connection by its identifier, because
    // a tenant connection belongs to no client, and builds the runtime with the level of the stored permission.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_BuildsTheRuntimeOfATenantConnectionModel()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, "high");
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(
                connection,
                model,
                Arg.Is<AiPurposeBindingDto>(binding => binding.ReasoningLevel == "high" && binding.ProtocolMode == ProviderDeclaredProtocolModes.Auto),
                Arg.Any<string?>())
            .Returns(expected);

        var runtime = await this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_RefusesAModelOfAnotherTenant()
    {
        var (connection, model) = TenantChatConnection(Guid.NewGuid());
        var (uses, guard, clients) = this.ChatUse(model, connection, Guid.NewGuid(), null);

        var exception = await Assert.ThrowsAsync<ChatModelNotAllowedException>(() => this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None));

        Assert.Equal("The connection belongs to another tenant.", exception.Message);
        Assert.Equal("model_not_allowed", exception.Code);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    // A model that the client no longer allows is refused even though its connection is still usable.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_RefusesAModelWithoutAStoredPermission()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, null);
        uses.GetModelUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, Arg.Any<CancellationToken>()).Returns((ChatModelUseRow?)null);

        await Assert.ThrowsAsync<ChatModelNotAllowedException>(() => this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None));
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    // The level of the stored permission reaches the request that the runtime sends, as the level of a logical model does.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_AppliesTheLevelOfTheStoredPermission()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, "high");
        var inner = Substitute.For<IChatClient>();
        ChatOptions? sent = null;
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Do<ChatOptions?>(options => sent = options), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        this._runtimeFactory.CreateChatRuntime(connection, model, Arg.Any<AiPurposeBindingDto>(), Arg.Any<string?>())
            .Returns(call => new ResolvedAiChatRuntime(
                connection,
                model,
                call.ArgAt<AiPurposeBindingDto>(2),
                inner,
                new AgentReviewRuntimeCapabilities(false, false, false, PrefersResponsesApi: true)));

        var runtime = await this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None);
        await runtime.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "question")], new ChatOptions());

        Assert.Equal("high", runtime.LogicalModelReasoningLevel);
        Assert.Equal("high", sent!.ShapedReasoningLevel());
    }

    // A queued chat turn stored the level of the permission when ProPR accepted the message, and that level replaces the
    // level that the permission holds now. A turn that stored no level answers with the default level of the model. The
    // permission itself is still checked.
    [Theory]
    [InlineData("low", "low")]
    [InlineData(null, null)]
    public async Task ResolveChatRuntimeForUseAsync_AppliesAStoredLevelInPlaceOfTheLevelOfThePermission(string? stored, string? expected)
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, "high");
        var inner = Substitute.For<IChatClient>();
        ChatOptions? sent = null;
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Do<ChatOptions?>(options => sent = options), Arg.Any<CancellationToken>())
            .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        this._runtimeFactory.CreateChatRuntime(connection, model, Arg.Any<AiPurposeBindingDto>(), Arg.Any<string?>())
            .Returns(call => new ResolvedAiChatRuntime(
                connection,
                model,
                call.ArgAt<AiPurposeBindingDto>(2),
                inner,
                new AgentReviewRuntimeCapabilities(false, false, false, PrefersResponsesApi: true)));

        var runtime = await this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, new AiReasoningLevelOverride(stored), CancellationToken.None);
        await runtime.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "question")], new ChatOptions());

        Assert.Equal(expected, runtime.LogicalModelReasoningLevel);
        Assert.Equal(expected, sent!.ShapedReasoningLevel());
        await uses.Received(1).GetModelUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, Arg.Any<CancellationToken>());
    }

    // The real scope guard applies the tenant's list of provider families. A permission stored before the tenant changed
    // the list is refused with the reason of the policy, before a runtime is built.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_RefusesAProviderThatTheTenantDoesNotPermit()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, _, clients) = this.ChatUse(model, connection, tenantId, null);

        // The policy is read before the substitute policy provider is configured, as in the tests above.
        var restricted = TenantProviderPolicy.FromStored(["Acme.Llm"], [], DeclaringProviderFamilies.None());
        var policies = Substitute.For<ITenantProviderPolicyProvider>();
        policies.GetForTenantAsync(tenantId, Arg.Any<CancellationToken>()).Returns(restricted);
        var guard = new AiConnectionScopeGuard(clients, policies, DeclaringProviderFamilies.None());

        var exception = await Assert.ThrowsAsync<ChatModelNotAllowedException>(() => this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients)
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None));

        Assert.Contains("'Acme.Llm'", exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("Connection ", exception.Message, StringComparison.Ordinal);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    // Without the capability ai-chat, the resolver refuses a chat model before it reads the permission of the client, so a
    // model that the client selected while the capability was available is refused as well.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_WithoutTheCapabilityRefusesBeforeItReadsThePermission()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, null);

        var exception = await Assert.ThrowsAsync<ChatUnlicensedException>(() => this
            .Sut(clientModelUses: uses, scopeGuard: guard, clients: clients, licensing: Licensing(aiChat: false))
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None));

        Assert.Equal("chat_unlicensed", exception.Code);
        Assert.Equal(UnlicensedMessage, exception.Message);
        await uses.DidNotReceiveWithAnyArgs().GetModelUseAsync(default, default, default, default);
        await this._repository.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
        this._runtimeFactory.DidNotReceiveWithAnyArgs().CreateChatRuntime(null!, null!, null!);
    }

    // The capability ai-chat covers the chat and not the use Fix of change jobs, so a model of that use reaches the rules of
    // the permission without the capability.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_WithoutTheCapabilityReadsThePermissionOfAFixModel()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, null);

        var exception = await Assert.ThrowsAsync<ChatModelNotAllowedException>(() => this
            .Sut(clientModelUses: uses, scopeGuard: guard, clients: clients, licensing: Licensing(aiChat: false))
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Fix, ct: CancellationToken.None));

        Assert.Equal("The client does not allow this model for fixes.", exception.Message);
        await uses.Received(1).GetModelUseAsync(ClientId, model.Id, ClientAiModelUse.Fix, Arg.Any<CancellationToken>());
    }

    // Without the capability, a model that the client allows for fixes resolves to the runtime of its connection, with the
    // level of the stored permission.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_WithoutTheCapabilityResolvesAFixModel()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, "high", ClientAiModelUse.Fix);
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        this._runtimeFactory.CreateChatRuntime(
                connection,
                model,
                Arg.Is<AiPurposeBindingDto>(binding => binding.ReasoningLevel == "high"),
                Arg.Any<string?>())
            .Returns(expected);

        var runtime = await this.Sut(clientModelUses: uses, scopeGuard: guard, clients: clients, licensing: Licensing(aiChat: false))
            .ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Fix, ct: CancellationToken.None);

        Assert.Same(expected, runtime);
    }

    // A composition without the licensing service resolves no model of a client use, as one without the chat settings
    // store does, so no chat model passes without the check of the license.
    [Fact]
    public async Task ResolveChatRuntimeForUseAsync_WithoutTheLicensingServiceRefusesEveryUse()
    {
        var tenantId = Guid.NewGuid();
        var (connection, model) = TenantChatConnection(tenantId);
        var (uses, guard, clients) = this.ChatUse(model, connection, tenantId, null);
        var resolver = new AiRuntimeResolver(
            this._repository,
            this._runtimeFactory,
            Policies(),
            DeclaringProviderFamilies.None(),
            clientModelUses: uses,
            scopeGuard: guard,
            clients: clients);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            resolver.ResolveChatRuntimeForUseAsync(ClientId, model.Id, ClientAiModelUse.Chat, ct: CancellationToken.None));
        await uses.DidNotReceiveWithAnyArgs().GetModelUseAsync(default, default, default, default);
    }

    // Every capability is available except ai-chat when aiChat is false, so a check of another capability does not refuse.
    private static ILicensingCapabilityService Licensing(bool aiChat)
    {
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var key = call.ArgAt<string>(0);
            var available = aiChat || !string.Equals(key, PremiumCapabilityKey.AiChat, StringComparison.Ordinal);
            return new CapabilitySnapshot(
                key, key, true, PremiumCapabilityOverrideState.Default, available, available ? null : UnlicensedMessage,
                available ? null : PremiumCapabilityUnavailableReason.NotInLicense);
        });
        return licensing;
    }

    private static (AiConnectionDto Connection, AiConfiguredModelDto Model) TenantChatConnection(Guid tenantId)
    {
        var model = AiConnectionTestFactory.CreateChatModel("gpt-chat");
        var connection = AiConnectionTestFactory.CreateConnection(ClientId, [model]) with
        {
            ClientId = null,
            TenantId = tenantId,
            IsActive = false,
            ChatUseAllowed = true,
            Verification = new AiVerificationResultDto(AiVerificationStatus.Verified),
        };
        return (connection, model);
    }

    private (IChatSettingsStore Uses, IAiConnectionScopeGuard Guard, IClientRegistry Clients) ChatUse(
        AiConfiguredModelDto model,
        AiConnectionDto connection,
        Guid clientTenantId,
        string? level,
        ClientAiModelUse use = ClientAiModelUse.Chat)
    {
        var uses = Substitute.For<IChatSettingsStore>();
        uses.GetModelUseAsync(ClientId, model.Id, use, Arg.Any<CancellationToken>())
            .Returns(new ChatModelUseRow(model.Id, connection.Id, true, level));
        this._repository.GetByIdAsync(connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        var clients = Substitute.For<IClientRegistry>();
        clients.GetTenantIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns(clientTenantId);
        var guard = Substitute.For<IAiConnectionScopeGuard>();
        guard.ValidateAsync(connection, clientTenantId, Arg.Any<CancellationToken>()).Returns((string?)null);
        return (uses, guard, clients);
    }

    private AiRuntimeResolver Sut(
        ILogicalModelResolver? logicalModelResolver = null,
        ILogicalModelCatalogRepository? logicalModelCatalog = null,
        ITenantProviderPolicyProvider? providerPolicies = null,
        IAiProviderDriverRegistry? providerDrivers = null,
        IChatSettingsStore? clientModelUses = null,
        IAiConnectionScopeGuard? scopeGuard = null,
        IClientRegistry? clients = null,
        ILicensingCapabilityService? licensing = null)
    {
        return new AiRuntimeResolver(
            this._repository,
            this._runtimeFactory,
            providerPolicies ?? Policies(),
            providerDrivers ?? DeclaringProviderFamilies.None(),
            logicalModelResolver,
            logicalModelCatalog,
            clientModelUses,
            scopeGuard,
            clients,
            licensing ?? Licensing(aiChat: true));
    }
}
