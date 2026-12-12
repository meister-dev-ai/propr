// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>
///     Resolves provider-neutral AI runtimes for chat and embedding purposes: it decides WHICH connection, model,
///     and protocol a purpose maps to, then hands that to <see cref="IAiRuntimeFactory" /> to build. Constructing a
///     runtime -- resolving the driver and composing the per-call decorators around it -- happens only there, so a
///     behaviour added to model calls cannot miss this path.
/// </summary>
public sealed partial class AiRuntimeResolver(
    IAiConnectionRepository aiConnectionRepository,
    IAiRuntimeFactory runtimeFactory,
    ITenantProviderPolicyProvider providerPolicies,
    IAiProviderDriverRegistry providerDrivers,
    ILogicalModelResolver? logicalModelResolver = null,
    ILogicalModelCatalogRepository? logicalModelCatalog = null,
    // The last four parameters serve only the models of client uses in AiRuntimeResolver.Chat.cs, which implements
    // commercial functionality. They are declared in this file because C# allows the primary constructor of a partial
    // class on one part only.
    IChatSettingsStore? clientModelUses = null,
    IAiConnectionScopeGuard? scopeGuard = null,
    IClientRegistry? clients = null,
    ILicensingCapabilityService? licensing = null) : IAiRuntimeResolver
{
    public async Task<IResolvedAiChatRuntime> ResolveChatRuntimeAsync(
        Guid clientId,
        AiPurpose purpose,
        CancellationToken ct = default)
    {
        // When the purpose is mapped to a logical model, resolve through the catalog (connection, model, and
        // protocol come from the role). Otherwise fall back to the client's active AI purpose bindings.
        var roleName = await this.TryGetPurposeRoleAsync(clientId, purpose, ct);
        if (roleName is not null)
        {
            var resolvedRole = await logicalModelResolver!.ResolveChatRuntimeAsync(clientId, roleName, ct: ct);
            var assignmentLevel = await logicalModelCatalog!.GetPurposeReasoningLevelAsync(clientId, purpose, ct);
            return WithPurposeLevel(resolvedRole.Runtime, assignmentLevel);
        }

        var resolved = await aiConnectionRepository.GetActiveBindingForPurposeAsync(clientId, purpose, ct);

        if (resolved is null)
        {
            // Last resort, and only once both lookups above have come up empty: try the purpose's fallback chain
            // against the logical-model mapping. A client that configures models exclusively as logical models has
            // no connection binding for the chain above to walk, so a purpose it has not mapped would otherwise
            // resolve to nothing at all, which is how a newly introduced purpose ends up permanently unusable on
            // an installation that has every model it needs.
            var fallbackRole = await this.TryGetFallbackPurposeRoleAsync(clientId, purpose, ct);
            if (fallbackRole is not null)
            {
                // The purpose borrows the logical model of another purpose, and not that purpose's level.
                var resolvedFallback = await logicalModelResolver!.ResolveChatRuntimeAsync(clientId, fallbackRole, ct: ct);
                return WithPurposeLevel(resolvedFallback.Runtime, assignmentLevel: null);
            }

            throw new AiPurposeBindingNotConfiguredException(purpose);
        }

        if (!resolved.Model.SupportsChat)
        {
            throw new InvalidOperationException($"The configured model '{resolved.Model.RemoteModelId}' does not support chat workloads.");
        }

        await this.RefuseForbiddenProviderAsync(clientId, resolved.Connection, ct);

        // The level of the purpose binding takes the place of a logical model's level, so the evidence judge keeps its
        // own level above it.
        var runtime = runtimeFactory.CreateChatRuntime(resolved.Connection, resolved.Model, resolved.Binding);
        return WithPurposeLevel(
            runtime is ResolvedAiChatRuntime bound ? bound with { LogicalModelReasoningLevel = resolved.Binding.ReasoningLevel } : runtime,
            assignmentLevel: null);
    }

    /// <summary>
    ///     The runtime of a purpose with the purpose's reasoning level applied to every call that states none: the level
    ///     of the purpose assignment, otherwise of the logical model or the purpose binding, otherwise the default level of
    ///     the configured model.
    /// </summary>
    /// <param name="runtime">The runtime the purpose resolved to.</param>
    /// <param name="assignmentLevel">The level the purpose assignment sets, or null.</param>
    private static IResolvedAiChatRuntime WithPurposeLevel(IResolvedAiChatRuntime runtime, string? assignmentLevel)
    {
        if (runtime is not ResolvedAiChatRuntime resolved)
        {
            return runtime;
        }

        var configured = ReasoningLevelSelection.FirstSet(assignmentLevel, resolved.LogicalModelReasoningLevel);
        var level = ReasoningLevelSelection.FirstSet(configured, resolved.Model.DefaultReasoningLevel);
        return resolved with
        {
            PurposeReasoningLevel = assignmentLevel,
            Capabilities = resolved.Capabilities with { ConfiguredReasoningLevel = configured },
            ChatClient = level is null
                ? resolved.ChatClient
                : new PurposeReasoningChatClient(
                    resolved.ChatClient,
                    level,
                    resolved.Capabilities.ReasoningLevels,
                    resolved.Capabilities.PrefersResponsesApi),
        };
    }

    public async Task<IResolvedAiChatRuntime> ResolveChatRuntimeForModelAsync(
        Guid clientId,
        Guid configuredModelId,
        CancellationToken ct = default)
    {
        var resolved = await aiConnectionRepository.GetModelBindingAsync(clientId, configuredModelId, ct)
                       ?? throw new InvalidOperationException($"No chat-capable configured model '{configuredModelId}' is available for the client.");

        if (!resolved.Model.SupportsChat)
        {
            throw new InvalidOperationException($"The configured model '{resolved.Model.RemoteModelId}' does not support chat workloads.");
        }

        await this.RefuseForbiddenProviderAsync(clientId, resolved.Connection, ct);

        return runtimeFactory.CreateChatRuntime(resolved.Connection, resolved.Model, resolved.Binding);
    }

    public async Task<IResolvedAiEmbeddingRuntime> ResolveEmbeddingRuntimeAsync(
        Guid clientId,
        AiPurpose purpose,
        int? expectedDimensions = null,
        CancellationToken ct = default)
    {
        // Prefer a mapped logical model (the resolver enforces embedding capability + dimension match).
        var roleName = await this.TryGetPurposeRoleAsync(clientId, purpose, ct);
        if (roleName is not null)
        {
            var resolvedRole = await logicalModelResolver!.ResolveEmbeddingRuntimeAsync(clientId, roleName, expectedDimensions, ct: ct);
            return resolvedRole.Runtime;
        }

        var resolved = await aiConnectionRepository.GetActiveBindingForPurposeAsync(clientId, purpose, ct)
                       ?? throw new AiPurposeBindingNotConfiguredException(purpose);

        if (!resolved.Model.SupportsEmbedding)
        {
            throw new InvalidOperationException($"The configured model '{resolved.Model.RemoteModelId}' does not support embeddings.");
        }

        if (string.IsNullOrWhiteSpace(resolved.Model.TokenizerName) || !resolved.Model.EmbeddingDimensions.HasValue)
        {
            throw new InvalidOperationException($"The configured embedding model '{resolved.Model.RemoteModelId}' is missing capability metadata.");
        }

        if (expectedDimensions.HasValue && resolved.Model.EmbeddingDimensions.Value != expectedDimensions.Value)
        {
            throw new InvalidOperationException(
                $"The configured embedding model '{resolved.Model.RemoteModelId}' returns {resolved.Model.EmbeddingDimensions.Value} dimensions, but {expectedDimensions.Value} are required.");
        }

        await this.RefuseForbiddenProviderAsync(clientId, resolved.Connection, ct);

        return runtimeFactory.CreateEmbeddingRuntime(
            resolved.Connection,
            resolved.Model,
            resolved.Binding,
            resolved.Model.TokenizerName,
            resolved.Model.EmbeddingDimensions.Value);
    }

    // The tenant's provider policy — which families, and which endpoint hosts — is enforced again here, on the
    // legacy purpose-binding path. The logical-model path gets it from the connection scope guard; this path
    // consults no guard, so a profile bound before the policy changed would otherwise still run. Refusing before
    // the runtime is built means no credential is used.
    private async Task RefuseForbiddenProviderAsync(Guid clientId, AiConnectionDto connection, CancellationToken ct)
    {
        var policy = await providerPolicies.GetForClientAsync(clientId, ct);
        if (policy.GetRefusalReason(connection.ProviderKind) is { } kindRefusal)
        {
            throw new InvalidOperationException($"The AI connection '{connection.DisplayName}' cannot be used because {kindRefusal}.");
        }

        // Where the traffic goes is checked as well as the family, over the whole set: a profile on a permitted
        // family can still be configured against a base URL the tenant's endpoint list does not permit, and a
        // family whose endpoint is fixed by its vendor carries its addresses in its declaration instead.
        var reachRefusal = policy.DescribeReachRefusal(
            connection.BaseUrl,
            providerDrivers.ReachedHostPatterns(connection.ProviderKind));
        if (reachRefusal is not null)
        {
            throw new InvalidOperationException($"The AI connection '{connection.DisplayName}' cannot be used because {reachRefusal}.");
        }
    }

    // Returns the logical-model role mapped to the purpose for this client, or null when the logical-model layer is
    // unavailable (e.g. a resolver-less host) or the purpose is unmapped — in which case the caller uses the legacy
    // purpose-binding path.
    private async Task<string?> TryGetPurposeRoleAsync(Guid clientId, AiPurpose purpose, CancellationToken ct)
    {
        if (logicalModelResolver is null || logicalModelCatalog is null)
        {
            return null;
        }

        var roleName = await logicalModelCatalog.GetPurposeRoleAsync(clientId, purpose, ct);
        return string.IsNullOrEmpty(roleName) ? null : roleName;
    }

    /// <summary>
    ///     Walks the purpose's fallback chain against the logical-model mapping, returning the first mapped role.
    /// </summary>
    /// <remarks>
    ///     Deliberately not folded into <see cref="TryGetPurposeRoleAsync" />: that one is consulted first, and
    ///     widening it would change which model an already-working purpose resolves to. This runs only after both
    ///     the direct mapping and the connection binding (itself chain-walking) have found nothing, so it can
    ///     only turn a failure into a resolution, never one resolution into another.
    /// </remarks>
    private async Task<string?> TryGetFallbackPurposeRoleAsync(
        Guid clientId,
        AiPurpose purpose,
        CancellationToken ct)
    {
        if (logicalModelResolver is null || logicalModelCatalog is null)
        {
            return null;
        }

        foreach (var fallback in AiPurposeFallbacks.Chain(purpose))
        {
            var roleName = await logicalModelCatalog.GetPurposeRoleAsync(clientId, fallback, ct);
            if (!string.IsNullOrEmpty(roleName))
            {
                return roleName;
            }
        }

        return null;
    }
}
