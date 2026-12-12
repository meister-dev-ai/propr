// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>Connections, models and scopes for the tests of the chat settings.</summary>
internal static class ChatTestData
{
    public static readonly Guid TenantId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    public static readonly Guid OtherTenantId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    public static readonly Guid ClientId = Guid.Parse("20000000-0000-0000-0000-000000000001");
    public static readonly Guid OtherClientId = Guid.Parse("20000000-0000-0000-0000-000000000002");

    /// <summary>The message with which the substitute licensing service reports the capability ai-chat as unavailable.</summary>
    public const string UnlicensedMessage = "This installation's license does not cover the AI chat.";

    /// <summary>
    ///     A licensing service that reports every capability as available except <c>ai-chat</c> when
    ///     <paramref name="aiChat" /> is false and <c>ai-tasks</c> when <paramref name="aiTasks" /> is false, so a check of
    ///     another capability does not refuse.
    /// </summary>
    public static ILicensingCapabilityService CapabilityService(bool aiChat = true, bool aiTasks = true)
    {
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var key = call.ArgAt<string>(0);
            var available = key switch
            {
                PremiumCapabilityKey.AiChat => aiChat,
                PremiumCapabilityKey.AiTasks => aiTasks,
                _ => true,
            };
            return new CapabilitySnapshot(
                key, key, true, PremiumCapabilityOverrideState.Default, available, available ? null : UnlicensedMessage,
                available ? null : PremiumCapabilityUnavailableReason.NotInLicense);
        });
        return licensing;
    }

    public static ChatClientContext Client(ChatPolicy policy = ChatPolicy.InstallationDefault, int? retentionDays = null) =>
        new(ClientId, "Acme", TenantId, policy, retentionDays);

    public static AiConfiguredModelDto Model(
        string name = "gpt-chat",
        bool toolUse = true,
        bool chat = true,
        IReadOnlyList<string>? reasoningLevels = null) =>
        new(
            Guid.NewGuid(),
            name,
            name,
            chat ? [AiOperationKind.Chat] : [AiOperationKind.Embedding],
            [ProviderDeclaredProtocolModes.Auto],
            SupportsToolUse: toolUse,
            ReasoningLevels: reasoningLevels);

    public static AiConnectionDto ClientConnection(
        AiConfiguredModelDto model,
        bool active = true,
        bool verified = true,
        Guid? clientId = null) =>
        Connection(model, clientId ?? ClientId, null, active, verified, false);

    public static AiConnectionDto TenantConnection(
        AiConfiguredModelDto model,
        bool chatUseAllowed = true,
        bool verified = true,
        Guid? tenantId = null) =>
        Connection(model, null, tenantId ?? TenantId, false, verified, chatUseAllowed);

    public static ChatScopeCandidate Scope(string type = "organization", params ChatRepository[] repositories) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Forgejo", ScmProvider.Forgejo, type, "acme", "acme", repositories);

    public static ChatRepository Repository(string path) => new("acme", "acme", path, path);

    /// <summary>The request form of a scope, with both modes stated.</summary>
    public static ChatScopeRequest ScopeRequest(ChatScopeSelection scope) =>
        new(scope.ScmScopeMode, scope.ScmScopes, scope.ProCursorSourceMode, scope.ProCursorSourceIds);

    /// <summary>The request form of the default scope: every SCM scope and every ProCursor source.</summary>
    public static ChatScopeRequest AllScopes => ScopeRequest(ChatScopeSelection.Default);

    private static AiConnectionDto Connection(
        AiConfiguredModelDto model,
        Guid? clientId,
        Guid? tenantId,
        bool active,
        bool verified,
        bool chatUseAllowed)
    {
        var now = DateTimeOffset.UtcNow;
        return new AiConnectionDto(
            Guid.NewGuid(),
            clientId,
            $"Connection of {model.DisplayName}",
            "meisterdev/openAiCompatible",
            "https://ai.example.test/",
            "meisterdev/openAiCompatible:ApiKey",
            AiDiscoveryMode.ManualOnly,
            active,
            [model],
            [],
            verified ? new AiVerificationResultDto(AiVerificationStatus.Verified) : AiVerificationResultDto.NeverVerified,
            now,
            now,
            TenantId: tenantId) { ChatUseAllowed = chatUseAllowed };
    }
}
