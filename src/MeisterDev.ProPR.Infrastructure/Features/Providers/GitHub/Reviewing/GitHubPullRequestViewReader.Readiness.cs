// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <remarks>
///     <para>
///         The readiness comes from the pull request and its reviews through REST, and from the merge state of the pull
///         request and the merge settings of the repository through GraphQL. The vote of a reviewer is the newest approval
///         or change request of the account; a dismissal withdraws it, and a comment leaves it unchanged. A requested
///         reviewer without a review has no vote.
///     </para>
///     <para>
///         GitHub reports the merge state as <c>mergeStateStatus</c>. A blocked pull request carries no reason, so ProPR
///         takes the reasons from the review decision and names a branch rule when the review decision does not explain the
///         block. The review decision also adds its blockers to a conflict, an outdated branch and a draft. The connection
///         usually cannot read which checks the branch requires, and the state of the checks of the head commit covers
///         every check, so ProPR reports that state as <see cref="PullRequestReadiness.ChecksState" /> and not as a
///         blocker. <c>UNSTABLE</c> means that GitHub can merge the pull request although a check that the branch does
///         not require has not passed.
///     </para>
/// </remarks>
internal sealed partial class GitHubPullRequestViewReader : IPullRequestReadinessReader
{
    private const string ReadinessQuery =
        "query ViewReadiness($owner: String!, $name: String!, $number: Int!) { repository(owner: $owner, name: $name) { databaseId mergeCommitAllowed squashMergeAllowed rebaseMergeAllowed deleteBranchOnMerge pullRequest(number: $number) { mergeable mergeStateStatus reviewDecision commits(last: 1) { nodes { commit { statusCheckRollup { state } } } } } } }";

