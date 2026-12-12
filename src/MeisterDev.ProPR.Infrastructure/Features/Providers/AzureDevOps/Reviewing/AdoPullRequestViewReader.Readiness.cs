// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Newtonsoft.Json.Linq;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <remarks>
///     <para>
///         The readiness comes from the pull request with its reviewers and their votes, the newest iteration, and the
///         evaluations of the branch policies, all read with the connection. A blocking policy that is not approved blocks
///         the completion and appears as a blocker under its name.
///     </para>
///     <para>
///         The minimum reviewers policy decides with its setting <c>creatorVoteCounts</c> whether the vote of the author
///         counts. A merge strategy policy limits the merge types with its settings <c>allowNoFastForward</c>,
///         <c>allowSquash</c>, <c>allowRebase</c> and <c>allowRebaseMerge</c>, or with the older <c>useSquashMerge</c>.
///         When several of these policies apply, a merge type is allowed when every policy allows it. Without such a policy
///         every merge type is allowed.
///     </para>
/// </remarks>
internal sealed partial class AdoPullRequestViewReader : IPullRequestReadinessReader
{
    private const int PolicyPageSize = 100;
    private const int MaxPolicyPages = 10;

    private static readonly Guid MinimumReviewersPolicyTypeId = new("fa4e907d-c16b-4a4c-9dfa-4906e5d171dd");
    private static readonly Guid RequiredReviewersPolicyTypeId = new("fd2167ab-b0be-447a-8ec8-39368250530e");
    private static readonly Guid BuildPolicyTypeId = new("0609b952-1397-4640-95ec-e00a01b2c241");
    private static readonly Guid StatusPolicyTypeId = new("cbdc66da-9728-4af8-aada-9a5a32e4a226");
    private static readonly Guid CommentRequirementsPolicyTypeId = new("c6a1889d-b943-4856-b76f-9e46bb6b0df2");
    private static readonly Guid MergeStrategyPolicyTypeId = new("fa4e907d-c16b-4a4c-9dfa-4916e5d171ab");

    // The merge types of the API with the labels of the completion dialog of Azure DevOps, with the settings of the merge
    // strategy policy that allow them.
    private static readonly IReadOnlyList<(GitPullRequestMergeStrategy Strategy, string Name, string Label, string Setting)> MergeTypes =
    [
        (GitPullRequestMergeStrategy.NoFastForward, "noFastForward", "Merge (no fast forward)", "allowNoFastForward"),
        (GitPullRequestMergeStrategy.Squash, "squash", "Squash commit", "allowSquash"),
        (GitPullRequestMergeStrategy.Rebase, "rebase", "Rebase and fast-forward", "allowRebase"),
        (GitPullRequestMergeStrategy.RebaseMerge, "rebaseMerge", "Semi-linear merge", "allowRebaseMerge"),
    ];

    /// <inheritdoc />
    public async Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        EnsureTarget(target);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var pullRequest = await gitClient.GetPullRequestAsync(
                                      target.ProviderProjectKey,
                                      target.RepositoryId,
                                      target.Number,
                                      cancellationToken: ct)
                                  .ConfigureAwait(false)
                              ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The provider does not know the pull request.");
            if (!string.Equals(pullRequest.Repository?.Id.ToString(), target.RepositoryId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pullRequest.Repository?.Name, target.RepositoryId, StringComparison.OrdinalIgnoreCase))
            {
                throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The provider returned a pull request of another repository.");
            }

