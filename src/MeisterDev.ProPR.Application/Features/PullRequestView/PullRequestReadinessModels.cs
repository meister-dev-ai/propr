// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>Whether the provider can merge a pull request now.</summary>
public enum PullRequestMergeability
{
    /// <summary>ProPR cannot tell, for example because the pull request is merged or closed.</summary>
    Unknown = 0,

    /// <summary>The provider can merge the pull request now.</summary>
    Mergeable = 1,

    /// <summary>A policy, an approval, a check, a discussion, the draft state or the base branch blocks the merge.</summary>
    Blocked = 2,

    /// <summary>The source and the target branch conflict.</summary>
    Conflicts = 3,

    /// <summary>The provider still computes whether the pull request can be merged.</summary>
    Checking = 4,
}

/// <summary>The kinds of the reasons why a provider does not merge a pull request.</summary>
public static class PullRequestBlockerKinds
{
    /// <summary>An Azure DevOps branch policy or a GitHub branch rule.</summary>
    public const string Policy = "policy";

    /// <summary>Required approvals are missing.</summary>
    public const string Approvals = "approvals";

    /// <summary>A reviewer requested changes.</summary>
    public const string ChangesRequested = "changesRequested";

    /// <summary>A build or a status check is running, failed or missing.</summary>
    public const string Checks = "checks";

    /// <summary>Discussions are not resolved.</summary>
    public const string Discussions = "discussions";

    /// <summary>The source branch is behind the target branch and needs a rebase or an update.</summary>
    public const string Behind = "behind";

    /// <summary>The source and the target branch conflict.</summary>
    public const string Conflicts = "conflicts";

    /// <summary>The pull request is a draft.</summary>
    public const string Draft = "draft";

    /// <summary>Another reason that the provider names.</summary>
    public const string Other = "other";
}

/// <summary>A reason why the provider does not merge a pull request now.</summary>
/// <param name="Kind">A kind of <see cref="PullRequestBlockerKinds" />.</param>
/// <param name="Name">The reason as the readiness line shows it, such as the name of a policy or "1 of 2 required approvals".</param>
/// <param name="Status">
///     The status that the provider reports, such as <c>rejected</c> or <c>running</c>, <c>expected</c> for a required
///     check that has not reported, or null.
/// </param>
public sealed record PullRequestReadinessBlocker(string Kind, string Name, string? Status = null);

/// <summary>A reviewer of a pull request with the reviewer's current vote.</summary>
/// <param name="Login">The login, user name or unique name at the provider.</param>
/// <param name="DisplayName">The name that the provider shows, or null.</param>
/// <param name="Vote">The vote, a name of <see cref="PullRequestVotes" /> other than reset, or null without a vote.</param>
/// <param name="IsRequired">Whether the provider marks the reviewer as required.</param>
public sealed record PullRequestReadinessReviewer(string Login, string? DisplayName, string? Vote, bool IsRequired = false);

/// <summary>A merge strategy that the repository allows.</summary>
/// <param name="Name">The name of the provider's API, such as <c>squash</c> or <c>rebase-merge</c>.</param>
/// <param name="Label">The label that the provider shows.</param>
public sealed record PullRequestMergeStrategy(string Name, string Label);

/// <summary>How GitLab squashes the commits of a merge request, as the project sets it.</summary>
public enum PullRequestSquashMode
{
    /// <summary>The project never squashes.</summary>
    Never = 0,

    /// <summary>The user decides at the merge.</summary>
    Optional = 1,

    /// <summary>The project always squashes.</summary>
    Always = 2,
}

/// <summary>The squash setting of a GitLab project.</summary>
/// <param name="Mode">Whether the project never, optionally or always squashes.</param>
/// <param name="Default">Whether the merge squashes when the user does not decide.</param>
public sealed record PullRequestSquashOption(PullRequestSquashMode Mode, bool Default);

/// <summary>The deletion of the source branch after a merge.</summary>
/// <param name="Available">Whether ProPR can delete the source branch; false for a pull request from a fork.</param>
/// <param name="Default">Whether the merge deletes the source branch when the user does not decide.</param>
/// <param name="Fixed">Whether the repository deletes merged branches itself, so the user cannot keep the branch.</param>
public sealed record PullRequestBranchDeletion(bool Available, bool Default, bool Fixed);