    /// <inheritdoc />
    public async Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        var host = EnsureTarget(target);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(context, host, path, target.Number, ct).ConfigureAwait(false);
            var number = target.Number.ToString(CultureInfo.InvariantCulture);
            var reviews = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.GetRestPageAsync<ReviewResponse>(
                        context, host, $"{path.RestPath}/pulls/{number}/reviews", "reviews", page, pageSize, pageCt),
                    review => review.Id.ToString(CultureInfo.InvariantCulture),
                    $"GitHub's reviews of pull request {number}",
                    ct,
                    maxPages: PullRequestViewPaging.MaxPages)
                .ConfigureAwait(false);
            var data = await this.PostGraphQlAsync<ReadinessData>(
                    context, host, ReadinessQuery, new { owner = path.Owner, name = path.Name, number = target.Number }, ct)
                .ConfigureAwait(false);
            ThrowIfAnotherRepository(path, data.Repository?.DatabaseId);
            var repository = data.Repository
                             ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "GitHub does not know the repository.");

            var state = MapState(pullRequest);
            var blockers = new List<PullRequestReadinessBlocker>();
            var mergeability = state is CodeReviewState.Open or CodeReviewState.Draft
                ? Mergeability(repository.PullRequest, blockers)
                : PullRequestMergeability.Unknown;
            var sourceIsFork = pullRequest.Head?.Repo?.Id is not { } head || pullRequest.Base?.Repo?.Id is not { } baseId
                ? pullRequest.Head?.Repo is null
                : head != baseId;
            return new PullRequestReadiness(
                state,
                new PullRequestViewRevision(pullRequest.Head?.Sha, pullRequest.Base?.Sha),
                NormalizeLogin(pullRequest.User?.Login),
                ReadinessReviewers(reviews, pullRequest.RequestedReviewers),
                mergeability,
                blockers,
                MergeOptions(repository, sourceIsFork))
            {
                SourceIsFork = sourceIsFork,
                SourceBranch = pullRequest.Head?.Ref is { Length: > 0 } sourceBranch ? sourceBranch : null,
                NodeId = pullRequest.NodeId is { Length: > 0 } nodeId ? nodeId : null,
                ChecksState = repository.PullRequest?.Commits?.Nodes?.LastOrDefault()?.Commit?.StatusCheckRollup?.State?.Trim().ToLowerInvariant() is
                    { Length: > 0 } checks
                    ? checks
                    : null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the readiness of the pull request.");
        }
    }

    // The reviewers in the order of their first review, then the requested reviewers without a review.
    private static List<PullRequestReadinessReviewer> ReadinessReviewers(IReadOnlyList<ReviewResponse> reviews, IReadOnlyList<UserResponse>? requested)
    {
        var votes = new Dictionary<string, (string Login, string? Vote)>(StringComparer.OrdinalIgnoreCase);
        foreach (var review in reviews.OrderBy(review => review.SubmittedAt ?? DateTimeOffset.MaxValue).ThenBy(review => review.Id))
        {
            var login = NormalizeLogin(review.User?.Login);
            var reviewState = review.State?.Trim().ToUpperInvariant();
            if (login is null || reviewState == "PENDING")
            {
                continue;
            }

            votes.TryGetValue(login, out var known);
            votes[login] = (login, reviewState switch
            {
                "APPROVED" => PullRequestVotes.Approve,
                "CHANGES_REQUESTED" => PullRequestVotes.RequestChanges,
                "DISMISSED" => null,
                _ => known.Vote,
            });
        }

        foreach (var user in requested ?? [])
        {
            if (NormalizeLogin(user.Login) is { } login && !votes.ContainsKey(login))
            {
                votes[login] = (login, null);
            }
        }

        return votes.Values.Select(entry => new PullRequestReadinessReviewer(entry.Login, null, entry.Vote)).ToList();
    }

    private static PullRequestMergeability Mergeability(ReadinessPullRequest? pullRequest, List<PullRequestReadinessBlocker> blockers)
    {
        var mergeState = pullRequest?.MergeStateStatus?.Trim().ToUpperInvariant();
        PullRequestMergeability mergeability;
        if (string.Equals(pullRequest?.Mergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase) || mergeState == "DIRTY")
        {
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Conflicts, "The branch has conflicts with the target branch."));
            mergeability = PullRequestMergeability.Conflicts;
        }
        else
        {
            switch (mergeState)
            {
                case "CLEAN" or "HAS_HOOKS" or "UNSTABLE":
                    return PullRequestMergeability.Mergeable;
                case "BEHIND":
                    blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Behind, "The branch is behind the target branch."));
                    break;
                case "DRAFT":
                    blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The pull request is a draft."));
                    break;
                case "BLOCKED":
                    break;
                default:
                    return PullRequestMergeability.Checking;
            }

            mergeability = PullRequestMergeability.Blocked;
        }

        // GitHub reports the review decision apart from the merge state, so the missing approvals and the requested changes
        // stand next to a conflict, an outdated branch or a draft, and resolving one does not reveal the other.
        AddReviewBlockers(pullRequest!, blockers);
        if (mergeState == "BLOCKED" && blockers.Count == 0)
        {
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Policy, "A branch rule blocks the merge"));
        }

        return mergeability;
    }

    private static void AddReviewBlockers(ReadinessPullRequest pullRequest, List<PullRequestReadinessBlocker> blockers)
    {
        switch (pullRequest.ReviewDecision?.Trim().ToUpperInvariant())
        {
            case "REVIEW_REQUIRED":
                blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "Required approvals are missing"));
                break;
            case "CHANGES_REQUESTED":
                blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.ChangesRequested, "A reviewer requested changes"));
                break;
        }
    }

    // The merge methods of the API with the labels of the merge button of GitHub, in the order of that button.
    private static PullRequestMergeOptions MergeOptions(ReadinessRepository repository, bool sourceIsFork)
    {
        var strategies = new List<PullRequestMergeStrategy>();
        if (repository.MergeCommitAllowed == true)
        {
            strategies.Add(new PullRequestMergeStrategy("merge", "Create a merge commit"));
        }

        if (repository.SquashMergeAllowed == true)
        {
            strategies.Add(new PullRequestMergeStrategy("squash", "Squash and merge"));
        }

        if (repository.RebaseMergeAllowed == true)
        {
            strategies.Add(new PullRequestMergeStrategy("rebase", "Rebase and merge"));
        }

        var deletes = repository.DeleteBranchOnMerge == true;
        return new PullRequestMergeOptions(
            strategies,
            strategies.FirstOrDefault()?.Name,
            null,
            new PullRequestBranchDeletion(!sourceIsFork, !sourceIsFork && deletes, !sourceIsFork && deletes),
            TakesMessage: true,
            TransitionWorkItems: false,
            strategies.Count == 0 ? "ProPR could not read the merge methods of the repository." : null);
    }

    private sealed record ReadinessData(
        [property: JsonPropertyName("repository")]
        ReadinessRepository? Repository);

    private sealed record ReadinessRepository(
        [property: JsonPropertyName("databaseId")]
        long? DatabaseId,
        [property: JsonPropertyName("mergeCommitAllowed")]
        bool? MergeCommitAllowed,
        [property: JsonPropertyName("squashMergeAllowed")]
        bool? SquashMergeAllowed,
        [property: JsonPropertyName("rebaseMergeAllowed")]
        bool? RebaseMergeAllowed,
        [property: JsonPropertyName("deleteBranchOnMerge")]
        bool? DeleteBranchOnMerge,
        [property: JsonPropertyName("pullRequest")]
        ReadinessPullRequest? PullRequest);

    private sealed record ReadinessPullRequest(
        [property: JsonPropertyName("mergeable")]
        string? Mergeable,
        [property: JsonPropertyName("mergeStateStatus")]
        string? MergeStateStatus,
        [property: JsonPropertyName("reviewDecision")]
        string? ReviewDecision,
        [property: JsonPropertyName("commits")]
        ReadinessCommitConnection? Commits);

    private sealed record ReadinessCommitConnection([property: JsonPropertyName("nodes")] IReadOnlyList<ReadinessCommitNode>? Nodes);

    private sealed record ReadinessCommitNode([property: JsonPropertyName("commit")] ReadinessCommit? Commit);

    private sealed record ReadinessCommit(
        [property: JsonPropertyName("statusCheckRollup")]
        ReadinessStatusRollup? StatusCheckRollup);

    private sealed record ReadinessStatusRollup([property: JsonPropertyName("state")] string? State);
}
