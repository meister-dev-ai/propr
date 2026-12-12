// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The vote of one reviewer on a pull request, in the vocabulary that every provider maps to.</summary>
public enum PullRequestVote
{
    /// <summary>The reviewer is assigned or commented, and has not voted.</summary>
    None = 0,

    /// <summary>The reviewer approved the pull request.</summary>
    Approved = 1,

    /// <summary>The reviewer approved the pull request with suggestions (Azure DevOps vote 5).</summary>
    ApprovedWithSuggestions = 2,

    /// <summary>The reviewer waits for the author (Azure DevOps vote -5).</summary>
    WaitingForAuthor = 3,

    /// <summary>The reviewer requested changes (GitHub, GitLab, Forgejo) or rejected the pull request (Azure DevOps vote -10).</summary>
    ChangesRequested = 4,
}

/// <summary>The combined state of the builds and checks that run for the head of a pull request.</summary>
public enum PullRequestBuildStatus
{
    /// <summary>No build or check reports a state for the head.</summary>
    None = 0,

    /// <summary>At least one build or check is queued or running, and none has failed.</summary>
    Pending = 1,

    /// <summary>Every build and check that reports a state succeeded.</summary>
    Succeeded = 2,

    /// <summary>At least one build or check failed, errored or was cancelled.</summary>
    Failed = 3,
}

/// <summary>A person as the provider names them: the stable login and the name shown in the UI.</summary>
/// <param name="Login">The login, user name or unique name at the provider.</param>
/// <param name="DisplayName">The name the provider shows for the person.</param>
public sealed record PullRequestIndexPerson(string Login, string DisplayName);

/// <summary>A reviewer of a pull request with the reviewer's latest vote.</summary>
/// <param name="Person">The reviewer.</param>
/// <param name="Vote">The latest vote of the reviewer.</param>
/// <param name="IsRequired">Whether the provider marks the reviewer as required.</param>
public sealed record PullRequestIndexReviewer(PullRequestIndexPerson Person, PullRequestVote Vote, bool IsRequired);

/// <summary>One pull request as a provider lists it.</summary>
/// <param name="Number">The number of the pull request, as shown in its URL.</param>
/// <param name="ExternalId">The provider identifier of the pull request.</param>
/// <param name="Title">The title.</param>
/// <param name="State">Open, draft, merged or closed.</param>
/// <param name="Author">The author, when the provider names one.</param>
/// <param name="CreatedAt">When the pull request was opened.</param>
/// <param name="UpdatedAt">When the provider last recorded a change of the pull request.</param>
/// <param name="ClosedAt">When the pull request was merged or closed, if it was.</param>
/// <param name="SourceBranch">The source branch without the refs/heads/ prefix.</param>
/// <param name="TargetBranch">The target branch without the refs/heads/ prefix.</param>
/// <param name="HeadSha">The commit at the head of the source branch.</param>
/// <param name="ProviderRevisionId">A provider revision identifier, such as the Azure DevOps iteration, if the list carries one.</param>
/// <param name="WebUrl">The address of the pull request in the browser.</param>
/// <param name="Reviewers">
///     The reviewers with their votes when the list carries them (Azure DevOps). Null when the votes need a request per
///     pull request; <see cref="IPullRequestIndexProvider.GetDetailsAsync" /> returns them then.
/// </param>
public sealed record PullRequestIndexItem(
    int Number,
    string ExternalId,
    string Title,
    CodeReviewState State,
    PullRequestIndexPerson? Author,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    string? SourceBranch,
    string? TargetBranch,
    string? HeadSha,
    string? ProviderRevisionId,
    string? WebUrl,
    IReadOnlyList<PullRequestIndexReviewer>? Reviewers);

/// <summary>The query for one page of the pull requests of a repository, newest change first.</summary>
/// <param name="UpdatedSince">
///     The oldest update time of interest. The provider returns pull requests changed at or after this time, in every
///     state, and may return older ones on the last page. Ignored when <paramref name="OpenOnly" /> is set.
/// </param>
/// <param name="Continuation">The continuation of the previous page, or null for the first page.</param>
/// <param name="OpenOnly">
///     Whether to list only open and draft pull requests, all of them regardless of their update time. The first
///     refresh of a repository reads the open pull requests this way, because an open pull request that nobody changed
///     for a long time would otherwise sort behind every recently closed one.
/// </param>
public sealed record PullRequestIndexQuery(DateTimeOffset UpdatedSince, string? Continuation, bool OpenOnly = false);

/// <summary>One page of the pull requests of a repository.</summary>
/// <param name="Items">The pull requests of the page, newest change first.</param>
/// <param name="Continuation">
///     The continuation of the next page, or null when the provider has no more pull requests changed at or after
///     <see cref="PullRequestIndexQuery.UpdatedSince" />.
/// </param>
public sealed record PullRequestIndexPage(IReadOnlyList<PullRequestIndexItem> Items, string? Continuation);

/// <summary>The details of a pull request that a provider returns only for one pull request at a time.</summary>
/// <param name="BuildStatus">The combined state of the builds and checks of the head.</param>
/// <param name="Reviewers">The reviewers with their latest votes.</param>
public sealed record PullRequestIndexDetails(PullRequestBuildStatus BuildStatus, IReadOnlyList<PullRequestIndexReviewer> Reviewers);