/// <summary>The merge options of the repository of a pull request.</summary>
/// <param name="Strategies">The strategies that the repository allows, under the names of the provider's API.</param>
/// <param name="DefaultStrategy">The strategy that the merge uses when the user does not choose one, or null.</param>
/// <param name="Squash">The squash setting of a GitLab project; null on the other providers, where a strategy squashes.</param>
/// <param name="DeleteSourceBranch">The deletion of the source branch.</param>
/// <param name="TakesMessage">Whether the provider takes a message for the merge commit.</param>
/// <param name="TransitionWorkItems">Whether the provider can complete the linked work items with the merge; Azure DevOps only.</param>
/// <param name="Note">A note on the options, such as the strategies that ProPR could not read, or null.</param>
public sealed record PullRequestMergeOptions(
    IReadOnlyList<PullRequestMergeStrategy> Strategies,
    string? DefaultStrategy,
    PullRequestSquashOption? Squash,
    PullRequestBranchDeletion DeleteSourceBranch,
    bool TakesMessage,
    bool TransitionWorkItems,
    string? Note = null);

/// <summary>
///     What the header of the PR view needs to offer votes and actions on a pull request, as a read with the connection of
///     the client returned it.
/// </summary>
/// <param name="State">Open, draft, merged or closed.</param>
/// <param name="Revision">The revision, in the shape of the overview, so its key compares with the key of the Changes tab.</param>
/// <param name="AuthorLogin">The login of the author as the provider names it, or null.</param>
/// <param name="Reviewers">The reviewers with their current votes.</param>
/// <param name="Mergeability">Whether the provider can merge the pull request now.</param>
/// <param name="Blockers">The reasons why the provider does not merge the pull request now.</param>
/// <param name="MergeOptions">The merge options of the repository.</param>
public sealed record PullRequestReadiness(
    CodeReviewState State,
    PullRequestViewRevision Revision,
    string? AuthorLogin,
    IReadOnlyList<PullRequestReadinessReviewer> Reviewers,
    PullRequestMergeability Mergeability,
    IReadOnlyList<PullRequestReadinessBlocker> Blockers,
    PullRequestMergeOptions MergeOptions)
{
    /// <summary>Whether the source branch lies in a fork, outside the repository of the pull request.</summary>
    public bool SourceIsFork { get; init; }

    /// <summary>
    ///     The name of the source branch without <c>refs/heads/</c>, as the read of the readiness returned it, or null when
    ///     the reader does not provide it. The GitHub writer deletes this branch after a merge.
    /// </summary>
    public string? SourceBranch { get; init; }

    /// <summary>
    ///     The GraphQL node id of a GitHub pull request, as the read of the readiness returned it, or null on the other
    ///     providers. The GitHub writer publishes a draft and converts a pull request to a draft with it.
    /// </summary>
    public string? NodeId { get; init; }

    /// <summary>Whether an Azure DevOps completion of the pull request is queued.</summary>
    public bool CompletionQueued { get; init; }

    /// <summary>Who set auto-complete on an Azure DevOps pull request, or null.</summary>
    public string? AutoCompleteSetBy { get; init; }

    /// <summary>The message of a failed Azure DevOps merge, or null.</summary>
    public string? MergeFailureMessage { get; init; }

    /// <summary>
    ///     Whether an approval of the author counts: the Azure DevOps option "Allow requestors to approve their own
    ///     changes" of the minimum reviewers policy, or the GitLab project setting that lets the author approve. Null when
    ///     the repository has no such setting or ProPR cannot read it.
    /// </summary>
    public bool? AuthorApprovalCounts { get; init; }

    /// <summary>
    ///     The combined state of every check of the head commit as GitHub or Forgejo reports it, in lower case, such as
    ///     <c>success</c>, <c>pending</c> or <c>failure</c>; null when the provider reports no checks or ProPR did not read
    ///     them. The state also covers checks that the branch does not require, so it does not block the merge by itself.
    ///     The checks that block the merge appear among the blockers.
    /// </summary>
    public string? ChecksState { get; init; }

    /// <summary>The vote of the reviewer with the login, compared without case, or null.</summary>
    /// <param name="login">The login, such as the account of a personal token.</param>
    public string? VoteOf(string? login) =>
        string.IsNullOrWhiteSpace(login)
            ? null
            : this.Reviewers.FirstOrDefault(reviewer => string.Equals(reviewer.Login.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase))?.Vote;

    /// <summary>Whether the login names the author of the pull request, compared without case.</summary>
    /// <param name="login">The login, such as the account of a personal token.</param>
    public bool IsAuthor(string? login) =>
        !string.IsNullOrWhiteSpace(login) && !string.IsNullOrWhiteSpace(this.AuthorLogin) &&
        string.Equals(this.AuthorLogin.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase);
}
