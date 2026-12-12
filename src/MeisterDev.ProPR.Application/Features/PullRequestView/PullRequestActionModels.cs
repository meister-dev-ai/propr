// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The codes with which ProPR refuses a vote or a change of the state of a pull request.</summary>
public static class PullRequestActionRefusals
{
    /// <summary>The caller's role in the client allows reading only.</summary>
    public const string ActionRole = "action_role";

    /// <summary>The tenant of the client does not permit personal tokens.</summary>
    public const string PersonalTokensDisabled = PullRequestWriteRefusals.PersonalTokensDisabled;

    /// <summary>No personal token of the caller covers the repository of the pull request.</summary>
    public const string NoCoveringToken = PullRequestWriteRefusals.NoCoveringToken;

    /// <summary>The provider refused the covering token at its last check or at this write.</summary>
    public const string TokenRefused = PullRequestWriteRefusals.TokenRefused;

    /// <summary>ProPR cannot read the pull request live with a connection of the client.</summary>
    public const string NotLive = PullRequestWriteRefusals.NotLive;

    /// <summary>The installation has no license for pull request actions.</summary>
    public const string Unlicensed = PullRequestWriteRefusals.Unlicensed;

    /// <summary>The pull request is not in a state that allows the vote or the action, or the caller has no vote to reset.</summary>
    public const string StateChanged = "state_changed";

    /// <summary>The provider does not accept this vote from the author of the pull request.</summary>
    public const string OwnPullRequest = "own_pull_request";

    /// <summary>The provider has no such vote or action.</summary>
    public const string ActionUnsupported = PullRequestCommentRefusals.ActionUnsupported;

    /// <summary>The head of the pull request is not the commit that the user saw.</summary>
    public const string RevisionChanged = PullRequestCommentRefusals.RevisionChanged;

    /// <summary>The token or its account lacks a permission that the vote or the action needs.</summary>
    public const string TokenPermission = PullRequestCommentRefusals.TokenPermission;

    /// <summary>The token belongs to the account of the client's connection.</summary>
    public const string SameAccountAsConnection = PullRequestCommentRefusals.SameAccountAsConnection;

    /// <summary>The provider limits the requests of the token's account.</summary>
    public const string Throttled = PullRequestCommentRefusals.Throttled;

    /// <summary>The provider refused the request.</summary>
    public const string WriteRefused = PullRequestCommentRefusals.WriteRefused;

    /// <summary>The request reached the provider, but no answer confirmed the change.</summary>
    public const string WriteUnconfirmed = PullRequestCommentRefusals.WriteUnconfirmed;

    /// <summary>ProPR could not reach the provider, and nothing was changed.</summary>
    public const string ProviderUnavailable = PullRequestCommentRefusals.ProviderUnavailable;

    /// <summary>
    ///     The request asks for a bypass of branch policies, and the caller holds no membership in the client with the role
    ///     Client administrator, or is a platform administrator.
    /// </summary>
    public const string BypassRole = "bypass_role";

    /// <summary>A branch policy, a missing approval, a check or an open discussion keeps the provider from merging.</summary>
    public const string MergeBlocked = "merge_blocked";

    /// <summary>The source and the target branch of the pull request have conflicts.</summary>
    public const string MergeConflict = "merge_conflict";

    /// <summary>The repository does not allow the requested strategy, squash setting or deletion of the source branch.</summary>
    public const string StrategyNotAllowed = "strategy_not_allowed";

    /// <summary>A completion of the pull request is already queued at the provider.</summary>
    public const string CompletionQueued = "completion_queued";

    /// <summary>ProPR could not record a bypass of branch policies in the audit history of the tenant, so it sent nothing.</summary>
    public const string AuditUnavailable = "audit_unavailable";

    /// <summary>The bypass is not needed, because no blocking branch policy keeps the provider from merging.</summary>
    public const string NoBlockingPolicy = "no_blocking_policy";
}

