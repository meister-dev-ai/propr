// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>
///     Which votes the caller can cast and which actions the caller can take on the pull request in the client, and the
///     readiness of the pull request.
/// </summary>
/// <param name="Provider">The provider family of the pull request.</param>
/// <param name="Token">The personal token ProPR would use; null when the caller has none that covers the pull request.</param>
/// <param name="Code">
///     Why the caller can take no action on the pull request: <c>unlicensed</c> when the installation has no license for
///     pull request actions, <c>action_role</c>, <c>elevation_required</c>, <c>not_live</c>,
///     <c>personal_tokens_disabled</c>, <c>no_covering_token</c> or <c>token_refused</c>; null when the rules of the
///     provider decide each vote.
/// </param>
/// <param name="Message">What the caller needs to know or do, when <c>code</c> is set.</param>
/// <param name="IsAuthor">Whether the account of <c>token</c> wrote the pull request.</param>
/// <param name="CurrentVote">The current vote of the account of <c>token</c>, or null.</param>
/// <param name="Votes">The votes of the provider in the order of the vote menu, each with its availability.</param>
/// <param name="Readiness">The readiness of the pull request, or null when ProPR did not read it.</param>
/// <param name="ReadinessReadAt">When the read of the readiness began, or null.</param>
/// <param name="ReadinessFailure">Why ProPR could not read the readiness, or null.</param>
/// <param name="Actions">The actions of the provider in the order of the header, each with its availability.</param>
/// <param name="Bypass">
///     Whether ProPR offers the caller a completion despite blocking branch policies, with the reason when not; null on a
///     provider without such a bypass.
/// </param>
public sealed record PullRequestActionAccessResponse(
    ScmProvider Provider,
    PullRequestCommentTokenResponse? Token,
    string? Code,
    string? Message,
    bool IsAuthor,
    string? CurrentVote,
    IReadOnlyList<PullRequestVoteResponse> Votes,
    PullRequestReadinessResponse? Readiness,
    DateTimeOffset? ReadinessReadAt,
    PullRequestViewLiveFailure? ReadinessFailure,
    IReadOnlyList<PullRequestActionEntryResponse> Actions,
    PullRequestBypassResponse? Bypass)
{
    internal static PullRequestActionAccessResponse From(PullRequestActionAccess access) =>
        new(
            access.Provider,
            access.Token is { } token ? new PullRequestCommentTokenResponse(token.CredentialId, token.DisplayName, token.AccountLogin) : null,
            access.Refusal?.Code,
            access.Refusal?.Message,
            access.IsAuthor,
            access.CurrentVote,
            access.Votes.Select(vote => new PullRequestVoteResponse(vote.Name, vote.Label, vote.Available, vote.Code, vote.Message, vote.RequiresText))
                .ToList(),
            access.Readiness is { } readiness ? PullRequestReadinessResponse.From(readiness) : null,
            access.ReadinessReadAt,
            access.ReadinessFailure,
            access.Actions.Select(action => new PullRequestActionEntryResponse(action.Name, action.Label, action.Available, action.Code, action.Message))
                .ToList(),
            access.Bypass is { } bypass ? new PullRequestBypassResponse(bypass.Available, bypass.Code, bypass.Message) : null);
}

/// <summary>An action of the header of the PR view.</summary>
/// <param name="Name">The action: <c>merge</c>, <c>close</c>, <c>reopen</c>, <c>ready</c> or <c>draft</c>.</param>
/// <param name="Label">
///     The label of the provider for the action, such as Complete, Abandon, Reactivate, Publish and Mark as draft on Azure
///     DevOps.
/// </param>
/// <param name="Available">Whether the caller can take the action now.</param>
/// <param name="Code">
///     Why the caller cannot take the action: a code of the access, <c>action_unsupported</c> for an action that ProPR
///     does not take on the provider, <c>state_changed</c> for a state that does not allow the action, and for a merge
///     <c>completion_queued</c>, <c>merge_conflict</c> or <c>merge_blocked</c>. Null when the action is available.
/// </param>
/// <param name="Message">
///     Why the caller cannot take the action, or for an available action a note, such as a bypass of branch policies that
///     a blocked completion needs, the votes that Azure DevOps removes from a new draft, or the title that ProPR changes on
///     Forgejo. Null otherwise.
/// </param>
public sealed record PullRequestActionEntryResponse(string Name, string Label, bool Available, string? Code, string? Message);

/// <summary>Whether ProPR offers the caller a completion despite blocking Azure DevOps branch policies.</summary>
/// <param name="Available">Whether the caller can complete the pull request with a bypass and a reason.</param>
/// <param name="Code">
///     Why the bypass is not offered: a code of the access or of the merge, <c>no_blocking_policy</c> when no blocking
///     branch policy keeps the completion back, or <c>bypass_role</c> without a membership in the client with the role
///     Client administrator. Null when the bypass is offered.
/// </param>
/// <param name="Message">Why the bypass is not offered, or null.</param>
public sealed record PullRequestBypassResponse(bool Available, string? Code, string? Message);

