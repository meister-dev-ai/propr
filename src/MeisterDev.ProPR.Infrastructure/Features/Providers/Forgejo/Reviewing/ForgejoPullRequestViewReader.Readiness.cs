// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <remarks>
///     <para>
///         The readiness comes from the pull request, its reviews, the merge settings of the repository and the target
///         branch, all read with the connection. The vote of a reviewer is the newest approval or change request of the
///         account; a dismissal withdraws it, and a comment leaves it unchanged. A requested reviewer without a review has
///         no vote.
///     </para>
///     <para>
///         Forgejo reports <c>mergeable</c> false for conflicts, while it still checks the pull request, and for a draft.
///         The API of Forgejo 17 has no field that tells a conflict from a running check, so ProPR names both in one
///         blocker and claims no conflict. The value does not include the protection of the target branch. ProPR therefore
///         derives the missing approvals from <c>required_approvals</c> of the branch and the approvals that Forgejo marks
///         as official, and the checks from the latest status of each context that <c>status_check_contexts</c> requires;
///         see <see cref="ForgejoRequiredStatusChecks" />. ProPR collects every blocker, so a pull request that Forgejo
///         cannot merge also shows the missing approvals and checks.
///     </para>
/// </remarks>
internal sealed partial class ForgejoPullRequestViewReader : IPullRequestReadinessReader
{
    // The merge styles of the API with the labels of the merge button of Forgejo, in the order of that button.
    private static readonly IReadOnlyList<(string Style, string Label, Func<RepositorySettingsResponse, bool> Allowed)> MergeStyles =
    [
        ("merge", "Create merge commit", settings => settings.AllowMergeCommits),
        ("rebase", "Rebase then fast-forward", settings => settings.AllowRebase),
        ("rebase-merge", "Rebase then create merge commit", settings => settings.AllowRebaseExplicit),
        ("squash", "Create squash commit", settings => settings.AllowSquashMerge),
        ("fast-forward-only", "Fast-forward only", settings => settings.AllowFastForwardOnlyMerge),
    ];

