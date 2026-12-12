// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;

/// <summary>
///     Serilog-backed implementation of <see cref="IUserAccountAuditLog" />. Each event carries a
///     stable <c>AuditEvent</c> property so downstream sinks can route on it, plus the target user
///     identifier, and the acting user for an administrator's change.
/// </summary>
public sealed class UserAccountAuditLog(ILogger<UserAccountAuditLog> logger) : IUserAccountAuditLog
{
    /// <summary>The value of the <c>Method</c> property of a sign-in through the provider for platform administrators.</summary>
    private const string PlatformIdentityProviderMethod = "platform_identity_provider";

    /// <summary>The value of the <c>Method</c> property of a sign-in through the provider for provisioned users.</summary>
    private const string ProvisionedIdentityProviderMethod = "provisioned_identity_provider";

    public void Disabled(Guid actorUserId, Guid targetUserId, string targetUsername)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} username={TargetUsername}",
            "user.disabled",
            actorUserId,
            targetUserId,
            targetUsername);
    }

    public void Reenabled(Guid actorUserId, Guid targetUserId, string targetUsername)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} username={TargetUsername}",
            "user.reenabled",
            actorUserId,
            targetUserId,
            targetUsername);
    }

    public void DisableBlockedByLastAdmin(Guid actorUserId, Guid targetUserId, string targetUsername)
    {
        logger.LogWarning(
            "{AuditEvent} blocked actor={ActorUserId} target={TargetUserId} username={TargetUsername} reason={Reason}",
            "user.disabled",
            actorUserId,
            targetUserId,
            targetUsername,
            "last_active_admin");
    }

    public void Deleted(Guid actorUserId, Guid targetUserId, string targetUsername)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} username={TargetUsername}",
            "user.deleted",
            actorUserId,
            targetUserId,
            targetUsername);
    }

    public void DeleteBlockedByLastAdmin(Guid actorUserId, Guid targetUserId, string targetUsername)
    {
        logger.LogWarning(
            "{AuditEvent} blocked actor={ActorUserId} target={TargetUserId} username={TargetUsername} reason={Reason}",
            "user.deleted",
            actorUserId,
            targetUserId,
            targetUsername,
            "last_active_admin");
    }

    public void SignedInThroughPlatformIdentityProvider(Guid userId, string username, string issuer, string subject)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} username={TargetUsername} method={Method} issuer={Issuer} subject={Subject}",
            "user.signed_in",
            userId,
            username,
            PlatformIdentityProviderMethod,
            issuer,
            subject);
    }

    public void PlatformIdentityProviderSignInRefused(Guid? userId, string? username, string issuer, string subject, string reason)
    {
        logger.LogWarning(
            "{AuditEvent} blocked target={TargetUserId} username={TargetUsername} method={Method} issuer={Issuer} subject={Subject} reason={Reason}",
            "user.signed_in",
            userId,
            username,
            PlatformIdentityProviderMethod,
            issuer,
            subject,
            reason);
    }

    public void PlatformAdministratorRightsGranted(Guid userId, string username, string issuer, string subject)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} username={TargetUsername} issuer={Issuer} subject={Subject}",
            "user.platform_admin_granted",
            userId,
            username,
            issuer,
            subject);
    }

    public void PlatformAdministratorRightsRevoked(Guid userId, string username, string issuer, string subject)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} username={TargetUsername} issuer={Issuer} subject={Subject}",
            "user.platform_admin_revoked",
            userId,
            username,
            issuer,
            subject);
    }

    public void SignedInThroughProvisionedIdentityProvider(Guid userId, string username, string issuer, string subject)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} username={TargetUsername} method={Method} issuer={Issuer} subject={Subject}",
            "user.signed_in",
            userId,
            username,
            ProvisionedIdentityProviderMethod,
            issuer,
            subject);
    }

    public void ProvisionedIdentityProviderSignInRefused(Guid? userId, string? username, string issuer, string subject, string reason)
    {
        logger.LogWarning(
            "{AuditEvent} blocked target={TargetUserId} username={TargetUsername} method={Method} issuer={Issuer} subject={Subject} reason={Reason}",
            "user.signed_in",
            userId,
            username,
            ProvisionedIdentityProviderMethod,
            issuer,
            subject,
            reason);
    }

    public void ProvisionedUserCreated(Guid actorUserId, Guid userId, string issuer)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} issuer={Issuer}",
            "user.provisioned",
            actorUserId,
            userId,
            issuer);
    }

    public void ProvisionedUserDisabledWithoutMembership(Guid actorUserId, Guid userId, string username)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} username={TargetUsername} reason={Reason}",
            "user.disabled",
            actorUserId,
            userId,
            username,
            "no_membership");
    }

    public void ProvisionedUserEnabledByMembership(Guid actorUserId, Guid userId, string username)
    {
        logger.LogInformation(
            "{AuditEvent} actor={ActorUserId} target={TargetUserId} username={TargetUsername} reason={Reason}",
            "user.reenabled",
            actorUserId,
            userId,
            username,
            "membership");
    }

    public void PersonalScmTokenStored(Guid userId, Guid credentialId, string provider, string hostBaseUrl, string scopePath, bool replaced)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} credential={CredentialId} provider={Provider} host={HostBaseUrl} scope={ScopePath} replaced={Replaced}",
            "user.scm_token_stored",
            userId,
            credentialId,
            provider,
            hostBaseUrl,
            scopePath,
            replaced);
    }

    public void PersonalScmTokenDeleted(Guid userId, Guid credentialId)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} credential={CredentialId}",
            "user.scm_token_deleted",
            userId,
            credentialId);
    }

    public void PullRequestCommentPosted(PullRequestCommentAudit audit) => this.LogCommentWrite("user.scm_comment_posted", audit, null);

    public void PullRequestCommentReplied(PullRequestCommentAudit audit) => this.LogCommentWrite("user.scm_comment_replied", audit, null);

    public void PullRequestThreadStatusChanged(PullRequestCommentAudit audit, string status) =>
        this.LogCommentWrite("user.scm_thread_status_changed", audit, status);

    public void PullRequestCommentEdited(PullRequestCommentAudit audit) => this.LogCommentWrite("user.scm_comment_edited", audit, null);

    public void PullRequestCommentDeleted(PullRequestCommentAudit audit) => this.LogCommentWrite("user.scm_comment_deleted", audit, null);

    public void PullRequestCommentRefused(PullRequestCommentAudit audit, string action, string refusal)
    {
        ArgumentNullException.ThrowIfNull(audit);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} thread={ProviderThreadId} comment={CommentId} action={Action} refusal={Refusal}",
            "user.scm_comment_refused",
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            audit.ProviderThreadId,
            audit.CommentId,
            action,
            refusal);
    }

    // The events of a vote name the pull request, the vote and the head commit. The text of a change request and the
    // token are never part of an event.
    public void PullRequestVoted(PullRequestActionAudit audit, string vote, string? headSha)
    {
        ArgumentNullException.ThrowIfNull(audit);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} vote={Vote} head={HeadSha} outcome={Outcome}",
            "user.scm_pull_request_voted",
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            ForLog(vote),
            ForLog(headSha),
            "voted");
    }

    public void PullRequestMerged(PullRequestActionAudit audit, PullRequestMergeAudit merge, string outcome)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(merge);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} head={HeadSha} strategy={Strategy} squash={Squash} deleteSourceBranch={DeleteSourceBranch} transitionWorkItems={TransitionWorkItems} bypass={Bypass} outcome={Outcome}",
            "user.scm_pull_request_merged",
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            ForLog(merge.HeadSha),
            ForLog(merge.Strategy),
            merge.Squash,
            merge.DeleteSourceBranch,
            merge.TransitionWorkItems,
            merge.Bypass,
            outcome);
    }

    public void PullRequestStateChanged(PullRequestActionAudit audit, string action)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var (auditEvent, outcome) = action switch
        {
            PullRequestActions.Close => ("user.scm_pull_request_closed", PullRequestActionOutcome.Closed),
            PullRequestActions.Reopen => ("user.scm_pull_request_reopened", PullRequestActionOutcome.Reopened),
            PullRequestActions.Ready => ("user.scm_pull_request_ready", PullRequestActionOutcome.Ready),
            PullRequestActions.Draft => ("user.scm_pull_request_drafted", PullRequestActionOutcome.Drafted),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "The action does not change the state of a pull request."),
        };
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} outcome={Outcome}",
            auditEvent,
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            outcome);
    }

    public void PullRequestActionRefused(PullRequestActionAudit audit, string action, string refusal)
    {
        ArgumentNullException.ThrowIfNull(audit);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} action={Action} refusal={Refusal}",
            "user.scm_pull_request_action_refused",
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            action,
            refusal);
    }

    public void ChatConversationDeleted(Guid userId, Guid clientId, Guid conversationId)
    {
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} conversation={ConversationId}",
            "user.chat_conversation_deleted",
            userId,
            clientId,
            conversationId);
    }

    public void ChatTurnCompleted(ChatTurnAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} conversation={ConversationId} turn={TurnId} connection={ConnectionId} model={ConfiguredModelId} outcome={Outcome} modelCalls={ModelCalls} toolCalls={ToolCalls} refusedToolCalls={RefusedToolCalls} inputTokens={InputTokens} outputTokens={OutputTokens} costUsd={EstimatedCostUsd} costIsApproximate={CostIsApproximate} repositories={Repositories} agent={AgentId} definitions={DefinitionVersions}",
            "user.chat_turn_completed",
            audit.UserId,
            audit.ClientId,
            audit.ConversationId,
            audit.TurnId,
            audit.Model.ConnectionId,
            audit.Model.ConfiguredModelId,
            audit.Outcome,
            audit.Totals.ModelCalls,
            audit.Totals.ToolCalls,
            audit.RefusedToolCalls,
            audit.Totals.InputTokens,
            audit.Totals.OutputTokens,
            audit.Totals.EstimatedCostUsd,
            audit.Totals.CostIsApproximate,
            string.Join(',', audit.Repositories),
            audit.Definitions?.Agent?.Id,
            string.Join(',', audit.AppliedVersions));
    }

    // The events of a write name the pull request, the thread and the created comment. The text of the comment and the
    // token are never part of an event.
    private void LogCommentWrite(string auditEvent, PullRequestCommentAudit audit, string? status)
    {
        ArgumentNullException.ThrowIfNull(audit);
        logger.LogInformation(
            "{AuditEvent} target={TargetUserId} client={ClientId} credential={CredentialId} provider={Provider} host={HostBaseUrl} repository={RepositoryId} number={PullRequestNumber} thread={ProviderThreadId} comment={CommentId} status={ThreadStatus} outcome={Outcome}",
            auditEvent,
            audit.UserId,
            audit.ClientId,
            audit.CredentialId,
            audit.Provider,
            audit.HostBaseUrl,
            audit.RepositoryId,
            audit.Number,
            audit.ProviderThreadId,
            audit.CommentId,
            status,
            "written");
    }

    // The head commit, the vote and the merge strategy come from the request of the user. Line breaks are removed so that
    // such a value cannot start a forged entry in a text sink.
    private static string? ForLog(string? value) =>
        value?.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
}
