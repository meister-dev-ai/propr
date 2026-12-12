// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The action catalog names the actions under the labels of each provider, decides their availability from the
///     readiness, notes what a provider changes beyond the action, and offers the bypass of branch policies only where a
///     blocking policy keeps the completion back.
/// </summary>
public sealed class PullRequestActionCatalogTests
{
    private static readonly IReadOnlyCollection<string> AllActions = PullRequestActions.All;

    [Theory]
    [InlineData(ScmProvider.AzureDevOps, "Complete", "Abandon", "Reactivate", "Publish", "Mark as draft")]
    [InlineData(ScmProvider.GitHub, "Merge", "Close", "Reopen", "Ready for review", "Convert to draft")]
    [InlineData(ScmProvider.GitLab, "Merge", "Close", "Reopen", "Mark as ready", "Mark as draft")]
    [InlineData(ScmProvider.Forgejo, "Merge", "Close", "Reopen", "Mark as ready", "Mark as draft")]
    public void NamesTheActionsUnderTheLabelsOfTheProvider(ScmProvider provider, string merge, string close, string reopen, string ready, string draft)
    {
        var entries = PullRequestActionCatalog.Entries(provider, Readiness(CodeReviewState.Open), AllActions, null);

        Assert.Equal(PullRequestActions.All, entries.Select(entry => entry.Name));
        Assert.Equal([merge, close, reopen, ready, draft], entries.Select(entry => entry.Label));
    }

    [Theory]
    [InlineData(CodeReviewState.Open, "merge,close,draft")]
    [InlineData(CodeReviewState.Draft, "close,ready")]
    [InlineData(CodeReviewState.Closed, "reopen")]
    [InlineData(CodeReviewState.Merged, "")]
    public void OffersTheActionsThatTheStateAllows(CodeReviewState state, string available)
    {
        var entries = PullRequestActionCatalog.Entries(ScmProvider.GitHub, Readiness(state), AllActions, null);

        Assert.Equal(available, string.Join(',', entries.Where(entry => entry.Available).Select(entry => entry.Name)));
        Assert.All(entries.Where(entry => !entry.Available), entry => Assert.Equal(PullRequestActionRefusals.StateChanged, entry.Code));
    }

    [Theory]
    [InlineData(PullRequestMergeability.Conflicts, false, PullRequestActionRefusals.MergeConflict)]
    [InlineData(PullRequestMergeability.Blocked, false, PullRequestActionRefusals.MergeBlocked)]
    [InlineData(PullRequestMergeability.Mergeable, true, PullRequestActionRefusals.CompletionQueued)]
    [InlineData(PullRequestMergeability.Checking, false, null)]
    public void AMergeAlsoNeedsNoConflictsNoBlockersAndNoQueuedCompletion(PullRequestMergeability mergeability, bool queued, string? code)
    {
        var readiness = Readiness(CodeReviewState.Open, mergeability, new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "Build CI", "running"))
            with
            {
                CompletionQueued = queued
            };

        var merge = PullRequestActionCatalog.Entries(ScmProvider.AzureDevOps, readiness, AllActions, null)[0];