/// <summary>The votes and actions that a writer can carry out on its provider.</summary>
/// <param name="Votes">The votes, names of <see cref="PullRequestVotes" />.</param>
/// <param name="Actions">The actions, names of <see cref="PullRequestActions" />.</param>
/// <param name="BypassesPolicies">Whether the writer can merge despite blocking branch policies.</param>
public sealed record PullRequestActionCapabilities(IReadOnlyCollection<string> Votes, IReadOnlyCollection<string> Actions, bool BypassesPolicies = false);

/// <summary>A vote that ProPR checked and that a writer sends to the provider.</summary>
/// <param name="Vote">The vote, a name of <see cref="PullRequestVotes" /> that the provider offers.</param>
/// <param name="HeadSha">The head commit that the user saw and that ProPR compared with the provider, or null for a reset.</param>
/// <param name="Text">The text of the vote where the provider takes one, or null.</param>
/// <param name="CurrentVote">The vote of the token's account before this vote, as the readiness read before the write showed it.</param>
/// <param name="IsAuthor">Whether the token's account wrote the pull request.</param>
public sealed record PullRequestVoteWrite(string Vote, string? HeadSha, string? Text, string? CurrentVote, bool IsAuthor);

/// <summary>The vote that a user asks ProPR to cast.</summary>
/// <param name="Vote">The vote, a canonical name of <see cref="PullRequestVotes" />.</param>
/// <param name="HeadSha">The head commit that the user saw, or null for a reset.</param>
/// <param name="Text">The text of the vote, or null.</param>
public sealed record PullRequestVoteRequest(string Vote, string? HeadSha, string? Text);

/// <summary>The answer to a vote or an action of a user on a pull request.</summary>
/// <param name="Refusal">The code of the refusal, or null when the provider carried out the change.</param>
/// <param name="Message">What the user needs to know about the refusal, or null.</param>
/// <param name="Outcome">What the provider did, such as <c>voted</c>, or null for a refusal.</param>
/// <param name="State">
///     The state of the PR view read again after the change, or null when the read failed or the change was refused.
/// </param>
/// <param name="Access">The votes that the user can cast after the change, or null when the read failed or the change was refused.</param>
/// <param name="RetryAfter">For a throttled request, how long to wait.</param>
/// <param name="ProviderStatus">The HTTP status of the provider answer of a refused change, when there was one.</param>
/// <param name="Revision">For <see cref="PullRequestActionRefusals.RevisionChanged" />, the current revision of the pull request.</param>
/// <param name="PullRequestState">For <see cref="PullRequestActionRefusals.StateChanged" />, the current state of the pull request.</param>
public sealed record PullRequestActionOutcome(
    string? Refusal,
    string? Message,
    string? Outcome,
    PullRequestViewState? State,
    PullRequestActionAccess? Access,
    TimeSpan? RetryAfter = null,
    int? ProviderStatus = null,
    PullRequestViewRevision? Revision = null,
    CodeReviewState? PullRequestState = null)
{
    /// <summary>The outcome of a vote that the provider recorded.</summary>
    public const string Voted = "voted";

    /// <summary>The outcome of a merge that the provider carried out.</summary>
    public const string Merged = "merged";

    /// <summary>The outcome of a completion that the provider queued and carries out later.</summary>
    public const string Queued = "queued";

    /// <summary>The outcome of a close or an abandonment that the provider carried out.</summary>
    public const string Closed = "closed";

    /// <summary>The outcome of a reopening or a reactivation that the provider carried out.</summary>
    public const string Reopened = "reopened";

    /// <summary>The outcome of the publishing of a draft that the provider carried out.</summary>
    public const string Ready = "ready";

    /// <summary>The outcome of the conversion of a pull request to a draft that the provider carried out.</summary>
    public const string Drafted = "drafted";

    /// <summary>
    ///     For <see cref="PullRequestActionRefusals.MergeBlocked" />, the reasons of a readiness read after the refusal, or
    ///     null when ProPR could not read them.
    /// </summary>
    public IReadOnlyList<PullRequestReadinessBlocker>? Blockers { get; init; }

    /// <summary>A note on a change that the provider carried out, such as a source branch that it did not delete, or null.</summary>
    public string? Note { get; init; }

    /// <summary>Whether the provider carried out the change.</summary>
    public bool Succeeded => this.Refusal is null;
}

