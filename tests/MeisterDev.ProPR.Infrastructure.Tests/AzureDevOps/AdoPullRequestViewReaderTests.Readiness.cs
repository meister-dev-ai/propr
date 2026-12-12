// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

// The Azure DevOps readiness comes from the pull request with its reviewers, the newest iteration and the evaluations of
// the branch policies. The policy client is a real client whose requests reach a handler with recorded answers.
public sealed partial class AdoPullRequestViewReaderTests
{
    private static readonly Guid ProjectGuid = Guid.Parse("5e5e5e5e-0000-4000-8000-000000000042");
    private static readonly Guid MinimumReviewers = new("fa4e907d-c16b-4a4c-9dfa-4906e5d171dd");
    private static readonly Guid Build = new("0609b952-1397-4640-95ec-e00a01b2c241");
    private static readonly Guid CommentRequirements = new("c6a1889d-b943-4856-b76f-9e46bb6b0df2");
    private static readonly Guid WorkItemLinking = new("40e92b44-2fe1-4dd6-b3d8-74a9c21d0c6e");
    private static readonly Guid MergeStrategy = new("fa4e907d-c16b-4a4c-9dfa-4916e5d171ab");

    private readonly List<Uri> _policyRequests = [];
    private object[] _evaluations = [];

    [Fact]
    public async Task ReadReadinessAsync_ReadsTheVotes_TheBlockingPolicies_AndTheAllowedMergeTypes()
    {
        var pullRequest = this.ReadinessPullRequest();
        pullRequest.CreatedBy = new IdentityRef { Id = this._humanIdentity.ToString(), UniqueName = "carl@example.com", DisplayName = "Carl" };
        pullRequest.Reviewers =
        [
            new IdentityRefWithVote { Id = Guid.NewGuid().ToString(), UniqueName = "ann@example.com", DisplayName = "Ann", Vote = 10, IsRequired = true },
            new IdentityRefWithVote { Id = Guid.NewGuid().ToString(), UniqueName = "bob@example.com", DisplayName = "Bob", Vote = -5 },
            new IdentityRefWithVote { Id = Guid.NewGuid().ToString(), UniqueName = "dana@example.com", DisplayName = "Dana", Vote = 0 },
        ];
        this.StubPullRequest(pullRequest);
        this.StubIterations(3, "head-3", "base-3");
        this._evaluations =
        [
            Evaluation(MinimumReviewers, "Minimum number of reviewers", "rejected", new { minimumApproverCount = 2, creatorVoteCounts = false }),
            Evaluation(Build, "Build", "approved", new { displayName = "Unit tests" }),
            Evaluation(Build, "Build", "rejected", new { displayName = "CI build" }),
            Evaluation(CommentRequirements, "Comment requirements", "running", new { }),
            Evaluation(WorkItemLinking, "Work item linking", "rejected", new { }, blocking: false),
            Evaluation(MergeStrategy, "Require a merge strategy", "approved", new { allowSquash = true, allowRebaseMerge = true }),
        ];

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, readiness.State);
        Assert.Equal(new PullRequestViewRevision("head-3", "base-3", 3), readiness.Revision);
        Assert.Equal("carl@example.com", readiness.AuthorLogin);
        Assert.Equal(
            [
                new PullRequestReadinessReviewer("ann@example.com", "Ann", PullRequestVotes.Approve, true),
                new PullRequestReadinessReviewer("bob@example.com", "Bob", PullRequestVotes.WaitForAuthor),
                new PullRequestReadinessReviewer("dana@example.com", "Dana", null),
            ],
            readiness.Reviewers);
        Assert.Equal(PullRequestMergeability.Blocked, readiness.Mergeability);
        Assert.Equal(
            [
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "Minimum number of reviewers", "rejected"),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "CI build", "rejected"),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Discussions, "Comment requirements", "running"),
            ],
            readiness.Blockers);
        Assert.Equal(["squash", "rebaseMerge"], readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Equal("squash", readiness.MergeOptions.DefaultStrategy);
        Assert.True(readiness.MergeOptions.TransitionWorkItems);
        Assert.False(readiness.AuthorApprovalCounts);
        Assert.Contains(
            $"artifactId=vstfs%3A%2F%2F%2FCodeReview%2FCodeReviewId%2F{ProjectGuid:D}%2F42", Assert.Single(this._policyRequests).Query,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadReadinessAsync_OffersEveryMergeTypeWithoutAPolicy_AndTakesTheChosenCompletionOptions()
    {
        var pullRequest = this.ReadinessPullRequest();
        pullRequest.CompletionOptions = new GitPullRequestCompletionOptions { MergeStrategy = GitPullRequestMergeStrategy.Rebase, DeleteSourceBranch = true };
        this.StubPullRequest(pullRequest);
        this.StubIterations(1, "head-1", "base-1");

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(PullRequestMergeability.Mergeable, readiness.Mergeability);
        Assert.Empty(readiness.Blockers);
        Assert.Equal(["noFastForward", "squash", "rebase", "rebaseMerge"], readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Equal("rebase", readiness.MergeOptions.DefaultStrategy);
        Assert.Equal(new PullRequestBranchDeletion(true, true, false), readiness.MergeOptions.DeleteSourceBranch);
        Assert.Null(readiness.AuthorApprovalCounts);
    }

    [Theory]
    [InlineData(PullRequestAsyncStatus.Conflicts, PullRequestMergeability.Conflicts)]
    [InlineData(PullRequestAsyncStatus.Queued, PullRequestMergeability.Checking)]
    [InlineData(PullRequestAsyncStatus.Failure, PullRequestMergeability.Blocked)]
    public async Task ReadReadinessAsync_MapsTheMergeStatus(PullRequestAsyncStatus status, PullRequestMergeability expected)
    {
        var pullRequest = this.ReadinessPullRequest();
        pullRequest.MergeStatus = status;
        pullRequest.MergeFailureMessage = "The merge commit could not be created.";
        this.StubPullRequest(pullRequest);
        this.StubIterations(1, "head-1", "base-1");

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(expected, readiness.Mergeability);
        Assert.Equal(status == PullRequestAsyncStatus.Failure ? "The merge commit could not be created." : null, readiness.MergeFailureMessage);
    }

    [Fact]
    public async Task ReadReadinessAsync_NamesTheDraftAndTheBlockingPolicies_AlsoWhenTheBranchesConflict()
    {
        var pullRequest = this.ReadinessPullRequest();
        pullRequest.IsDraft = true;
        pullRequest.MergeStatus = PullRequestAsyncStatus.Conflicts;
        this.StubPullRequest(pullRequest);
        this.StubIterations(1, "head-1", "base-1");
        this._evaluations = [Evaluation(Build, "Build", "rejected", new { displayName = "CI build" })];

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(PullRequestMergeability.Conflicts, readiness.Mergeability);
        Assert.Equal(
            [
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Conflicts, "The source branch has conflicts with the target branch."),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The pull request is a draft."),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "CI build", "rejected"),
            ],
            readiness.Blockers);
    }

    // Azure DevOps removed the approval of the reviewer when the pull request became a draft. The answer to the switch still
    // showed the vote 10, and the pull request that Azure DevOps returned right after it shows the vote 0.
    [Fact]
    public async Task ReadReadinessAsync_ReadsTheRecordedPullRequestAfterTheSwitchToADraft_AsADraftWithoutTheVote()
    {
        var recorded = Newtonsoft.Json.JsonConvert.DeserializeObject<GitPullRequest>(AdoRecordedDraftChanges.ReadAfterDraft)!;

        // The reader compares the repository of the answer with the target, and the target of the test has its own repository id.
        recorded.Repository = this.ReadinessPullRequest().Repository;
        this.StubPullRequest(recorded);
        this.StubIterations(1, "head-1", "base-1");

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Draft, readiness.State);
        var reviewer = Assert.Single(readiness.Reviewers);
        Assert.Equal("user@example.com", reviewer.Login);
        Assert.Null(reviewer.Vote);
        Assert.Contains(readiness.Blockers, blocker => blocker.Kind == PullRequestBlockerKinds.Draft);
    }

    [Fact]
    public async Task ReadReadinessAsync_ReadsTheRecordedPullRequestAfterThePublishing_AsOpenWithoutTheDraftBlocker()
    {
        var recorded = Newtonsoft.Json.JsonConvert.DeserializeObject<GitPullRequest>(AdoRecordedDraftChanges.ReadAfterPublishing)!;
        recorded.Repository = this.ReadinessPullRequest().Repository;
        this.StubPullRequest(recorded);
        this.StubIterations(1, "head-1", "base-1");

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, readiness.State);
        Assert.DoesNotContain(readiness.Blockers, blocker => blocker.Kind == PullRequestBlockerKinds.Draft);
    }

    [Fact]
    public async Task ReadReadinessAsync_OffersTheMergeTypesThatEveryBlockingMergeStrategyPolicyAllows()
    {
        this.StubPullRequest(this.ReadinessPullRequest());
        this.StubIterations(1, "head-1", "base-1");
        this._evaluations =
        [
            Evaluation(MergeStrategy, "Require a merge strategy", "approved", new { allowSquash = true, allowRebaseMerge = true }),
            Evaluation(MergeStrategy, "Require a merge strategy", "approved", new { allowSquash = true, allowNoFastForward = true }),
            Evaluation(MergeStrategy, "Require a merge strategy", "approved", new { allowRebase = true }, blocking: false),
        ];

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(["squash"], readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Null(readiness.MergeOptions.Note);
    }

    [Fact]
    public async Task ReadReadinessAsync_ReadsACompletedPullRequestAsMerged()
    {
        var pullRequest = this.ReadinessPullRequest();
        pullRequest.Status = PullRequestStatus.Completed;
        this.StubPullRequest(pullRequest);
        this.StubIterations(1, "head-1", "base-1");

        var readiness = await this.CreateReader().ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Merged, readiness.State);
        Assert.Equal(PullRequestMergeability.Unknown, readiness.Mergeability);
    }

    private GitPullRequest ReadinessPullRequest()
    {
        var pullRequest = this.PullRequest();
        pullRequest.MergeStatus = PullRequestAsyncStatus.Succeeded;
        pullRequest.Repository.ProjectReference = new TeamProjectReference { Id = ProjectGuid, Name = "project" };
        return pullRequest;
    }

    private static object Evaluation(Guid type, string typeName, string status, object settings, bool blocking = true) => new
    {
        evaluationId = Guid.NewGuid(),
        status,
        configuration = new
        {
            id = 1,
            revision = 1,
            isEnabled = true,
            isBlocking = blocking,
            isDeleted = false,
            settings,
            type = new { id = type, displayName = typeName },
        },
    };

    // A policy client whose requests reach a handler that records the address and answers with the recorded evaluations.
    private PolicyHttpClient PolicyClient()
    {
        var locations = new ApiResourceLocationCollection();
        locations.AddResourceLocation(
            new()
            {
                Id = new Guid("c23ddff5-229c-4d04-a80b-0fdce9f360c8"), Area = "policy", ResourceName = "evaluations",
                RouteTemplate = "{project}/_apis/policy/evaluations",
                ResourceVersion = 1, MinVersion = new Version(1, 0), MaxVersion = new Version(8, 0), ReleasedVersion = new Version(7, 1),
            });
        var client = new PolicyHttpClient(new Uri(Organization), new EvaluationHandler(this), true);
        client.SetResourceLocations(locations);
        return client;
    }

    private sealed class EvaluationHandler(AdoPullRequestViewReaderTests tests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            tests._policyRequests.Add(request.RequestUri!);
            var body = JsonSerializer.Serialize(new { count = tests._evaluations.Length, value = tests._evaluations });
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    RequestMessage = request,
                });
        }
    }
}