        Assert.Equal(code is null, merge.Available);
        Assert.Equal(code, merge.Code);
    }

    [Theory]
    [InlineData(
        ScmProvider.AzureDevOps, CodeReviewState.Open, PullRequestActions.Draft, "Azure DevOps removes all votes of the pull request when it becomes a draft.")]
    [InlineData(ScmProvider.AzureDevOps, CodeReviewState.Draft, PullRequestActions.Ready, null)]
    [InlineData(
        ScmProvider.Forgejo, CodeReviewState.Open, PullRequestActions.Draft,
        "Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.")]
    [InlineData(
        ScmProvider.Forgejo, CodeReviewState.Draft, PullRequestActions.Ready,
        "Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.")]
    [InlineData(ScmProvider.GitHub, CodeReviewState.Open, PullRequestActions.Draft, null)]
    [InlineData(ScmProvider.GitLab, CodeReviewState.Draft, PullRequestActions.Ready, null)]
    public void AnAvailableDraftChange_CarriesTheNoteOfTheProvider(ScmProvider provider, CodeReviewState state, string action, string? note)
    {
        var entry = PullRequestActionCatalog.Entries(provider, Readiness(state), AllActions, null).Single(candidate => candidate.Name == action);

        Assert.True(entry.Available);
        Assert.Equal(note, entry.Message);
    }

    [Fact]
    public void AnActionOutsideTheWriter_IsUnsupported()
    {
        var entries = PullRequestActionCatalog.Entries(ScmProvider.Forgejo, Readiness(CodeReviewState.Open), [PullRequestActions.Merge], null);

        Assert.Equal(PullRequestActionRefusals.ActionUnsupported, entries.Single(entry => entry.Name == PullRequestActions.Close).Code);
        Assert.Equal("ProPR cannot take this action on Forgejo. Take it in Forgejo.", entries.Single(entry => entry.Name == PullRequestActions.Close).Message);
    }

    [Fact]
    public void TheBypassIsOfferedToAnAdministratorMember_WhenOnlyBranchPoliciesBlock()
    {
        var readiness = Readiness(
            CodeReviewState.Open,
            PullRequestMergeability.Blocked,
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "Minimum number of reviewers", "rejected"),
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "Build CI", "rejected"));

        var bypass = PullRequestActionCatalog.Bypass(true, readiness, null, true, "Acme");
        var merge = PullRequestActionCatalog.Entries(ScmProvider.AzureDevOps, readiness, AllActions, bypass)[0];

        Assert.Equal(new PullRequestBypassOffer(true, null, null), bypass);
        Assert.True(merge.Available);
        Assert.Contains("bypass", merge.Message, StringComparison.Ordinal);
    }

    // A failed merge or conflicts are no branch policy, so ProPR offers no bypass and the completion stays blocked.
    [Fact]
    public void ABlockerOutsideTheBranchPolicies_KeepsTheCompletionBlockedForAnAdministrator()
    {
        var readiness = Readiness(
            CodeReviewState.Open,
            PullRequestMergeability.Blocked,
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "Minimum number of reviewers", "rejected"),
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Other, "The merge failed.", "failure"));

        var bypass = PullRequestActionCatalog.Bypass(true, readiness, null, true, "Acme");
        var merge = PullRequestActionCatalog.Entries(ScmProvider.AzureDevOps, readiness, AllActions, bypass)[0];

        Assert.False(bypass!.Available);
        Assert.Equal(PullRequestActionRefusals.MergeBlocked, bypass.Code);
        Assert.Contains("The merge failed.", bypass.Message, StringComparison.Ordinal);
        Assert.Equal(PullRequestActionRefusals.MergeBlocked, merge.Code);
    }

    [Fact]
    public void TheBypassNamesWhyItIsNotOffered()
    {
        var blocked = Readiness(
            CodeReviewState.Open, PullRequestMergeability.Blocked,
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Policy, "Work item linking", "rejected"));
        var refusal = new PullRequestWriteRefusal(PullRequestActionRefusals.ActionRole, "Your role allows reading.");

        Assert.Null(PullRequestActionCatalog.Bypass(false, blocked, null, true, "Acme"));
        Assert.Equal(PullRequestActionRefusals.ActionRole, PullRequestActionCatalog.Bypass(true, blocked, refusal, true, "Acme")!.Code);
        Assert.Equal(PullRequestActionRefusals.BypassRole, PullRequestActionCatalog.Bypass(true, blocked, null, false, "Acme")!.Code);
        Assert.Equal(
            PullRequestActionRefusals.NoBlockingPolicy,
            PullRequestActionCatalog.Bypass(true, Readiness(CodeReviewState.Open), null, true, "Acme")!.Code);
        Assert.Equal(
            PullRequestActionRefusals.StateChanged,
            PullRequestActionCatalog.Bypass(true, blocked with { State = CodeReviewState.Draft }, null, true, "Acme")!.Code);
        Assert.Equal(
            PullRequestActionRefusals.MergeConflict,
            PullRequestActionCatalog.Bypass(true, blocked with { Mergeability = PullRequestMergeability.Conflicts }, null, true, "Acme")!.Code);
    }

    private static PullRequestReadiness Readiness(
        CodeReviewState state,
        PullRequestMergeability mergeability = PullRequestMergeability.Mergeable,
        params PullRequestReadinessBlocker[] blockers) =>
        new(
            state,
            new PullRequestViewRevision("head", "base"),
            "bob",
            [],
            mergeability,
            mergeability is PullRequestMergeability.Blocked or PullRequestMergeability.Conflicts ? blockers : [],
            new PullRequestMergeOptions([], null, null, new PullRequestBranchDeletion(true, false, false), TakesMessage: true, TransitionWorkItems: false));
}
