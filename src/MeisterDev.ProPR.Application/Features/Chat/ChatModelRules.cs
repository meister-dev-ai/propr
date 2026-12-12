// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>
///     The rules under which a client can use a configured model for chat. The settings, the availability and the runtime
///     resolver apply the same rules, so a model that the settings accept is the model that a turn can use, and a model
///     that lost its verification or permission is refused at the next turn.
/// </summary>
public static class ChatModelRules
{
    /// <summary>
    ///     Returns why the client cannot use the model for chat, or null when it can. The model lists the operation kind
    ///     Chat and supports tool calls; the connection is an active connection of the client, or a connection of the
    ///     client's tenant on which the tenant allows chat; the connection is verified and available as it is stored; and
    ///     the scope guard accepts the connection for the tenant.
    /// </summary>
    /// <param name="connection">The AI connection of the model.</param>
    /// <param name="model">The configured model.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="tenantId">The tenant of the client.</param>
    /// <param name="scopeGuardRefusal">
    ///     The answer of <see cref="IAiConnectionScopeGuard.ValidateAsync" /> for the connection and the tenant, which
    ///     applies the tenant boundary and the tenant's list of provider families and endpoint hosts.
    /// </param>
    public static string? Refusal(
        AiConnectionDto connection,
        AiConfiguredModelDto model,
        Guid clientId,
        Guid tenantId,
        string? scopeGuardRefusal)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(model);

        if (!model.SupportsChat)
        {
            return "The model does not support chat.";
        }

        if (!model.SupportsToolUse)
        {
            return "The model does not support tool calls.";
        }

        if (connection.TenantId is { } owner && owner != Guid.Empty)
        {
            if (owner != tenantId)
            {
                return "The connection belongs to another tenant.";
            }

            if (!connection.ChatUseAllowed)
            {
                return "The tenant does not allow chat on this connection.";
            }
        }
        else if (connection.ClientId != clientId)
        {
            return "The connection belongs to another client.";
        }
        else if (!connection.IsActive)
        {
            return "The connection is not active.";
        }

        if (connection.Verification.Status != AiVerificationStatus.Verified)
        {
            return "The connection is not verified.";
        }

        // The runtime factory refuses such a connection before it builds a runtime, so the settings and the availability
        // refuse it as well.
        if (connection.Availability.State == AiConnectionAvailabilityState.Unavailable)
        {
            return UnavailableReason(connection.Availability);
        }

        // The scope guard writes its reasons as clauses that start with "connection", so the first letter is raised to
        // start a sentence.
        return string.IsNullOrEmpty(scopeGuardRefusal)
            ? null
            : char.ToUpperInvariant(scopeGuardRefusal[0]) + scopeGuardRefusal[1..];
    }

    private static string UnavailableReason(AiConnectionAvailabilityDto availability) =>
        availability.Reason switch
        {
            AiConnectionUnavailableReason.ProviderFamilyAbsent =>
                $"The provider family '{availability.ProviderIdentity}' of the connection is not installed.",
            AiConnectionUnavailableReason.ProviderFamilyNotPermitted =>
                $"The tenant does not permit the provider family '{availability.ProviderIdentity}' of the connection.",
            AiConnectionUnavailableReason.EndpointNotPermitted => "The tenant does not permit an endpoint of the connection.",
            AiConnectionUnavailableReason.StoredValueUnresolved => "The connection holds a stored value that this installation cannot resolve.",
            _ => "The connection cannot be used as it is stored.",
        };

    /// <summary>
    ///     Returns why the client cannot use the model for chat, or null when it can, with the answer of the scope guard
    ///     read for this connection.
    /// </summary>
    /// <param name="connection">The AI connection of the model.</param>
    /// <param name="model">The configured model.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="tenantId">The tenant of the client.</param>
    /// <param name="scopeGuard">The scope guard of AI connections.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<string?> RefusalAsync(
        AiConnectionDto connection,
        AiConfiguredModelDto model,
        Guid clientId,
        Guid tenantId,
        IAiConnectionScopeGuard scopeGuard,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(scopeGuard);
        var guardRefusal = await scopeGuard.ValidateAsync(connection, tenantId, ct).ConfigureAwait(false);
        return Refusal(connection, model, clientId, tenantId, guardRefusal);
    }

    /// <summary>Returns why the model does not accept the reasoning level, or null when it does or when no level is set.</summary>
    /// <param name="level">The level, already normalized, or null.</param>
    /// <param name="model">The configured model.</param>
    public static string? ReasoningLevelRefusal(string? level, AiConfiguredModelDto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return ReasoningLevelSelection.Refusal(level, model.ReasoningLevels, model.DisplayName);
    }
}
