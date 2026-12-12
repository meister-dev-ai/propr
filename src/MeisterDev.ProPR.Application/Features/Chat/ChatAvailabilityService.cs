// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Decides whether a user can chat in a client, and with which models and scope.</summary>
/// <remarks>
///     <para>
///         The checks run in a fixed order, and the first check that fails decides the code: the licensed capability
///         <c>ai-chat</c> (<c>chat_unlicensed</c>), the chat policy of the tenant (<c>chat_disabled</c>), a membership of
///         the caller in the client (<c>membership_required</c>), the role of that membership (<c>chat_role</c>), a usable
///         chat model (<c>no_chat_model</c>) and a non-empty chat scope (<c>scope_empty</c>).
///     </para>
///     <para>
///         The license applies to every caller of the installation, and no policy, membership or role makes up for it.
///         Its check therefore comes before the policy check, so an installation without the capability answers
///         <c>chat_unlicensed</c> whatever the policy of the tenant is, and ProPR reads no membership, model or scope for
///         the answer.
///     </para>
///     <para>
///         The role check reads the stored memberships of the user and not the roles of the request. A platform
///         administrator passes every role check of a request, and a tenant administrator holds implied roles in every
///         client of the tenant; both chat only through an own membership of the client.
///     </para>
/// </remarks>
public sealed class ChatAvailabilityService(
    IChatSettingsStore store,
    ChatModelCatalog models,
    IUserRepository users,
    IOptions<ChatInstallationOptions> options,
    ILicensingCapabilityService licensing,
    ChatDefinitionCatalog definitions,
    IProCursorGateway? proCursor = null)
{
    /// <summary>
    ///     Returns whether the user can chat in the client, with the instructions, skills and agents that apply, or null when
    ///     the client does not exist.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="userId">The calling user, or null for a caller without a user, who has no membership.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatAvailability?> GetAsync(Guid clientId, Guid? userId, CancellationToken ct = default)
    {
        var access = await this.CheckAccessAsync(clientId, userId, ct).ConfigureAwait(false);
        if (access is null)
        {
            return null;
        }

        var answer = await this.GetAsync(access, ct).ConfigureAwait(false);
        return access.Code is null ? answer with { Definitions = await definitions.ListAsync(access.Client, ct).ConfigureAwait(false) } : answer;
    }

    /// <summary>
    ///     Runs the checks of the license, the chat policy, the membership and the role, and returns the client with the code
    ///     of the first check that fails, or null when the client does not exist.
    /// </summary>
    /// <remarks>
    ///     The conversations of a user need these checks only. A user reads, renames and deletes own conversations while the
    ///     client has no chat model or an empty chat scope.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="userId">The calling user, or null for a caller without a user, who has no membership.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatAccess?> CheckAccessAsync(Guid clientId, Guid? userId, CancellationToken ct = default)
    {
        var client = await store.GetClientAsync(clientId, ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        var capability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(licensing, PremiumCapabilityKey.AiChat, ct)
            .ConfigureAwait(false);
        if (capability is not null)
        {
            return new ChatAccess(client, userId, ChatCodes.ChatUnlicensed, capability.Message ?? $"Capability '{capability.Key}' is unavailable.");
        }

        if (!client.Policy.AllowsChat(options.Value.AllowedByDefault))
        {
            return new ChatAccess(client, userId, ChatCodes.ChatDisabled, ChatCodes.ChatDisabledMessage);
        }

        var memberships = userId is { } user
            ? await users.GetUserClientRolesAsync(user, ct).ConfigureAwait(false)
            : new Dictionary<Guid, ClientRole>();
        if (!memberships.TryGetValue(clientId, out var role))
        {
            return new ChatAccess(client, userId, ChatCodes.MembershipRequired, ChatCodes.MembershipRequiredMessage);
        }

        return role < ClientRole.ClientUser
            ? new ChatAccess(client, userId, ChatCodes.ChatRole, ChatCodes.ChatRoleMessage)
            : new ChatAccess(client, userId, null, null, role);
    }

    /// <summary>
    ///     Returns whether the caller of an access check can chat: the refusal of the access check, or the result of the
    ///     checks of the chat models and the chat scope. The answer lists no instructions, skills and agents.
    /// </summary>
    /// <param name="access">The result of <see cref="CheckAccessAsync" />.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChatAvailability> GetAsync(ChatAccess access, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        var client = access.Client;
        var retentionDays = client.RetentionDays ?? options.Value.RetentionDays;
        if (access.Code is not null)
        {
            return Refused(access.Code, access.Message!, retentionDays);
        }

        var settings = await store.GetSettingsAsync(client.ClientId, ct).ConfigureAwait(false);
        var usable = await models.ListUsableAsync(client, settings.Models, ct).ConfigureAwait(false);
        var scope = await this.SummarizeScopeAsync(client.ClientId, settings.Scope, ct).ConfigureAwait(false);
        if (usable.Count == 0)
        {
            return new ChatAvailability(
                false, ChatCodes.NoChatModel, ChatCodes.NoChatModelMessage, [], scope, ChatInstallationOptions.MaxMessageCharacters, retentionDays,
                ChatAvailableDefinitions.None);
        }

        if (scope.ScmScopes == 0 && scope.ProCursorSources == 0)
        {
            return new ChatAvailability(
                false, ChatCodes.ScopeEmpty, ChatCodes.ScopeEmptyMessage, usable, scope, ChatInstallationOptions.MaxMessageCharacters, retentionDays,
                ChatAvailableDefinitions.None);
        }

        return new ChatAvailability(
            true, null, null, usable, scope, ChatInstallationOptions.MaxMessageCharacters, retentionDays, ChatAvailableDefinitions.None);
    }

    private async Task<ChatScopeSummary> SummarizeScopeAsync(Guid clientId, ChatScopeSelection selection, CancellationToken ct)
    {
        var scopes = ChatScopeResolution.ResolveScopes(
            selection,
            await store.ListScopeCandidatesAsync(clientId, ct).ConfigureAwait(false));

        // Without ProCursor no source can answer, so none counts.
        var sources = proCursor?.IsConfigured == true
            ? ChatScopeResolution.ResolveSources(selection, await store.ListProCursorSourcesAsync(clientId, ct).ConfigureAwait(false))
            : [];
        return ChatScopeResolution.Summarize(scopes, sources);
    }

    private static ChatAvailability Refused(string code, string message, int retentionDays) =>
        new(false, code, message, [], null, ChatInstallationOptions.MaxMessageCharacters, retentionDays, ChatAvailableDefinitions.None);
}
