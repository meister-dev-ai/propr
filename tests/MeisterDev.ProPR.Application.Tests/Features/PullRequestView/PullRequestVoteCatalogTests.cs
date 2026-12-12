// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The vote catalog offers the votes that each provider has, refuses votes on merged and closed pull requests and on
///     Azure DevOps drafts, a reset without a vote, and the votes of the author where the provider refuses them.
/// </summary>
public sealed class PullRequestVoteCatalogTests
{
    [Theory]
    [InlineData(ScmProvider.AzureDevOps, "approve,approveWithSuggestions,waitForAuthor,reject,reset")]
    [InlineData(ScmProvider.GitHub, "approve,requestChanges")]
    [InlineData(ScmProvider.GitLab, "approve,requestChanges,reset")]
    [InlineData(ScmProvider.Forgejo, "approve,requestChanges")]
    public void OffersOnlyTheVotesOfTheProvider(ScmProvider provider, string votes)
    {
        Assert.Equal(votes, string.Join(',', PullRequestVoteCatalog.Offers(provider).Select(offer => offer.Name)));
    }

    [Theory]
    [InlineData(CodeReviewState.Merged, "The pull request is merged, so it takes no votes.")]
    [InlineData(CodeReviewState.Closed, "The pull request is closed, so it takes no votes.")]
    public void RefusesEveryVoteOnAMergedOrClosedPullRequest(CodeReviewState state, string message)
    {
        var entries = PullRequestVoteCatalog.Entries(ScmProvider.AzureDevOps, Readiness(state), PullRequestVotes.Approve, false);

        Assert.Equal(5, entries.Count);
        Assert.All(
            entries, entry =>
            {
                Assert.False(entry.Available);
                Assert.Equal(PullRequestActionRefusals.StateChanged, entry.Code);
                Assert.Equal(message, entry.Message);
            });
    }

    [Fact]
    public void RefusesVotesOnAnAzureDevOpsDraft_AndAcceptsThemOnAGitHubDraft()
    {
        var azure = PullRequestVoteCatalog.Entries(ScmProvider.AzureDevOps, Readiness(CodeReviewState.Draft), null, false);
        var github = PullRequestVoteCatalog.Entries(ScmProvider.GitHub, Readiness(CodeReviewState.Draft), null, false);

        Assert.Equal(5, azure.Count);
        Assert.All(
            azure, entry =>
            {
                Assert.False(entry.Available);
                Assert.Equal(PullRequestActionRefusals.StateChanged, entry.Code);
                Assert.Equal("Azure DevOps disables voting while the pull request is a draft.", entry.Message);
            });
        Assert.Equal(2, github.Count);
        Assert.All(github, entry => Assert.True(entry.Available));
    }

    [Fact]
    public void OffersTheResetOnlyWithAVoteOfTheCaller()
    {
        var withoutVote = PullRequestVoteCatalog.Entries(ScmProvider.AzureDevOps, Readiness(), null, false).Single(IsReset);
        var withVote = PullRequestVoteCatalog.Entries(ScmProvider.AzureDevOps, Readiness(), PullRequestVotes.WaitForAuthor, false).Single(IsReset);

        Assert.False(withoutVote.Available);
        Assert.Equal(PullRequestActionRefusals.StateChanged, withoutVote.Code);
        Assert.True(withVote.Available);
    }

    [Fact]
    public void NamesTheGitLabResetAfterTheCurrentVote()
    {
        var approved = PullRequestVoteCatalog.Entries(ScmProvider.GitLab, Readiness(), PullRequestVotes.Approve, false).Single(IsReset);
        var changesRequested = PullRequestVoteCatalog.Entries(ScmProvider.GitLab, Readiness(), PullRequestVotes.RequestChanges, false).Single(IsReset);

        Assert.Equal("Revoke approval", approved.Label);
        Assert.Equal("Remove change request", changesRequested.Label);
    }

    [Fact]
    public void RefusesEveryVoteOfTheAuthorOnGitHub()
    {
        var entries = PullRequestVoteCatalog.Entries(ScmProvider.GitHub, Readiness(), null, true);

        Assert.Equal(2, entries.Count);
        Assert.All(
            entries, entry =>
            {
                Assert.False(entry.Available);
                Assert.Equal(PullRequestActionRefusals.OwnPullRequest, entry.Code);
                Assert.Equal("GitHub does not let authors review their own pull requests.", entry.Message);
            });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public void RefusesTheGitLabApprovalOfTheAuthor_OnlyWhenTheProjectPreventsIt(bool? authorApprovalCounts, bool available)
    {
        var readiness = Readiness() with { AuthorApprovalCounts = authorApprovalCounts };

        var entries = PullRequestVoteCatalog.Entries(ScmProvider.GitLab, readiness, null, true);

        Assert.Equal(available, entries.Single(entry => entry.Name == PullRequestVotes.Approve).Available);
        Assert.True(entries.Single(entry => entry.Name == PullRequestVotes.RequestChanges).Available);
    }

    [Fact]
    public void AcceptsTheAzureDevOpsApprovalOfTheAuthor_WithANote_WhenThePolicyDoesNotCountIt()
    {
        var readiness = Readiness() with { AuthorApprovalCounts = false };

        var entries = PullRequestVoteCatalog.Entries(ScmProvider.AzureDevOps, readiness, null, true);

        var approve = entries.Single(entry => entry.Name == PullRequestVotes.Approve);
        Assert.True(approve.Available);
        Assert.Equal(
            "Your approval does not count toward the minimum number of reviewers, because the branch policy does not let authors approve their own changes.",
            approve.Message);
        Assert.Null(entries.Single(entry => entry.Name == PullRequestVotes.Reject).Message);
    }

    [Theory]
    [InlineData("APPROVE", PullRequestVotes.Approve)]
    [InlineData(" requestchanges ", PullRequestVotes.RequestChanges)]
    [InlineData("merge", null)]
    [InlineData("", null)]
    public void ReadsAVoteNameWithoutCase(string name, string? expected)
    {
        Assert.Equal(expected, PullRequestVotes.Canonical(name));
    }

    [Fact]
    public void EveryVoteButTheResetCarriesTheHeadThatTheUserSaw()
    {
        Assert.Equal([PullRequestVotes.Reset], PullRequestVotes.All.Where(vote => !PullRequestVotes.CarriesHead(vote)));
    }

    private static bool IsReset(PullRequestVoteEntry entry) => entry.Name == PullRequestVotes.Reset;

    private static PullRequestReadiness Readiness(CodeReviewState state = CodeReviewState.Open) =>
        new(
            state,
            new PullRequestViewRevision("head", "base"),
            "bob",
            [],
            PullRequestMergeability.Mergeable,
            [],
            new PullRequestMergeOptions([], null, null, new PullRequestBranchDeletion(true, false, false), TakesMessage: true, TransitionWorkItems: false));
}