    /// <inheritdoc />
    public async Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);
            var reviews = await this.ReadReviewsAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);
            var settings = await this.ReadAsync<RepositorySettingsResponse>(connection, host, $"/repos/{repositoryPath}", "the repository", ct)
                .ConfigureAwait(false);
            var state = MapState(pullRequest);
            var (reviewers, officialApprovals) = Reviewers(reviews, pullRequest.RequestedReviewers);
            var blockers = new List<PullRequestReadinessBlocker>();
            var mergeability = PullRequestMergeability.Unknown;
            string? checksState = null;
            if (state is CodeReviewState.Open or CodeReviewState.Draft)
            {
                var branch = await this.ReadBranchAsync(connection, host, repositoryPath, pullRequest.Base?.Ref, ct).ConfigureAwait(false);
                IReadOnlyDictionary<string, string>? statuses = null;
                if (branch?.EnableStatusCheck == true && pullRequest.Head?.Sha is { Length: > 0 } head)
                {
                    statuses = await this.ReadLatestStatusesAsync(connection, host, repositoryPath, head, ct).ConfigureAwait(false);
                    checksState = ForgejoRequiredStatusChecks.CombinedState(statuses);
                }

                mergeability = Mergeability(pullRequest, state, officialApprovals, branch, statuses, blockers);
            }

            var sourceIsFork = pullRequest.Head?.RepoId is > 0 && pullRequest.Base?.RepoId is > 0 && pullRequest.Head.RepoId != pullRequest.Base.RepoId;
            return new PullRequestReadiness(
                state,
                Revision(pullRequest),
                string.IsNullOrWhiteSpace(pullRequest.User?.Login) ? null : pullRequest.User.Login.Trim(),
                reviewers,
                mergeability,
                blockers,
                MergeOptions(settings, sourceIsFork))
            {
                SourceIsFork = sourceIsFork,
                ChecksState = checksState,
            };
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    // The reviewers in the order of their first submitted review, then the requested reviewers without a review, with the
    // newest approval or change request of each account, and the number of accounts whose vote is an official approval.
    // The reviews count in the order of their submission, as in the index reader: a pending review that its author submits
    // later keeps its lower identifier. Pending reviews are drafts, and REQUEST_REVIEW entries record review requests,
    // which the requested reviewers of the pull request list; neither is a vote.
    private static (List<PullRequestReadinessReviewer> Reviewers, int OfficialApprovals) Reviewers(
        IReadOnlyList<ReviewResponse> reviews,
        IReadOnlyList<UserResponse>? requested)
    {
        var votes = new Dictionary<string, (string Login, string? Name, string? Vote, bool Official)>(StringComparer.OrdinalIgnoreCase);
        var submitted = reviews
            .Where(review => review.State?.Trim().ToUpperInvariant() is not ("PENDING" or "REQUEST_REVIEW"))
            .OrderBy(review => review.SubmittedAt)
            .ThenBy(review => review.Id);
        foreach (var review in submitted)
        {
            var login = review.User?.Login?.Trim();
            if (string.IsNullOrEmpty(login))
            {
                continue;
            }

            var name = ReviewOverviewPresentation.AuthorName(review.User?.FullName, login);
            votes.TryGetValue(login, out var known);
            votes[login] = review.Dismissed
                ? (login, name, null, false)
                : review.State?.Trim().ToUpperInvariant() switch
                {
                    "APPROVED" => (login, name, PullRequestVotes.Approve, review.Official),
                    "REQUEST_CHANGES" => (login, name, PullRequestVotes.RequestChanges, review.Official),
                    _ => (login, name, known.Vote, known.Official),
                };
        }

        foreach (var user in requested ?? [])
        {
            var login = user.Login?.Trim();
            if (!string.IsNullOrEmpty(login) && !votes.ContainsKey(login))
            {
                votes[login] = (login, ReviewOverviewPresentation.AuthorName(user.FullName, login), null, false);
            }
        }

        var reviewers = votes.Values.Select(entry => new PullRequestReadinessReviewer(entry.Login, entry.Name, entry.Vote)).ToList();
        return (reviewers, votes.Values.Count(entry => entry.Vote == PullRequestVotes.Approve && entry.Official));
    }

    private static PullRequestMergeability Mergeability(
        PullRequestResponse pullRequest,
        CodeReviewState state,
        int officialApprovals,
        ProtectedBranchResponse? branch,
        IReadOnlyDictionary<string, string>? statuses,
        List<PullRequestReadinessBlocker> blockers)
    {
        if (state == CodeReviewState.Draft)
        {
            // Forgejo reports a draft as not mergeable, so the draft explains the value.
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The pull request is a draft."));
        }
        else if (!pullRequest.Mergeable)
        {
            blockers.Add(
                new PullRequestReadinessBlocker(
                    PullRequestBlockerKinds.Other,
                    "Forgejo cannot merge the pull request yet: the branches conflict, or Forgejo has not finished checking them."));
        }

        if (branch?.RequiredApprovals is > 0 and var required && officialApprovals < required)
        {
            blockers.Add(
                new PullRequestReadinessBlocker(
                    PullRequestBlockerKinds.Approvals,
                    $"{officialApprovals.ToString(CultureInfo.InvariantCulture)} of {required.ToString(CultureInfo.InvariantCulture)} required approvals"));
        }

        if (statuses is not null)
        {
            blockers.AddRange(ForgejoRequiredStatusChecks.Blockers(branch!.StatusCheckContexts, statuses));
        }

        return blockers.Count == 0 ? PullRequestMergeability.Mergeable : PullRequestMergeability.Blocked;
    }

    // The latest state of each context of the head commit. The list of Forgejo holds every status, also the earlier ones
    // of a context, so the status with the highest identifier of each context counts.
    private async Task<IReadOnlyDictionary<string, string>> ReadLatestStatusesAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        string head,
        CancellationToken ct)
    {
        var statuses = await ProviderRestPager.LoadAllAsync(
                (page, pageSize, pageCt) => this.ReadPageAsync<CommitStatusResponse>(
                    connection, host, $"/repos/{repositoryPath}/commits/{Uri.EscapeDataString(head)}/statuses", page, pageSize,
                    "the statuses of the head commit", pageCt),
                status => status.Id.ToString(CultureInfo.InvariantCulture),
                "Forgejo's statuses of the head commit",
                ct,
                PageSize,
                PullRequestViewPaging.MaxPages,
                requireComplete: true)
            .ConfigureAwait(false);
        return statuses
            .Where(status => !string.IsNullOrWhiteSpace(status.Context))
            .GroupBy(status => status.Context!.Trim(), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.MaxBy(status => status.Id)!.Status?.Trim().ToLowerInvariant() is { Length: > 0 } state ? state : "pending",
                StringComparer.Ordinal);
    }

    private static PullRequestMergeOptions MergeOptions(RepositorySettingsResponse settings, bool sourceIsFork)
    {
        var strategies = MergeStyles
            .Where(style => style.Allowed(settings))
            .Select(style => new PullRequestMergeStrategy(style.Style, style.Label))
            .ToList();
        var configured = settings.DefaultMergeStyle?.Trim();
        var defaultStrategy = strategies.FirstOrDefault(strategy => string.Equals(strategy.Name, configured, StringComparison.OrdinalIgnoreCase))?.Name
                              ?? strategies.FirstOrDefault()?.Name;
        return new PullRequestMergeOptions(
            strategies,
            defaultStrategy,
            null,
            new PullRequestBranchDeletion(!sourceIsFork, !sourceIsFork && settings.DefaultDeleteBranchAfterMerge, false),
            TakesMessage: true,
            TransitionWorkItems: false);
    }

    private async Task<IReadOnlyList<ReviewResponse>> ReadReviewsAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        PullRequestViewTarget target,
        CancellationToken ct) =>
        await ProviderRestPager.LoadAllAsync(
                (page, pageSize, pageCt) => this.ReadPageAsync<ReviewResponse>(
                    connection, host, $"{PullRequestPath(repositoryPath, target)}/reviews", page, pageSize, "the reviews of the pull request", pageCt),
                review => review.Id.ToString(CultureInfo.InvariantCulture),
                $"Forgejo's review listing for pull request {target.Number.ToString(CultureInfo.InvariantCulture)}",
                ct,
                PageSize,
                PullRequestViewPaging.MaxPages,
                requireComplete: true)
            .ConfigureAwait(false);

    // The target branch with its protection. A branch that no longer exists has no protection to report.
    private async Task<ProtectedBranchResponse?> ReadBranchAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        string? branch,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        var escaped = string.Join('/', branch.Trim().Split('/').Select(Uri.EscapeDataString));
        try
        {
            return await this.ReadAsync<ProtectedBranchResponse>(connection, host, $"/repos/{repositoryPath}/branches/{escaped}", "the target branch", ct)
                .ConfigureAwait(false);
        }
        catch (PullRequestViewReadException ex) when (ex.Failure == PullRequestViewReadFailure.NotFound)
        {
            return null;
        }
    }

    /// <summary>The merge settings of a repository.</summary>
    private sealed record RepositorySettingsResponse(
        [property: JsonPropertyName("allow_merge_commits")]
        bool AllowMergeCommits,
        [property: JsonPropertyName("allow_rebase")]
        bool AllowRebase,
        [property: JsonPropertyName("allow_rebase_explicit")]
        bool AllowRebaseExplicit,
        [property: JsonPropertyName("allow_squash_merge")]
        bool AllowSquashMerge,
        [property: JsonPropertyName("allow_fast_forward_only_merge")]
        bool AllowFastForwardOnlyMerge,
        [property: JsonPropertyName("default_merge_style")]
        string? DefaultMergeStyle,
        [property: JsonPropertyName("default_delete_branch_after_merge")]
        bool DefaultDeleteBranchAfterMerge);

    /// <summary>A branch with the settings of its protection that the readiness needs.</summary>
    private sealed record ProtectedBranchResponse(
        [property: JsonPropertyName("protected")]
        bool Protected,
        [property: JsonPropertyName("required_approvals")]
        int RequiredApprovals,
        [property: JsonPropertyName("enable_status_check")]
        bool EnableStatusCheck,
        [property: JsonPropertyName("status_check_contexts")]
        IReadOnlyList<string>? StatusCheckContexts = null);

    /// <summary>A status of a commit.</summary>
    private sealed record CommitStatusResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("context")]
        string? Context,
        [property: JsonPropertyName("status")] string? Status);
}
