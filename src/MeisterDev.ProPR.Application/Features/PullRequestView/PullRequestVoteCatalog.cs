// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>A vote that ProPR offers on a provider.</summary>
/// <param name="Name">The vote, a name of <see cref="PullRequestVotes" />.</param>
/// <param name="Label">The label that the provider uses for the vote.</param>
/// <param name="RequiresText">Whether the provider requires a text with the vote.</param>
public sealed record PullRequestVoteOffer(string Name, string Label, bool RequiresText = false);

/// <summary>The votes that ProPR offers on each provider, and the rules under which a user can cast them.</summary>
/// <remarks>
///     <para>
///         ProPR offers only the votes that the provider has: on Azure DevOps the five vote values with the reset, on
///         GitLab the approval and the change request with their withdrawal, and on GitHub and Forgejo the approval and
///         the change request without a reset. GitHub could withdraw a vote only through a dismissal, which needs a
///         message and, on a protected branch, an administrator; Forgejo only by deleting the review, which also deletes
///         its comments on lines. Both change more than the vote, so ProPR offers no reset there.
///     </para>
///     <para>
///         A merged or closed pull request takes no votes, and Azure DevOps disables voting on a draft. A reset needs a
///         vote of the caller. GitHub and Forgejo refuse every vote of the author; GitLab refuses the approval of the author
///         when the project prevents it; Azure DevOps accepts the votes of the author, and the minimum reviewers policy
///         decides whether they count.
///     </para>
/// </remarks>
public static class PullRequestVoteCatalog
{
    // The offers are keyed by the provider enum, so the Application assembly holds no member named after a provider.
    private static readonly IReadOnlyDictionary<ScmProvider, IReadOnlyList<PullRequestVoteOffer>> OffersByProvider =
        new Dictionary<ScmProvider, IReadOnlyList<PullRequestVoteOffer>>
        {
            [ScmProvider.AzureDevOps] =
            [
                new(PullRequestVotes.Approve, "Approve"),
                new(PullRequestVotes.ApproveWithSuggestions, "Approve with suggestions"),
                new(PullRequestVotes.WaitForAuthor, "Wait for author"),
                new(PullRequestVotes.Reject, "Reject"),
                new(PullRequestVotes.Reset, "Reset feedback"),
            ],
            [ScmProvider.GitHub] =
            [
                new(PullRequestVotes.Approve, "Approve"),
                new(PullRequestVotes.RequestChanges, "Request changes", RequiresText: true),
            ],
            [ScmProvider.GitLab] =
            [
                new(PullRequestVotes.Approve, "Approve"),
                new(PullRequestVotes.RequestChanges, "Request changes"),
                new(PullRequestVotes.Reset, "Revoke approval"),
            ],
            [ScmProvider.Forgejo] =
            [
                new(PullRequestVotes.Approve, "Approve"),
                new(PullRequestVotes.RequestChanges, "Request changes", RequiresText: true),
            ],
        };

    /// <summary>The votes that ProPR offers on the provider, in the order of the vote menu.</summary>
    /// <param name="provider">The provider family.</param>
    public static IReadOnlyList<PullRequestVoteOffer> Offers(ScmProvider provider) =>
        OffersByProvider.TryGetValue(provider, out var offers) ? offers : [];

    /// <summary>The vote that ProPR offers on the provider under the name, or null when the provider has no such vote.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="vote">A canonical vote name.</param>
    public static PullRequestVoteOffer? Find(ScmProvider provider, string vote) =>
        Offers(provider).FirstOrDefault(offer => offer.Name == vote);

    /// <summary>The votes of the provider with their availability for a caller who passed the write access.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="readiness">The readiness of the pull request.</param>
    /// <param name="currentVote">The current vote of the caller's account, or null.</param>
    /// <param name="isAuthor">Whether the caller's account wrote the pull request.</param>
    public static IReadOnlyList<PullRequestVoteEntry> Entries(ScmProvider provider, PullRequestReadiness readiness, string? currentVote, bool isAuthor)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        return Offers(provider)
            .Select(offer => Entry(provider, readiness, currentVote, isAuthor, offer))
            .ToList();
    }

    /// <summary>The votes of the provider, each unavailable for the same reason.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="code">The code of the refusal.</param>
    /// <param name="message">The message of the refusal.</param>
    public static IReadOnlyList<PullRequestVoteEntry> Unavailable(ScmProvider provider, string code, string message) =>
        Offers(provider).Select(offer => new PullRequestVoteEntry(offer.Name, offer.Label, false, code, message, offer.RequiresText)).ToList();

    /// <summary>Why the caller cannot cast the vote, or null when the rules of the provider admit it.</summary>
    /// <param name="provider">The provider family.</param>
    /// <param name="readiness">The readiness of the pull request.</param>
    /// <param name="vote">A vote that <see cref="Offers" /> lists for the provider.</param>
    /// <param name="currentVote">The current vote of the caller's account, or null.</param>
    /// <param name="isAuthor">Whether the caller's account wrote the pull request.</param>
    public static PullRequestWriteRefusal? Refusal(
        ScmProvider provider,
        PullRequestReadiness readiness,
        string vote,
        string? currentVote,
        bool isAuthor)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        switch (readiness.State)
        {
            case CodeReviewState.Merged:
                return new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, "The pull request is merged, so it takes no votes.");
            case CodeReviewState.Closed:
                return new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, "The pull request is closed, so it takes no votes.");
            case CodeReviewState.Draft when provider == ScmProvider.AzureDevOps:
                return new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, "Azure DevOps disables voting while the pull request is a draft.");
        }

        if (vote == PullRequestVotes.Reset)
        {
            return currentVote is null
                ? new PullRequestWriteRefusal(PullRequestActionRefusals.StateChanged, "You have not voted on this pull request, so there is no vote to reset.")
                : null;
        }

        if (!isAuthor)
        {
            return null;
        }

        return provider switch
        {
            ScmProvider.GitHub => new PullRequestWriteRefusal(
                PullRequestActionRefusals.OwnPullRequest, "GitHub does not let authors review their own pull requests."),
            ScmProvider.Forgejo => new PullRequestWriteRefusal(
                PullRequestActionRefusals.OwnPullRequest, "Forgejo does not let authors approve or reject their own pull requests."),
            ScmProvider.GitLab when vote == PullRequestVotes.Approve && readiness.AuthorApprovalCounts == false => new PullRequestWriteRefusal(
                PullRequestActionRefusals.OwnPullRequest, "This GitLab project does not let authors approve their own merge requests."),
            _ => null,
        };
    }

    private static PullRequestVoteEntry Entry(
        ScmProvider provider,
        PullRequestReadiness readiness,
        string? currentVote,
        bool isAuthor,
        PullRequestVoteOffer offer)
    {
        var label = provider == ScmProvider.GitLab && offer.Name == PullRequestVotes.Reset && currentVote == PullRequestVotes.RequestChanges
            ? "Remove change request"
            : offer.Label;
        if (Refusal(provider, readiness, offer.Name, currentVote, isAuthor) is { } refusal)
        {
            return new PullRequestVoteEntry(offer.Name, label, false, refusal.Code, refusal.Message, offer.RequiresText);
        }

        // Azure DevOps accepts an approval of the author, and the minimum reviewers policy may leave it uncounted.
        var note = provider == ScmProvider.AzureDevOps && isAuthor && readiness.AuthorApprovalCounts == false &&
                   offer.Name is PullRequestVotes.Approve or PullRequestVotes.ApproveWithSuggestions
            ? "Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes."
            : null;
        return new PullRequestVoteEntry(offer.Name, label, true, null, note, offer.RequiresText);
    }
}
