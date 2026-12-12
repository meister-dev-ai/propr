// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Emits the structured audit trail of a user account: the administrative changes to its lifecycle, the sign-ins
///     and rights changes through the identity provider for platform administrators, and the provisioning by a hosting
///     platform. Event names (for example <c>user.disabled</c>, <c>user.reenabled</c>) are a contract that downstream
///     log sinks route on, so they are produced in exactly one place.
/// </summary>
public interface IUserAccountAuditLog
{
    /// <summary>Records that an active user was disabled by an administrator.</summary>
    void Disabled(Guid actorUserId, Guid targetUserId, string targetUsername);

    /// <summary>Records that a disabled user was re-enabled by an administrator.</summary>
    void Reenabled(Guid actorUserId, Guid targetUserId, string targetUsername);

    /// <summary>
    ///     Records that a disable request was refused because it would have left the system with no
    ///     active global administrator. No state change occurred.
    /// </summary>
    void DisableBlockedByLastAdmin(Guid actorUserId, Guid targetUserId, string targetUsername);

    /// <summary>Records that a user was permanently deleted by an administrator.</summary>
    void Deleted(Guid actorUserId, Guid targetUserId, string targetUsername);

    /// <summary>
    ///     Records that a delete request was refused because it would have left the system with no
    ///     active global administrator. No deletion occurred.
    /// </summary>
    void DeleteBlockedByLastAdmin(Guid actorUserId, Guid targetUserId, string targetUsername);

    /// <summary>
    ///     Records that a user signed in through the identity provider for platform administrators. The issuer and
    ///     the subject name the account at the identity provider.
    /// </summary>
    void SignedInThroughPlatformIdentityProvider(Guid userId, string username, string issuer, string subject);

    /// <summary>
    ///     Records that the identity provider for platform administrators refused a sign-in. No session was issued.
    ///     The user is <see langword="null" /> when no account is linked to the identity at the provider.
    /// </summary>
    void PlatformIdentityProviderSignInRefused(Guid? userId, string? username, string issuer, string subject, string reason);

    /// <summary>
    ///     Records that a sign-in with the required role gave the account platform administrator rights, either as a
    ///     new account or as an account that had lost them.
    /// </summary>
    void PlatformAdministratorRightsGranted(Guid userId, string username, string issuer, string subject);

    /// <summary>Records that a sign-in without the required role removed the platform administrator rights of the account.</summary>
    void PlatformAdministratorRightsRevoked(Guid userId, string username, string issuer, string subject);

    /// <summary>
    ///     Records that a provisioned user signed in through the identity provider for provisioned users. The issuer and
    ///     the subject name the person at the provider.
    /// </summary>
    void SignedInThroughProvisionedIdentityProvider(Guid userId, string username, string issuer, string subject);

    /// <summary>
    ///     Records that the sign-in through the identity provider for provisioned users was refused. No session was
    ///     issued. The user is <see langword="null" /> when no user is provisioned for the identity.
    /// </summary>
    void ProvisionedIdentityProviderSignInRefused(Guid? userId, string? username, string issuer, string subject, string reason);

    /// <summary>
    ///     Records that a hosting platform provisioned the account of a person at the identity provider for provisioned
    ///     users. The actor and internal account identifiers correlate the event without including the username or subject.
    /// </summary>
    void ProvisionedUserCreated(Guid actorUserId, Guid userId, string issuer);

    /// <summary>Records that ProPR disabled a provisioned account because the hosting platform removed its last membership.</summary>
    void ProvisionedUserDisabledWithoutMembership(Guid actorUserId, Guid userId, string username);

    /// <summary>Records that ProPR enabled a provisioned account because the hosting platform set a membership.</summary>
    void ProvisionedUserEnabledByMembership(Guid actorUserId, Guid userId, string username);

    /// <summary>
    ///     Records that a user stored a personal source-control token, or replaced the value of a stored one. The event
    ///     names the host and organization and never the token.
    /// </summary>
    void PersonalScmTokenStored(Guid userId, Guid credentialId, string provider, string hostBaseUrl, string scopePath, bool replaced);

    /// <summary>Records that a user deleted a personal source-control token.</summary>
    void PersonalScmTokenDeleted(Guid userId, Guid credentialId);

    /// <summary>
    ///     Records that a user posted a general comment on a pull request with a personal token. The event names the pull
    ///     request and the created comment and never the text or the token.
    /// </summary>
    void PullRequestCommentPosted(PullRequestCommentAudit audit);

    /// <summary>Records that a user answered a thread of a pull request with a personal token.</summary>
    void PullRequestCommentReplied(PullRequestCommentAudit audit);

    /// <summary>Records that a user changed the status of a thread of a pull request with a personal token.</summary>
    void PullRequestThreadStatusChanged(PullRequestCommentAudit audit, string status);

    /// <summary>Records that a user changed the text of an own comment on a pull request with a personal token.</summary>
    void PullRequestCommentEdited(PullRequestCommentAudit audit);

    /// <summary>Records that a user deleted an own comment on a pull request with a personal token.</summary>
    void PullRequestCommentDeleted(PullRequestCommentAudit audit);

    /// <summary>Records that ProPR refused a write of a user on a pull request, with the code of the refusal.</summary>
    void PullRequestCommentRefused(PullRequestCommentAudit audit, string action, string refusal);