/// <summary>A vote of the vote menu.</summary>
/// <param name="Name">
///     The vote: <c>approve</c>, <c>approveWithSuggestions</c>, <c>waitForAuthor</c>, <c>requestChanges</c>,
///     <c>reject</c> or <c>reset</c>.
/// </param>
/// <param name="Label">The label of the provider for the vote.</param>
/// <param name="Available">Whether the caller can cast the vote now.</param>
/// <param name="Code">
///     Why the caller cannot cast the vote: a code of the access, <c>state_changed</c> for a merged, closed or, on Azure
///     DevOps, draft pull request or a reset without a vote, and <c>own_pull_request</c> for a vote that the provider
///     refuses to the author. Null when the vote is available.
/// </param>
/// <param name="Message">
///     Why the caller cannot cast the vote, or for an available vote a note, such as an approval of the author that the
///     branch policy does not count. Null otherwise.
/// </param>
/// <param name="RequiresText">Whether the provider requires a text with the vote.</param>
public sealed record PullRequestVoteResponse(string Name, string Label, bool Available, string? Code, string? Message, bool RequiresText);

/// <summary>The readiness of a pull request: the reviewers and their votes, the mergeability with its blockers, and the merge options.</summary>
/// <param name="State">Open, draft, merged or closed.</param>
/// <param name="Revision">
///     The revision. Its key compares with <c>revisionKey</c> of the file list, so the PR view can tell whether a push
///     arrived after the user looked at the changes.
/// </param>
/// <param name="AuthorLogin">The login of the author at the provider, or null.</param>
/// <param name="Reviewers">The reviewers with their current votes.</param>
/// <param name="Mergeability"><c>mergeable</c>, <c>blocked</c>, <c>conflicts</c>, <c>checking</c> or <c>unknown</c>.</param>
/// <param name="Blockers">The reasons why the provider does not merge the pull request now.</param>
/// <param name="MergeOptions">The merge options of the repository.</param>
/// <param name="SourceIsFork">Whether the source branch lies in a fork.</param>
/// <param name="CompletionQueued">Whether an Azure DevOps completion of the pull request is queued.</param>
/// <param name="AutoCompleteSetBy">Who set auto-complete on an Azure DevOps pull request, or null.</param>
/// <param name="MergeFailureMessage">The message of a failed Azure DevOps merge, or null.</param>
/// <param name="AuthorApprovalCounts">
///     Whether an approval of the author counts on Azure DevOps or GitLab, or null when the repository has no such setting
///     or ProPR cannot read it.
/// </param>
/// <param name="ChecksState">
///     The combined state of every check of the head commit on GitHub and Forgejo, such as <c>success</c>, <c>pending</c>
///     or <c>failure</c>, or null. The state also covers checks that the branch does not require; the checks that block
///     the merge appear among <c>blockers</c>.
/// </param>
public sealed record PullRequestReadinessResponse(
    CodeReviewState State,
    PullRequestViewRevisionResponse Revision,
    string? AuthorLogin,
    IReadOnlyList<PullRequestReadinessReviewerResponse> Reviewers,
    PullRequestMergeability Mergeability,
    IReadOnlyList<PullRequestReadinessBlockerResponse> Blockers,
    PullRequestMergeOptionsResponse MergeOptions,
    bool SourceIsFork,
    bool CompletionQueued,
    string? AutoCompleteSetBy,
    string? MergeFailureMessage,
    bool? AuthorApprovalCounts,
    string? ChecksState)
{
    internal static PullRequestReadinessResponse From(PullRequestReadiness readiness) =>
        new(
            readiness.State,
            PullRequestViewRevisionResponse.From(readiness.Revision),
            readiness.AuthorLogin,
            readiness.Reviewers.Select(reviewer => new PullRequestReadinessReviewerResponse(
                    reviewer.Login, reviewer.DisplayName, reviewer.Vote, reviewer.IsRequired))
                .ToList(),
            readiness.Mergeability,
            readiness.Blockers.Select(blocker => new PullRequestReadinessBlockerResponse(blocker.Kind, blocker.Name, blocker.Status)).ToList(),
            PullRequestMergeOptionsResponse.From(readiness.MergeOptions),
            readiness.SourceIsFork,
            readiness.CompletionQueued,
            readiness.AutoCompleteSetBy,
            readiness.MergeFailureMessage,
            readiness.AuthorApprovalCounts,
            readiness.ChecksState);
}

