// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Which SCM scopes of the client the chat reaches.</summary>
public enum ChatScmScopeMode
{
    /// <summary>(Default) The chat reaches every enabled scope of the client's active connections.</summary>
    All = 0,

    /// <summary>The chat reaches the listed scopes.</summary>
    Selected = 1,
}

/// <summary>Which ProCursor sources of the client the chat reaches.</summary>
public enum ChatProCursorSourceMode
{
    /// <summary>(Default) The chat reaches every enabled ProCursor source of the client.</summary>
    All = 0,

    /// <summary>The chat reaches the listed sources.</summary>
    Selected = 1,

    /// <summary>The chat reaches no ProCursor source.</summary>
    None = 2,
}

/// <summary>The facts of a client and its tenant that every chat decision reads.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientDisplayName">The name of the client, for the audit history.</param>
/// <param name="TenantId">The tenant of the client.</param>
/// <param name="Policy">The chat policy that the tenant states.</param>
/// <param name="RetentionDays">The retention period that the tenant sets, or null for the installation value.</param>
public sealed record ChatClientContext(
    Guid ClientId,
    string ClientDisplayName,
    Guid TenantId,
    ChatPolicy Policy,
    int? RetentionDays);

/// <summary>A stored permission of a client to use a configured model for chat.</summary>
/// <param name="ConfiguredModelId">The configured model.</param>
/// <param name="ConnectionId">The AI connection of the model, owned by the client or by its tenant.</param>
/// <param name="IsDefault">Whether the model is the default chat model of the client.</param>
/// <param name="ReasoningLevel">The reasoning level for chat, or null for the default level of the model.</param>
public sealed record ChatModelUseRow(
    Guid ConfiguredModelId,
    Guid ConnectionId,
    bool IsDefault,
    string? ReasoningLevel);

/// <summary>A repository in an organization scope, with the coordinates that the pull request index records.</summary>
/// <param name="ProviderScopePath">The scope path of the repository at the provider.</param>
/// <param name="ProviderProjectKey">The project of the repository at the provider.</param>
/// <param name="RepositoryId">The identifier of the repository at the provider.</param>
/// <param name="DisplayPath">The path of the repository for display. ProPR takes it from the index and ignores it in a request.</param>
public sealed record ChatRepository(
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string DisplayPath = "");

/// <summary>An SCM scope in the chat scope of a client.</summary>
/// <param name="ScopeId">The SCM scope of the client.</param>
/// <param name="Repositories">
///     For an organization scope, the repositories that the chat reaches; empty means every repository that the index
///     lists under the scope. A repository scope takes no repositories.
/// </param>
public sealed record ChatScmScopeSelection(Guid ScopeId, IReadOnlyList<ChatRepository> Repositories);

/// <summary>The chat scope of a client: the SCM scopes, the repositories in them and the ProCursor sources that the chat reaches.</summary>
/// <param name="ScmScopeMode">Whether the chat reaches every enabled SCM scope or the listed ones.</param>
/// <param name="ScmScopes">The listed SCM scopes; empty unless <paramref name="ScmScopeMode" /> is <see cref="ChatScmScopeMode.Selected" />.</param>
/// <param name="ProCursorSourceMode">Whether the chat reaches every enabled ProCursor source, the listed ones or none.</param>
/// <param name="ProCursorSourceIds">
///     The listed ProCursor sources; empty unless <paramref name="ProCursorSourceMode" /> is
///     <see cref="ChatProCursorSourceMode.Selected" />.
/// </param>
public sealed record ChatScopeSelection(
    ChatScmScopeMode ScmScopeMode,
    IReadOnlyList<ChatScmScopeSelection> ScmScopes,
    ChatProCursorSourceMode ProCursorSourceMode,
    IReadOnlyList<Guid> ProCursorSourceIds)
{
    /// <summary>The scope of a client without stored chat settings: every enabled SCM scope and every enabled ProCursor source.</summary>
    public static ChatScopeSelection Default { get; } = new(ChatScmScopeMode.All, [], ChatProCursorSourceMode.All, []);
}