    /// <summary>Records that a user cast or withdrew a vote on a pull request with a personal token.</summary>
    /// <param name="audit">The pull request and the token.</param>
    /// <param name="vote">The vote, a name of the votes of the PR view.</param>
    /// <param name="headSha">The head commit that the vote covers, or null for a reset.</param>
    void PullRequestVoted(PullRequestActionAudit audit, string vote, string? headSha);

    /// <summary>Records that a user merged a pull request, or queued its completion, with a personal token.</summary>
    /// <param name="audit">The pull request and the token.</param>
    /// <param name="merge">The options of the merge, without its message and without the reason of a bypass.</param>
    /// <param name="outcome"><c>merged</c>, or <c>queued</c> for a completion that the provider carries out later.</param>
    void PullRequestMerged(PullRequestActionAudit audit, PullRequestMergeAudit merge, string outcome);

    /// <summary>
    ///     Records that a user closed, reopened or published a pull request or converted it to a draft with a personal token,
    ///     as <c>user.scm_pull_request_closed</c>, <c>user.scm_pull_request_reopened</c>, <c>user.scm_pull_request_ready</c> or
    ///     <c>user.scm_pull_request_drafted</c>.
    /// </summary>
    /// <param name="audit">The pull request and the token.</param>
    /// <param name="action">The action, <c>close</c>, <c>reopen</c>, <c>ready</c> or <c>draft</c>.</param>
    void PullRequestStateChanged(PullRequestActionAudit audit, string action);

    /// <summary>Records that ProPR refused a vote or an action of a user on a pull request, with the code of the refusal.</summary>
    /// <param name="audit">The pull request and the token.</param>
    /// <param name="action">The vote or action, such as <c>vote</c>, <c>merge</c> or <c>close</c>.</param>
    /// <param name="refusal">The code of the refusal.</param>
    void PullRequestActionRefused(PullRequestActionAudit audit, string action, string refusal);

    /// <summary>
    ///     Records that a user deleted an own chat conversation, as <c>user.chat_conversation_deleted</c>. The event names the
    ///     client and the conversation and never its title or its messages.
    /// </summary>
    /// <param name="userId">The user who deleted the conversation.</param>
    /// <param name="clientId">The client of the conversation.</param>
    /// <param name="conversationId">The deleted conversation.</param>
    void ChatConversationDeleted(Guid userId, Guid clientId, Guid conversationId);

    /// <summary>
    ///     Records the end of a chat turn, as <c>user.chat_turn_completed</c>. The event names the AI connection, the model and
    ///     the repositories whose data the conversation holds, and never a text, a path or a tool result.
    /// </summary>
    /// <param name="audit">The turn.</param>
    void ChatTurnCompleted(ChatTurnAudit audit);
}

/// <summary>The options of a merge in its audit event.</summary>
/// <param name="HeadSha">The head commit that the merge covers.</param>
/// <param name="Strategy">The merge strategy under the name of the provider's API, or null when ProPR sent none.</param>
/// <param name="Squash">Whether a GitLab merge squashed.</param>
/// <param name="DeleteSourceBranch">Whether the merge asked for the deletion of the source branch.</param>
/// <param name="TransitionWorkItems">Whether Azure DevOps completes the linked work items.</param>
/// <param name="Bypass">Whether the merge bypassed Azure DevOps branch policies.</param>
public sealed record PullRequestMergeAudit(
    string HeadSha,
    string? Strategy,
    bool Squash,
    bool DeleteSourceBranch,
    bool TransitionWorkItems,
    bool Bypass);

/// <summary>The pull request and the token of an audit event of a vote or an action with a personal token.</summary>
/// <param name="UserId">The user who voted or acted.</param>
/// <param name="ClientId">The client through which the user voted or acted.</param>
/// <param name="CredentialId">The personal token, or null when no token covered the pull request.</param>
/// <param name="Provider">The provider of the pull request.</param>
/// <param name="HostBaseUrl">The host of the pull request.</param>
/// <param name="RepositoryId">The repository of the pull request.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record PullRequestActionAudit(
    Guid UserId,
    Guid ClientId,
    Guid? CredentialId,
    string Provider,
    string HostBaseUrl,
    string RepositoryId,
    int Number);

/// <summary>The pull request, the token and the comment of an audit event of a write with a personal token.</summary>
/// <param name="UserId">The user who wrote.</param>
/// <param name="ClientId">The client through which the user wrote.</param>
/// <param name="CredentialId">The personal token, or null when no token covered the pull request.</param>
/// <param name="Provider">The provider of the pull request.</param>
/// <param name="HostBaseUrl">The host of the pull request.</param>
/// <param name="RepositoryId">The repository of the pull request.</param>
/// <param name="Number">The number of the pull request.</param>
/// <param name="ProviderThreadId">The thread of a reply, a status change, an edit or a deletion, as the conversation names it.</param>
/// <param name="CommentId">
///     The provider identifier of the created comment, when the provider returned one, or of the edited or deleted comment.
/// </param>
public sealed record PullRequestCommentAudit(
    Guid UserId,
    Guid ClientId,
    Guid? CredentialId,
    string Provider,
    string HostBaseUrl,
    string RepositoryId,
    int Number,
    string? ProviderThreadId = null,
    string? CommentId = null);