/// <summary>A vote that the caller can or cannot cast on a pull request, as the vote menu of the PR view lists it.</summary>
/// <param name="Name">The vote, a name of <see cref="PullRequestVotes" />.</param>
/// <param name="Label">The label that the provider uses for the vote.</param>
/// <param name="Available">Whether ProPR would accept the vote of the caller now.</param>
/// <param name="Code">Why the vote is not available, as a code of <see cref="PullRequestActionRefusals" />, or null.</param>
/// <param name="Message">
///     Why the vote is not available, or for an available vote a note that the caller needs to know, such as an approval of
///     the author that a branch policy does not count; otherwise null.
/// </param>
/// <param name="RequiresText">Whether the provider requires a text with the vote.</param>
public sealed record PullRequestVoteEntry(string Name, string Label, bool Available, string? Code, string? Message, bool RequiresText);

/// <summary>What a user can do on a pull request with a personal token, and the readiness of the pull request.</summary>
/// <param name="Provider">The provider of the pull request.</param>
/// <param name="Token">The covering token, when one covers the pull request.</param>
/// <param name="Refusal">The first failing check of the write access when the caller can take no action at all, or null.</param>
/// <param name="Readiness">
///     The readiness of the pull request, read with the connection of the client, or null when ProPR did not read it or
///     the read failed.
/// </param>
/// <param name="ReadinessReadAt">When the read of the readiness began, or null without a readiness.</param>
/// <param name="ReadinessFailure">Why ProPR could not read the readiness, or null.</param>
/// <param name="IsAuthor">Whether the account of the covering token wrote the pull request, compared without case.</param>
/// <param name="CurrentVote">The vote of the account of the covering token in the readiness, or null when it has none.</param>
/// <param name="Votes">The votes that the provider offers, each with its availability for the caller.</param>
/// <param name="Actions">The actions that the provider offers, each with its availability for the caller.</param>
/// <param name="Bypass">
///     Whether ProPR offers the caller a merge despite blocking branch policies, or null on a provider without such a
///     bypass.
/// </param>
public sealed record PullRequestActionAccess(
    ScmProvider Provider,
    PullRequestCommentToken? Token,
    PullRequestWriteRefusal? Refusal,
    PullRequestReadiness? Readiness,
    DateTimeOffset? ReadinessReadAt,
    PullRequestViewLiveFailure? ReadinessFailure,
    bool IsAuthor,
    string? CurrentVote,
    IReadOnlyList<PullRequestVoteEntry> Votes,
    IReadOnlyList<PullRequestActionEntry> Actions,
    PullRequestBypassOffer? Bypass);

/// <summary>An action that the caller can or cannot take on a pull request, as the header of the PR view offers it.</summary>
/// <param name="Name">The action, a name of <see cref="PullRequestActions" />.</param>
/// <param name="Label">The label that the provider uses for the action, such as Complete or Abandon on Azure DevOps.</param>
/// <param name="Available">Whether ProPR would accept the action of the caller now.</param>
/// <param name="Code">Why the action is not available, as a code of <see cref="PullRequestActionRefusals" />, or null.</param>
/// <param name="Message">
///     Why the action is not available, or for an available action a note that the caller needs to know before taking it,
///     such as a bypass of branch policies that a blocked completion needs; otherwise null.
/// </param>
public sealed record PullRequestActionEntry(string Name, string Label, bool Available, string? Code, string? Message);