/// <summary>The chat scope in a request that replaces the chat settings of a client.</summary>
/// <remarks>
///     Both modes are nullable here and required by the replacement. A non-nullable mode would read a missing value as its
///     zero value, <c>all</c>, so a request that left out a mode would widen a restricted scope to every scope or source.
///     A missing list counts as an empty list.
/// </remarks>
/// <param name="ScmScopeMode">Whether the chat reaches every enabled SCM scope or the listed ones. Required.</param>
/// <param name="ScmScopes">The listed SCM scopes; only with the SCM scope mode <c>selected</c>.</param>
/// <param name="ProCursorSourceMode">Whether the chat reaches every enabled ProCursor source, the listed ones or none. Required.</param>
/// <param name="ProCursorSourceIds">The listed ProCursor sources; only with the ProCursor source mode <c>selected</c>.</param>
public sealed record ChatScopeRequest(
    ChatScmScopeMode? ScmScopeMode,
    IReadOnlyList<ChatScmScopeSelection>? ScmScopes,
    ChatProCursorSourceMode? ProCursorSourceMode,
    IReadOnlyList<Guid>? ProCursorSourceIds);

/// <summary>The stored chat settings of a client.</summary>
/// <param name="Models">The chat models of the client.</param>
/// <param name="Scope">The chat scope, or <see cref="ChatScopeSelection.Default" /> when the client has no stored scope.</param>
/// <param name="UpdatedAt">When a client administrator last replaced the settings, or null.</param>
/// <param name="UpdatedByUserId">The user who last replaced the settings, or null.</param>
public sealed record ChatStoredSettings(
    IReadOnlyList<ChatModelUseRow> Models,
    ChatScopeSelection Scope,
    DateTimeOffset? UpdatedAt,
    Guid? UpdatedByUserId);

/// <summary>An enabled SCM scope of an active connection of the client, which a client administrator can put into the chat scope.</summary>
/// <param name="ScopeId">The SCM scope.</param>
/// <param name="ConnectionId">The SCM connection of the scope.</param>
/// <param name="ConnectionDisplayName">The name of the SCM connection.</param>
/// <param name="Provider">The SCM provider of the connection.</param>
/// <param name="ScopeType">The type of the scope: <c>organization</c> or <c>repository</c>.</param>
/// <param name="ScopePath">The path of the scope at the provider.</param>
/// <param name="DisplayName">The name of the scope.</param>
/// <param name="Repositories">The repositories that the pull request index lists under the scope.</param>
public sealed record ChatScopeCandidate(
    Guid ScopeId,
    Guid ConnectionId,
    string ConnectionDisplayName,
    ScmProvider Provider,
    string ScopeType,
    string ScopePath,
    string DisplayName,
    IReadOnlyList<ChatRepository> Repositories);

/// <summary>An enabled ProCursor source of the client.</summary>
/// <param name="SourceId">The source.</param>
/// <param name="DisplayName">The name of the source.</param>
/// <param name="SourceKind">The kind of the source.</param>
public sealed record ChatProCursorSourceCandidate(Guid SourceId, string DisplayName, ProCursorSourceKind SourceKind);

/// <summary>A chat model that a client administrator selects.</summary>
/// <param name="ConfiguredModelId">The configured model.</param>
/// <param name="IsDefault">Whether the model is the default chat model. Exactly one selected model is the default.</param>
/// <param name="ReasoningLevel">The reasoning level for chat, or null for the default level of the model.</param>
public sealed record ChatModelSelection(Guid ConfiguredModelId, bool IsDefault, string? ReasoningLevel = null);

/// <summary>A chat model that ProPR stores.</summary>
/// <param name="ConfiguredModelId">The configured model.</param>
/// <param name="ConnectionId">The AI connection of the model.</param>
/// <param name="IsDefault">Whether the model is the default chat model.</param>
/// <param name="ReasoningLevel">The reasoning level for chat, or null.</param>
public sealed record ChatModelUseWrite(Guid ConfiguredModelId, Guid ConnectionId, bool IsDefault, string? ReasoningLevel);