/// <summary>A reviewer of a pull request with the current vote.</summary>
/// <param name="Login">The login, user name or unique name at the provider.</param>
/// <param name="DisplayName">The name that the provider shows, or null.</param>
/// <param name="Vote">The vote as in <c>votes[].name</c> other than <c>reset</c>, or null without a vote.</param>
/// <param name="IsRequired">Whether the provider marks the reviewer as required.</param>
public sealed record PullRequestReadinessReviewerResponse(string Login, string? DisplayName, string? Vote, bool IsRequired);

/// <summary>A reason why the provider does not merge a pull request now.</summary>
/// <param name="Kind">
///     <c>policy</c>, <c>approvals</c>, <c>changesRequested</c>, <c>checks</c>, <c>discussions</c>, <c>behind</c>,
///     <c>conflicts</c>, <c>draft</c> or <c>other</c>.
/// </param>
/// <param name="Name">The reason as the readiness line shows it.</param>
/// <param name="Status">
///     The status that the provider reports, such as <c>rejected</c> or <c>running</c>, <c>expected</c> for a required
///     check that has not reported, or null.
/// </param>
public sealed record PullRequestReadinessBlockerResponse(string Kind, string Name, string? Status)
{
    internal static PullRequestReadinessBlockerResponse From(PullRequestReadinessBlocker blocker) => new(blocker.Kind, blocker.Name, blocker.Status);
}

/// <summary>The merge options of the repository of a pull request.</summary>
/// <param name="Strategies">The strategies that the repository allows, under the names of the provider's API.</param>
/// <param name="DefaultStrategy">The strategy that the merge uses when the user does not choose one, or null.</param>
/// <param name="Squash">The squash setting of a GitLab project; null on the other providers, where a strategy squashes.</param>
/// <param name="DeleteSourceBranch">The deletion of the source branch.</param>
/// <param name="TakesMessage">Whether the provider takes a message for the merge commit.</param>
/// <param name="TransitionWorkItems">Whether the provider can complete the linked work items with the merge; Azure DevOps only.</param>
/// <param name="Note">A note on the options, such as merge types that ProPR could not read, or null.</param>
public sealed record PullRequestMergeOptionsResponse(
    IReadOnlyList<PullRequestMergeStrategyResponse> Strategies,
    string? DefaultStrategy,
    PullRequestSquashOptionResponse? Squash,
    PullRequestBranchDeletionResponse DeleteSourceBranch,
    bool TakesMessage,
    bool TransitionWorkItems,
    string? Note)
{
    internal static PullRequestMergeOptionsResponse From(PullRequestMergeOptions options) =>
        new(
            options.Strategies.Select(strategy => new PullRequestMergeStrategyResponse(strategy.Name, strategy.Label)).ToList(),
            options.DefaultStrategy,
            options.Squash is { } squash ? new PullRequestSquashOptionResponse(squash.Mode, squash.Default) : null,
            new PullRequestBranchDeletionResponse(options.DeleteSourceBranch.Available, options.DeleteSourceBranch.Default, options.DeleteSourceBranch.Fixed),
            options.TakesMessage,
            options.TransitionWorkItems,
            options.Note);
}

/// <summary>A merge strategy that the repository allows.</summary>
/// <param name="Name">The name of the provider's API, such as <c>squash</c> or <c>rebase-merge</c>.</param>
/// <param name="Label">The label that the provider shows.</param>
public sealed record PullRequestMergeStrategyResponse(string Name, string Label);

/// <summary>The squash setting of a GitLab project.</summary>
/// <param name="Mode"><c>never</c>, <c>optional</c> or <c>always</c>.</param>
/// <param name="Default">Whether the merge squashes when the user does not decide.</param>
public sealed record PullRequestSquashOptionResponse(PullRequestSquashMode Mode, bool Default);

/// <summary>The deletion of the source branch after a merge.</summary>
/// <param name="Available">Whether ProPR can delete the source branch; false for a pull request from a fork.</param>
/// <param name="Default">Whether the merge deletes the source branch when the user does not decide.</param>
/// <param name="Fixed">Whether the repository deletes merged branches itself, so the user cannot keep the branch.</param>
public sealed record PullRequestBranchDeletionResponse(bool Available, bool Default, bool Fixed);

/// <summary>A vote that the caller casts on a pull request.</summary>
/// <param name="Vote">
///     The vote: <c>approve</c>, <c>approveWithSuggestions</c>, <c>waitForAuthor</c>, <c>requestChanges</c>,
///     <c>reject</c> or <c>reset</c>, as the vote menu of <c>action-access</c> lists it for the provider.
/// </param>
/// <param name="HeadSha">The full head commit of the revision that the caller saw; required for every vote except <c>reset</c>.</param>
/// <param name="Text">
///     The text of the vote, 1 to 8,000 characters; required for a change request on GitHub and Forgejo and not accepted
///     with any other vote.
/// </param>
public sealed record PullRequestVoteCastRequest(string? Vote, string? HeadSha, string? Text);