            var revision = await ReadRevisionAsync(gitClient, target, pullRequest, ct).ConfigureAwait(false);
            var evaluations = await this.ReadPolicyEvaluationsAsync(organizationUrl, credentials, target, pullRequest, ct).ConfigureAwait(false);
            var state = MapState(pullRequest);
            var blockers = new List<PullRequestReadinessBlocker>();
            var mergeability = state is CodeReviewState.Open or CodeReviewState.Draft
                ? Mergeability(pullRequest, state, evaluations, blockers)
                : PullRequestMergeability.Unknown;
            var sourceIsFork = pullRequest.ForkSource is not null;
            var host = new ProviderHostRef(ScmProvider.AzureDevOps, target.HostBaseUrl);
            return new PullRequestReadiness(
                state,
                revision,
                ToPerson(pullRequest.CreatedBy)?.Login,
                (pullRequest.Reviewers ?? [])
                .Select(reviewer => (Reviewer: reviewer, Identity: ToReviewerIdentity(host, reviewer)))
                .Where(entry => entry.Identity is not null)
                .Select(entry => new PullRequestReadinessReviewer(
                    entry.Identity!.Login,
                    entry.Identity.DisplayName,
                    Vote(entry.Reviewer.Vote),
                    entry.Reviewer.IsRequired))
                .ToList(),
                mergeability,
                blockers,
                MergeOptions(pullRequest, evaluations, sourceIsFork))
            {
                SourceIsFork = sourceIsFork,
                CompletionQueued = state == CodeReviewState.Open && pullRequest.CompletionQueueTime > DateTime.MinValue &&
                                   pullRequest.MergeStatus == PullRequestAsyncStatus.Queued,
                AutoCompleteSetBy = ToPerson(pullRequest.AutoCompleteSetBy)?.DisplayName,
                MergeFailureMessage = pullRequest.MergeStatus == PullRequestAsyncStatus.Failure && !string.IsNullOrWhiteSpace(pullRequest.MergeFailureMessage)
                    ? pullRequest.MergeFailureMessage.Trim()
                    : null,
                AuthorApprovalCounts = evaluations
                    .Where(evaluation => evaluation.Configuration?.Type?.Id == MinimumReviewersPolicyTypeId && evaluation.Configuration.IsEnabled)
                    .Select(evaluation => Setting(evaluation, "creatorVoteCounts"))
                    .FirstOrDefault(value => value is not null),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the readiness of the pull request.");
        }
    }

    /// <summary>Maps an Azure DevOps vote (10, 5, 0, -5, -10) to a vote of the PR view; 0 and undefined values are no vote.</summary>
    /// <param name="vote">The vote as Azure DevOps reports it.</param>
    internal static string? Vote(short vote) => vote switch
    {
        10 => PullRequestVotes.Approve,
        5 => PullRequestVotes.ApproveWithSuggestions,
        -5 => PullRequestVotes.WaitForAuthor,
        -10 => PullRequestVotes.Reject,
        _ => null,
    };

    private static PullRequestMergeability Mergeability(
        GitPullRequest pullRequest,
        CodeReviewState state,
        IReadOnlyList<PolicyEvaluationRecord> evaluations,
        List<PullRequestReadinessBlocker> blockers)
    {
        // A conflict is one blocker among the others, so the readiness names every condition that the merge waits for.
        var conflicts = pullRequest.MergeStatus == PullRequestAsyncStatus.Conflicts;
        if (conflicts)
        {
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Conflicts, "The source branch has conflicts with the target branch."));
        }

        if (state == CodeReviewState.Draft)
        {
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The pull request is a draft."));
        }

        foreach (var evaluation in evaluations.Where(Blocks))
        {
            blockers.Add(
                new PullRequestReadinessBlocker(
                    KindOf(evaluation.Configuration!.Type?.Id),
                    PolicyName(evaluation),
                    evaluation.Status?.ToString().ToLowerInvariant()));
        }

        if (pullRequest.MergeStatus == PullRequestAsyncStatus.Failure)
        {
            blockers.Add(
                new PullRequestReadinessBlocker(
                    PullRequestBlockerKinds.Other,
                    string.IsNullOrWhiteSpace(pullRequest.MergeFailureMessage) ? "The merge failed." : pullRequest.MergeFailureMessage.Trim(),
                    "failure"));
        }
        else if (pullRequest.MergeStatus == PullRequestAsyncStatus.RejectedByPolicy && blockers.Count == 0)
        {
            blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Policy, "A branch policy rejects the merge.", "rejected"));
        }

        if (conflicts)
        {
            return PullRequestMergeability.Conflicts;
        }

        if (blockers.Count > 0)
        {
            return PullRequestMergeability.Blocked;
        }

        return pullRequest.MergeStatus is PullRequestAsyncStatus.Queued or PullRequestAsyncStatus.NotSet
            ? PullRequestMergeability.Checking
            : PullRequestMergeability.Mergeable;
    }

    // A policy blocks the completion when it is enabled and blocking and its evaluation has not approved the pull request.
    private static bool Blocks(PolicyEvaluationRecord evaluation) =>
        evaluation.Configuration is { IsEnabled: true, IsBlocking: true } &&
        evaluation.Status is PolicyEvaluationStatus.Rejected or PolicyEvaluationStatus.Running or PolicyEvaluationStatus.Queued
            or PolicyEvaluationStatus.Broken;

    private static string KindOf(Guid? policyType) =>
        policyType switch
        {
            _ when policyType == MinimumReviewersPolicyTypeId || policyType == RequiredReviewersPolicyTypeId => PullRequestBlockerKinds.Approvals,
            _ when policyType == BuildPolicyTypeId || policyType == StatusPolicyTypeId => PullRequestBlockerKinds.Checks,
            _ when policyType == CommentRequirementsPolicyTypeId => PullRequestBlockerKinds.Discussions,
            _ => PullRequestBlockerKinds.Policy,
        };

    // A build policy carries the name that the administrator gave it; every other policy appears under the name of its type.
    private static string PolicyName(PolicyEvaluationRecord evaluation)
    {
        var configured = SettingsOf(evaluation)?.Value<string>("displayName");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        var type = evaluation.Configuration?.Type?.DisplayName;
        return string.IsNullOrWhiteSpace(type) ? "Branch policy" : type.Trim();
    }

    private static PullRequestMergeOptions MergeOptions(GitPullRequest pullRequest, IReadOnlyList<PolicyEvaluationRecord> evaluations, bool sourceIsFork)
    {
        // Several merge strategy policies can apply to the target branch, for example one for the branch and one for a
        // branch pattern. Azure DevOps enforces each of them, so a merge type is allowed when every one allows it.
        var policies = evaluations
            .Where(evaluation => evaluation.Configuration is { IsEnabled: true, IsBlocking: true } configuration &&
                                 configuration.Type?.Id == MergeStrategyPolicyTypeId)
            .ToList();
        var allowed = MergeTypes.Where(type => policies.TrueForAll(policy => Allows(policy, type.Setting, type.Strategy))).ToList();
        string? note = null;
        if (allowed.Count == 0)
        {
            allowed = MergeTypes.ToList();
            note = "ProPR could not read the merge types that the branch policies allow.";
        }

        var preferred = pullRequest.CompletionOptions?.MergeStrategy is { } chosen
            ? allowed.FirstOrDefault(type => type.Strategy == chosen).Name
            : null;
        return new PullRequestMergeOptions(
            allowed.Select(type => new PullRequestMergeStrategy(type.Name, type.Label)).ToList(),
            preferred ?? allowed[0].Name,
            null,
            new PullRequestBranchDeletion(!sourceIsFork, !sourceIsFork && pullRequest.CompletionOptions?.DeleteSourceBranch == true, false),
            TakesMessage: true,
            TransitionWorkItems: true,
            note);
    }

    // The older setting useSquashMerge allows the squash merge alone.
    private static bool Allows(PolicyEvaluationRecord policy, string setting, GitPullRequestMergeStrategy strategy)
    {
        if (Setting(policy, setting) is { } value)
        {
            return value;
        }

        return Setting(policy, "useSquashMerge") is { } squashOnly &&
               (squashOnly ? strategy == GitPullRequestMergeStrategy.Squash : strategy == GitPullRequestMergeStrategy.NoFastForward);
    }

    private static bool? Setting(PolicyEvaluationRecord evaluation, string name) =>
        SettingsOf(evaluation)?[name] is { Type: JTokenType.Boolean } value ? value.Value<bool>() : null;

    private static JObject? SettingsOf(PolicyEvaluationRecord evaluation) => (object?)evaluation.Configuration?.Settings as JObject;

    private async Task<IReadOnlyList<PolicyEvaluationRecord>> ReadPolicyEvaluationsAsync(
        string organizationUrl,
        AdoConnectionCredentials credentials,
        PullRequestViewTarget target,
        GitPullRequest pullRequest,
        CancellationToken ct)
    {
        if (pullRequest.Repository?.ProjectReference?.Id is not { } projectId || projectId == Guid.Empty)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The provider returned no project for the pull request.");
        }

        var policyClient = await this.ResolveClientAsync(this.PolicyClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
        var artifactId = string.Create(CultureInfo.InvariantCulture, $"vstfs:///CodeReview/CodeReviewId/{projectId:D}/{target.Number}");
        var evaluations = new List<PolicyEvaluationRecord>();
        for (var page = 0; page < MaxPolicyPages; page++)
        {
            var records = await policyClient.GetPolicyEvaluationsAsync(
                    target.ProviderProjectKey,
                    artifactId,
                    includeNotApplicable: false,
                    top: PolicyPageSize,
                    skip: page == 0 ? null : page * PolicyPageSize,
                    userState: null,
                    cancellationToken: ct)
                .ConfigureAwait(false);
            evaluations.AddRange(records ?? []);
            if (records is null || records.Count < PolicyPageSize)
            {
                return evaluations;
            }
        }

        throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The pull request has more policy evaluations than ProPR reads.");
    }
}