/// <summary>The new chat settings of a client, with the entry for the audit history of the tenant.</summary>
/// <param name="Client">The client and its tenant.</param>
/// <param name="Models">The chat models; they replace the stored chat models and leave the models of other uses.</param>
/// <param name="Scope">The chat scope, with the display paths taken from the pull request index.</param>
/// <param name="ActorUserId">The user who replaces the settings, or null.</param>
/// <param name="AuditDetail">The detail of the audit entry, at most <see cref="ChatAuditText.MaxDetailLength" /> characters.</param>
/// <param name="InstallationAllowsChat">
///     The value of <c>CHAT_ALLOWED_BY_DEFAULT</c>, which decides for a tenant whose chat policy is the installation default
///     when the store checks the policy again inside the replacement.
/// </param>
public sealed record ChatSettingsReplacement(
    ChatClientContext Client,
    IReadOnlyList<ChatModelUseWrite> Models,
    ChatScopeSelection Scope,
    Guid? ActorUserId,
    string AuditDetail,
    bool InstallationAllowsChat);

/// <summary>Whether the clients of a tenant can use a tenant AI connection for chat.</summary>
/// <param name="ConnectionId">The tenant connection.</param>
/// <param name="Allowed">Whether the clients can use its models for chat.</param>
public sealed record ConnectionChatUse(Guid ConnectionId, bool Allowed);

/// <summary>Whether a caller can chat in a client, with the chat models and the extent of the chat scope.</summary>
/// <param name="Available">Whether the caller can chat in the client now.</param>
/// <param name="Code">The reason when the caller cannot chat, as one of <see cref="ChatCodes" />, or null.</param>
/// <param name="Message">What the caller needs to know when the caller cannot chat, or null.</param>
/// <param name="Models">The chat models that the caller can use. Empty unless the caller passes the role checks.</param>
/// <param name="Scope">The extent of the chat scope, or null unless the caller passes the role checks.</param>
/// <param name="MaxMessageCharacters">The most characters that one message can hold.</param>
/// <param name="RetentionDays">The days after the last message after which ProPR deletes a conversation.</param>
/// <param name="Definitions">The instructions, skills and agents that apply. Empty unless the caller passes the role checks.</param>
public sealed record ChatAvailability(
    bool Available,
    string? Code,
    string? Message,
    IReadOnlyList<ChatAvailableModel> Models,
    ChatScopeSummary? Scope,
    int MaxMessageCharacters,
    int RetentionDays,
    ChatAvailableDefinitions Definitions);

/// <summary>The result of the checks of the license, the chat policy, the membership and the role of a caller in a client.</summary>
/// <param name="Client">The client and its tenant.</param>
/// <param name="UserId">The calling user, or null for a caller without a user.</param>
/// <param name="Code">The code of the first check that failed, as one of <see cref="ChatCodes" />, or null when every check passed.</param>
/// <param name="Message">What the caller needs to know when a check failed, or null.</param>
/// <param name="Role">The role of the caller in the client when every check passed, or null.</param>
public sealed record ChatAccess(ChatClientContext Client, Guid? UserId, string? Code, string? Message, ClientRole? Role = null);

/// <summary>A chat model that a caller can use.</summary>
/// <param name="Id">The configured model.</param>
/// <param name="Name">The name of the model.</param>
/// <param name="ProviderFamily">The provider family of the connection.</param>
/// <param name="IsDefault">Whether the model is the default chat model of the client.</param>
/// <param name="ConnectionId">The AI connection of the model.</param>
/// <param name="ConnectionName">The name of the AI connection.</param>
/// <param name="ContextTokens">
///     The input tokens that the model accepts. The chat shows the input of the last model call as a share of this window.
/// </param>
public sealed record ChatAvailableModel(
    Guid Id,
    string Name,
    string ProviderFamily,
    bool IsDefault,
    Guid ConnectionId,
    string ConnectionName,
    int ContextTokens);

/// <summary>The extent of the chat scope of a client at the time of the request.</summary>
/// <param name="ScmScopes">The number of enabled SCM scopes in the chat scope.</param>
/// <param name="Repositories">The number of repositories that the pull request index lists in those scopes.</param>
/// <param name="ProCursorSources">The number of enabled ProCursor sources in the chat scope; zero without ProCursor.</param>
public sealed record ChatScopeSummary(int ScmScopes, int Repositories, int ProCursorSources);