/// <summary>A merge or completion that the caller asks for.</summary>
/// <param name="HeadSha">The full head commit of the revision that the caller saw; required.</param>
/// <param name="Strategy">
///     The merge strategy under the name of the provider's API, as <c>mergeOptions.strategies</c> of <c>action-access</c>
///     lists it; the default of the repository when left out.
/// </param>
/// <param name="Squash">Whether a GitLab merge squashes; the default of the project when left out. Not accepted on other providers.</param>
/// <param name="DeleteSourceBranch">Whether the provider deletes the source branch after the merge; the default of the repository when left out.</param>
/// <param name="Message">The message of the merge commit, at most 8,000 characters; the default message of the provider when left out.</param>
/// <param name="TransitionWorkItems">Whether Azure DevOps completes the linked work items; off when left out. Not accepted on other providers.</param>
/// <param name="BypassPolicies">Whether Azure DevOps completes the pull request despite blocking branch policies.</param>
/// <param name="BypassReason">The reason of the bypass, 1 to 500 characters; required with <c>bypassPolicies</c>.</param>
public sealed record PullRequestMergeActionRequest(
    string? HeadSha,
    string? Strategy,
    bool? Squash,
    bool? DeleteSourceBranch,
    string? Message,
    bool? TransitionWorkItems,
    bool? BypassPolicies,
    string? BypassReason);

/// <summary>The answer to a vote or an action that the provider carried out.</summary>
/// <param name="Outcome">
///     <c>voted</c>, <c>merged</c>, <c>queued</c> for an Azure DevOps completion that runs later, <c>closed</c>,
///     <c>reopened</c>, <c>ready</c> or <c>drafted</c>.
/// </param>
/// <param name="State">The state of the PR view after the write, or null when ProPR could not read it again.</param>
/// <param name="Access">The votes of the caller and the readiness after the write, or null when ProPR could not read them again.</param>
/// <param name="Note">A note on the merge, such as a source branch that the provider did not delete, or null.</param>
public sealed record PullRequestActionResultResponse(
    string Outcome,
    PullRequestViewStateResponse? State,
    PullRequestActionAccessResponse? Access,
    string? Note = null)
{
    internal static PullRequestActionResultResponse From(PullRequestActionOutcome outcome) =>
        new(
            outcome.Outcome!,
            outcome.State is { } state ? PullRequestViewStateResponse.From(state) : null,
            outcome.Access is { } access ? PullRequestActionAccessResponse.From(access) : null,
            outcome.Note);
}

/// <summary>The answer when ProPR did not cast the vote or take the action, or the provider did not confirm it.</summary>
/// <param name="Error">What the caller needs to know or do.</param>
/// <param name="Code">
///     <c>action_role</c>, <c>bypass_role</c>, <c>personal_tokens_disabled</c>, <c>no_covering_token</c>,
///     <c>token_refused</c>, <c>token_permission</c>, <c>same_account_as_connection</c>, <c>not_live</c>,
///     <c>revision_changed</c>, <c>state_changed</c>, <c>own_pull_request</c>, <c>action_unsupported</c>,
///     <c>merge_blocked</c>, <c>merge_conflict</c>, <c>strategy_not_allowed</c>, <c>completion_queued</c>,
///     <c>throttled</c>, <c>write_refused</c>, <c>write_unconfirmed</c>, <c>provider_unavailable</c> or
///     <c>audit_unavailable</c>.
/// </param>
/// <param name="RetryAfterSeconds">For <c>throttled</c>, the seconds after which the caller tries again, as in the Retry-After header.</param>
/// <param name="ProviderStatus">The HTTP status of the provider's answer, when the provider answered.</param>
/// <param name="Revision">
///     For <c>revision_changed</c>, the current revision of the pull request; its head commit is null when ProPR could not
///     read it. Null for every other code.
/// </param>
/// <param name="State">For <c>state_changed</c> from the rules of ProPR, the current state of the pull request; otherwise null.</param>
/// <param name="Blockers">
///     For <c>merge_blocked</c> and <c>merge_conflict</c>, the reasons that block the merge in a readiness read after the
///     refusal; null when ProPR could not read them and for every other code.
/// </param>
public sealed record PullRequestActionRefusedResponse(
    string Error,
    string Code,
    int? RetryAfterSeconds,
    int? ProviderStatus,
    PullRequestViewRevisionResponse? Revision,
    CodeReviewState? State,
    IReadOnlyList<PullRequestReadinessBlockerResponse>? Blockers = null);
