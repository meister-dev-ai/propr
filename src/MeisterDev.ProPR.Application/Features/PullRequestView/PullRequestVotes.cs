// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The votes of the PR view, a vocabulary over the votes of the four providers.</summary>
/// <remarks>
///     No provider has every vote. <see cref="PullRequestVoteCatalog" /> names the votes that ProPR offers on each provider.
///     A reviewer's vote in a readiness read is one of these names except <see cref="Reset" />, or null without a vote.
/// </remarks>
public static class PullRequestVotes
{
    /// <summary>The reviewer approves the pull request.</summary>
    public const string Approve = "approve";

    /// <summary>The reviewer approves the pull request with suggestions; Azure DevOps vote 5.</summary>
    public const string ApproveWithSuggestions = "approveWithSuggestions";

    /// <summary>The reviewer waits for the author; Azure DevOps vote -5.</summary>
    public const string WaitForAuthor = "waitForAuthor";

    /// <summary>The reviewer requests changes; GitHub, GitLab and Forgejo.</summary>
    public const string RequestChanges = "requestChanges";

    /// <summary>The reviewer rejects the pull request; Azure DevOps vote -10.</summary>
    public const string Reject = "reject";

    /// <summary>The reviewer withdraws the own vote.</summary>
    public const string Reset = "reset";

    /// <summary>Every vote name.</summary>
    public static IReadOnlyList<string> All { get; } = [Approve, ApproveWithSuggestions, WaitForAuthor, RequestChanges, Reject, Reset];

    /// <summary>Returns the vote name in its canonical spelling, or null for an unknown name.</summary>
    /// <param name="vote">The name that the caller sent, compared without case.</param>
    public static string? Canonical(string? vote) =>
        string.IsNullOrWhiteSpace(vote) ? null : All.FirstOrDefault(name => string.Equals(name, vote.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     Whether a vote carries the head commit that the user saw. ProPR refuses such a vote after a push, so an approval
    ///     never covers commits that arrived after the user looked at the changes. A reset withdraws a vote and does not
    ///     depend on the code, so it carries no head commit.
    /// </summary>
    /// <param name="vote">A canonical vote name.</param>
    public static bool CarriesHead(string vote) => vote != Reset;
}