/// <summary>A configured model that a client administrator can consider as a chat model.</summary>
/// <param name="ConfiguredModelId">The configured model.</param>
/// <param name="Name">The name of the model.</param>
/// <param name="RemoteModelId">The identifier of the model at the provider.</param>
/// <param name="ConnectionId">The AI connection of the model.</param>
/// <param name="ConnectionName">The name of the AI connection.</param>
/// <param name="ProviderFamily">The provider family of the connection.</param>
/// <param name="TenantConnection">Whether the tenant owns the connection.</param>
/// <param name="Selectable">Whether a client administrator can select the model for chat now.</param>
/// <param name="Reason">Why the model cannot be selected, or null.</param>
/// <param name="Selected">Whether the model is a stored chat model of the client.</param>
/// <param name="IsDefault">Whether the model is the stored default chat model of the client.</param>
/// <param name="ReasoningLevel">The stored reasoning level for chat, or null.</param>
/// <param name="DefaultReasoningLevel">The default reasoning level of the model, or null.</param>
/// <param name="ReasoningLevels">The reasoning levels that the model accepts, or null when no source knows them.</param>
/// <param name="ContextTokens">The tokens that a chat turn can send to the model.</param>
public sealed record ChatModelCandidate(
    Guid ConfiguredModelId,
    string Name,
    string RemoteModelId,
    Guid ConnectionId,
    string ConnectionName,
    string ProviderFamily,
    bool TenantConnection,
    bool Selectable,
    string? Reason,
    bool Selected,
    bool IsDefault,
    string? ReasoningLevel,
    string? DefaultReasoningLevel,
    IReadOnlyList<string>? ReasoningLevels,
    int ContextTokens);

/// <summary>The chat settings of a client for its client administrators.</summary>
/// <param name="ChatAllowed">Whether the tenant allows chat, after the installation default is applied.</param>
/// <param name="TenantPolicy">The chat policy that the tenant states.</param>
/// <param name="InstallationDefaultAllowsChat">The value of <c>CHAT_ALLOWED_BY_DEFAULT</c>.</param>
/// <param name="RetentionDays">The days after the last message after which ProPR deletes a conversation.</param>
/// <param name="Models">
///     The chat models of the client's connections and of the tenant's connections, and every stored chat model.
///     Empty when the tenant forbids chat.
/// </param>
/// <param name="Scope">The chat scope, or null when the tenant forbids chat.</param>
/// <param name="ScopeCandidates">The SCM scopes that the chat scope can contain. Empty when the tenant forbids chat.</param>
/// <param name="ProCursorAvailable">Whether the installation runs with ProCursor.</param>
/// <param name="ProCursorSources">The ProCursor sources that the chat scope can contain. Empty without ProCursor.</param>
/// <param name="UpdatedAt">When a client administrator last replaced the settings, or null.</param>
/// <param name="UpdatedByUserId">The user who last replaced the settings, or null.</param>
public sealed record ChatSettings(
    bool ChatAllowed,
    ChatPolicy TenantPolicy,
    bool InstallationDefaultAllowsChat,
    int RetentionDays,
    IReadOnlyList<ChatModelCandidate> Models,
    ChatScopeSelection? Scope,
    IReadOnlyList<ChatScopeCandidate> ScopeCandidates,
    bool ProCursorAvailable,
    IReadOnlyList<ChatProCursorSourceCandidate> ProCursorSources,
    DateTimeOffset? UpdatedAt,
    Guid? UpdatedByUserId);

/// <summary>The outcome of a replacement of the chat settings.</summary>
public enum ChatSettingsWriteOutcome
{
    /// <summary>ProPR stored the settings.</summary>
    Saved = 0,

    /// <summary>The client does not exist.</summary>
    ClientNotFound = 1,

    /// <summary>The tenant forbids chat, so ProPR stored nothing.</summary>
    ChatDisabled = 2,

    /// <summary>The settings break a rule, so ProPR stored nothing.</summary>
    Invalid = 3,
}

/// <summary>The result of a replacement of the chat settings.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Settings">The settings after the replacement, when ProPR stored them.</param>
/// <param name="Error">What the caller needs to correct, when ProPR stored nothing.</param>
public sealed record ChatSettingsWriteResult(ChatSettingsWriteOutcome Outcome, ChatSettings? Settings, string? Error);