/// <summary>Whether ProPR offers the caller a merge despite blocking branch policies.</summary>
/// <param name="Available">Whether ProPR offers the bypass to the caller.</param>
/// <param name="Code">Why the bypass is not offered, as a code of <see cref="PullRequestActionRefusals" />, or null.</param>
/// <param name="Message">Why the bypass is not offered, or null.</param>
public sealed record PullRequestBypassOffer(bool Available, string? Code, string? Message);

/// <summary>The merge that a user asks ProPR to carry out, checked with <see cref="PullRequestActionService.ValidateMerge" />.</summary>
/// <param name="HeadSha">The full head commit that the user saw.</param>
/// <param name="Strategy">The merge strategy under the name of the provider's API, or null for the default of the repository.</param>
/// <param name="Squash">Whether a GitLab merge squashes, or null for the default of the project.</param>
/// <param name="DeleteSourceBranch">Whether the provider deletes the source branch after the merge, or null for the default of the repository.</param>
/// <param name="Message">The message of the merge commit, or null for the default message of the provider.</param>
/// <param name="TransitionWorkItems">Whether Azure DevOps completes the linked work items, or null for no transition.</param>
/// <param name="BypassReason">The reason of a bypass of Azure DevOps branch policies, or null without a bypass.</param>
public sealed record PullRequestMergeRequest(
    string HeadSha,
    string? Strategy,
    bool? Squash,
    bool? DeleteSourceBranch,
    string? Message,
    bool? TransitionWorkItems,
    string? BypassReason)
{
    /// <summary>Whether the request asks for a bypass of branch policies.</summary>
    public bool BypassPolicies => this.BypassReason is not null;
}

/// <summary>A merge that ProPR checked against the merge options of the repository and that a writer sends to the provider.</summary>
/// <param name="HeadSha">The head commit that the user saw and that ProPR compared with the provider.</param>
/// <param name="Strategy">The merge strategy under the name of the provider's API, or null to send none.</param>
/// <param name="Squash">Whether a GitLab merge squashes; the other providers squash through the strategy.</param>
/// <param name="DeleteSourceBranch">Whether the source branch is deleted after the merge.</param>
/// <param name="RepositoryDeletesSourceBranch">Whether the repository deletes merged branches itself.</param>
/// <param name="Message">The message of the merge commit, or null for the default message of the provider.</param>
/// <param name="TransitionWorkItems">Whether Azure DevOps completes the linked work items.</param>
/// <param name="BypassReason">The reason of a bypass of Azure DevOps branch policies, or null without a bypass.</param>
public sealed record PullRequestMergeWrite(
    string HeadSha,
    string? Strategy,
    bool Squash,
    bool DeleteSourceBranch,
    bool RepositoryDeletesSourceBranch,
    string? Message,
    bool TransitionWorkItems,
    string? BypassReason)
{
    /// <summary>
    ///     The name of the source branch from the readiness that ProPR checked before the merge, or null when the reader of
    ///     the provider does not provide it.
    /// </summary>
    public string? SourceBranch { get; init; }
}

/// <summary>A change of the draft state that a writer sends to the provider.</summary>
/// <param name="Draft">True to convert the pull request to a draft, false to publish the draft.</param>
/// <param name="Title">
///     The title of the pull request as ProPR read it from the provider before the change. Forgejo marks a draft by a prefix
///     of the title, so its writer changes the title.
/// </param>
/// <param name="NodeId">
///     The GraphQL node id of a GitHub pull request from the readiness that ProPR read with the connection, or null on the
///     other providers.
/// </param>
public sealed record PullRequestDraftWrite(bool Draft, string Title, string? NodeId);

/// <summary>What the provider did with a merge.</summary>
/// <param name="Queued">Whether the provider queued the completion and carries it out later.</param>
/// <param name="Note">A note on the merge, such as a source branch that the provider did not delete, or null.</param>
public sealed record PullRequestMergeResult(bool Queued, string? Note = null)
{
    /// <summary>A merge that the provider carried out without a note.</summary>
    public static PullRequestMergeResult Merged { get; } = new(false);
}
