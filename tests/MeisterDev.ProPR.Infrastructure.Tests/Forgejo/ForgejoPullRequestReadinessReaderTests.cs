// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

/// <summary>
///     The Forgejo readiness comes from the pull request, its reviews, the merge settings of the repository and the
///     protection of the target branch, read with the connection. The answers are recorded in the shape of Forgejo 17.
/// </summary>
public sealed class ForgejoPullRequestReadinessReaderTests
{
    private const string HostBaseUrl = "https://forgejo.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v1";
    private const string Repository = ApiBase + "/repositories/55";
    private const string Repo = ApiBase + "/repos/team/repo";
    private const string Pull = Repo + "/pulls/7";
    private const string Token = "forgejo-view";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<string> _requests = [];

    public ForgejoPullRequestReadinessReaderTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "Forgejo", Token, true));
    }

    [Fact]
    public async Task ReadsTheVotes_TheMissingApprovals_AndThePendingChecksOfAProtectedBranch()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(requestedReviewers: ["erin"])),
            Pull + "/reviews" => Paged(
                Review(1, "bob", "APPROVED", official: true),
                Review(2, "carol", "REQUEST_CHANGES"),
                Review(3, "carol", "REQUEST_CHANGES", dismissed: true),
                Review(4, "bob", "COMMENT"),
                Review(5, "dave", "APPROVED", official: false),
                Review(6, "frank", "PENDING")),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings(defaultStyle: "squash", deleteBranch: true)),
            Repo + "/branches/main" => ForgejoTestHelpers.CreateJsonResponse(
                new { name = "main", @protected = true, required_approvals = 2, enable_status_check = true, status_check_contexts = new[] { "ci/*" } }),
            Repo + "/commits/head-sha/statuses" => Paged(
                Status(4, "lint", "failure"),
                Status(3, "ci/build", "success"),
                Status(2, "ci/test", "pending"),
                Status(1, "ci/build", "failure")),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, readiness.State);
        Assert.Equal(new PullRequestViewRevision("head-sha", "merge-base-sha"), readiness.Revision);
        Assert.Equal("alice", readiness.AuthorLogin);
        Assert.Equal(
            [
                new PullRequestReadinessReviewer("bob", "Bob", PullRequestVotes.Approve),
                new PullRequestReadinessReviewer("carol", "carol", null),
                new PullRequestReadinessReviewer("dave", "dave", PullRequestVotes.Approve),
                new PullRequestReadinessReviewer("erin", "erin", null),
            ],
            readiness.Reviewers);
        Assert.Equal(PullRequestMergeability.Blocked, readiness.Mergeability);

        // Forgejo counts the approval of bob, whose review is official, and not the approval of dave. The latest status of
        // ci/build succeeded, ci/test still runs, and lint lies outside the required pattern.
        Assert.Equal(
            [
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "1 of 2 required approvals"),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "ci/test", "pending"),
            ],
            readiness.Blockers);
        Assert.Equal("failure", readiness.ChecksState);
        Assert.Equal(
            ["merge", "rebase", "rebase-merge", "squash", "fast-forward-only"],
            readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Equal("squash", readiness.MergeOptions.DefaultStrategy);
        Assert.Equal(new PullRequestBranchDeletion(true, true, false), readiness.MergeOptions.DeleteSourceBranch);
        Assert.False(readiness.SourceIsFork);
    }

    // Forgejo reports mergeable false for a conflict and while it still checks the pull request, so ProPR claims no
    // conflict, and the protection of the branch still adds its blockers.
    [Fact]
    public async Task NamesBothCausesOfAPullRequestThatForgejoCannotMerge_AndKeepsTheOtherBlockers()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(mergeable: false)),
            Pull + "/reviews" => Paged(),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings()),
            Repo + "/branches/main" => ForgejoTestHelpers.CreateJsonResponse(
                new { name = "main", @protected = true, required_approvals = 1, enable_status_check = true, status_check_contexts = Array.Empty<string>() }),
            Repo + "/commits/head-sha/statuses" => Paged(),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(PullRequestMergeability.Blocked, readiness.Mergeability);
        Assert.Equal(
            [
                new PullRequestReadinessBlocker(
                    PullRequestBlockerKinds.Other,
                    "Forgejo cannot merge the pull request yet: the branches conflict, or Forgejo has not finished checking them."),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "0 of 1 required approvals"),
                new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "No status check has reported yet", "expected"),
            ],
            readiness.Blockers);
        Assert.Null(readiness.ChecksState);
    }

    // A reviewer can start a pending review, submit another one, and submit the pending review afterwards, so the review
    // submitted last can carry the lower identifier. A REQUEST_REVIEW entry records a request and is not a review: the
    // requested reviewers come from the pull request.
    [Fact]
    public async Task TakesTheReviewSubmittedLast_AndListsNoReviewerForAReviewRequestEntry()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest()),
            Pull + "/reviews" => Paged(
                Review(1, "bob", "APPROVED", official: true, submittedAt: "2026-12-01T11:00:00Z"),
                Review(2, "bob", "REQUEST_CHANGES", official: true, submittedAt: "2026-12-01T10:00:00Z"),
                Review(3, "erin", "REQUEST_REVIEW")),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings()),
            Repo + "/branches/main" => ForgejoTestHelpers.CreateJsonResponse(new { name = "main", @protected = true, required_approvals = 1 }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal([new PullRequestReadinessReviewer("bob", "Bob", PullRequestVotes.Approve)], readiness.Reviewers);
        Assert.Empty(readiness.Blockers);
        Assert.Equal(PullRequestMergeability.Mergeable, readiness.Mergeability);
    }

    [Fact]
    public async Task ExplainsTheMissingMergeabilityOfADraftByTheDraft()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(mergeable: false, draft: true)),
            Pull + "/reviews" => Paged(),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings()),
            Repo + "/branches/main" => ForgejoTestHelpers.CreateJsonResponse(new { name = "main", @protected = false, required_approvals = 0 }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Draft, readiness.State);
        Assert.Equal(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Draft, "The pull request is a draft."), Assert.Single(readiness.Blockers));
    }

    [Theory]
    [InlineData("ci/live", "ci/live", true)]
    [InlineData("ci/live", "ci/live-2", false)]
    [InlineData("ci/*", "ci/build", true)]
    [InlineData("ci/*", "ci/build/linux", true)]
    [InlineData("ci/*", "lint", false)]
    [InlineData("build-?", "build-a", true)]
    [InlineData("build-?", "build-ab", false)]
    [InlineData("[ab]-test", "b-test", true)]
    [InlineData("[!ab]-test", "b-test", false)]
    [InlineData("{lint,test}", "test", true)]
    [InlineData("{lint,ci/*}", "ci/build", true)]
    [InlineData("a.b(c)", "a.b(c)", true)]
    [InlineData("a.b", "axb", false)]
    [InlineData(@"\*", "*", true)]
    public void MatchesTheGlobPatternsOfABranchProtection(string pattern, string context, bool expected)
    {
        Assert.Equal(expected, ForgejoRequiredStatusChecks.Matches(pattern, context));
    }

    [Fact]
    public async Task ReadsAnUnprotectedBranchAsMergeable_WithoutTheStatusOfTheHead_AndOnlyTheAllowedStyles()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(headRepositoryId: 56)),
            Pull + "/reviews" => Paged(),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings(defaultStyle: "rebase", squash: false, deleteBranch: true)),
            Repo + "/branches/main" => ForgejoTestHelpers.CreateJsonResponse(new { name = "main", @protected = false, required_approvals = 0 }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(PullRequestMergeability.Mergeable, readiness.Mergeability);
        Assert.Empty(readiness.Blockers);
        Assert.DoesNotContain(this._requests, request => request.Contains("/status", StringComparison.Ordinal));
        Assert.DoesNotContain("squash", readiness.MergeOptions.Strategies.Select(strategy => strategy.Name));
        Assert.Equal("rebase", readiness.MergeOptions.DefaultStrategy);

        // The source branch of a fork lies outside the repository, so ProPR cannot delete it.
        Assert.True(readiness.SourceIsFork);
        Assert.Equal(new PullRequestBranchDeletion(false, false, false), readiness.MergeOptions.DeleteSourceBranch);
    }

    [Fact]
    public async Task ReadsNoBranchOfAMergedPullRequest()
    {
        var sut = this.CreateReader(path => path switch
        {
            Pull => ForgejoTestHelpers.CreateJsonResponse(PullRequest(state: "closed", merged: true)),
            Pull + "/reviews" => Paged(Review(1, "bob", "APPROVED", official: true)),
            Repo => ForgejoTestHelpers.CreateJsonResponse(Settings()),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Merged, readiness.State);
        Assert.Equal(PullRequestMergeability.Unknown, readiness.Mergeability);
        Assert.DoesNotContain(this._requests, request => request.Contains("/branches/", StringComparison.Ordinal));
        Assert.Equal(PullRequestVotes.Approve, readiness.VoteOf("BOB"));
    }

    [Fact]
    public async Task ReportsARefusedRead()
    {
        var sut = this.CreateReader(path => path == Pull ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadReadinessAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, failure.Failure);
    }

    private ForgejoPullRequestViewReader CreateReader(Func<string, HttpResponseMessage?> responder)
    {
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(request =>
        {
            this._requests.Add(request.RequestUri!.AbsoluteUri);
            Assert.Equal("token " + Token, request.Headers.GetValues("Authorization").Single());
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return ForgejoTestHelpers.CreateJsonResponse(new { login = "propr-bot" });
            }

            return responder(request.RequestUri.GetLeftPart(UriPartial.Path)) ?? (request.RequestUri.AbsoluteUri == Repository
                ? ForgejoTestHelpers.CreateJsonResponse(new { id = 55, full_name = "team/repo" })
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var verifier = new ForgejoConnectionVerifier(this._connections, factory);
        return new ForgejoPullRequestViewReader(
            verifier, factory, new ForgejoLinkedItemProvider(verifier, factory, NullLogger<ForgejoLinkedItemProvider>.Instance));
    }

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.Forgejo, HostBaseUrl, HostBaseUrl, "team", "55", 7);

    private static object PullRequest(
        string state = "open",
        bool merged = false,
        bool mergeable = true,
        long headRepositoryId = 55,
        string[]? requestedReviewers = null,
        bool draft = false) =>
        new
        {
            number = 7,
            title = "Change",
            body = "",
            state,
            draft,
            merged,
            mergeable,
            merged_at = merged ? "2026-12-01T10:00:00Z" : null,
            html_url = HostBaseUrl + "/team/repo/pulls/7",
            user = new { login = "alice", full_name = "" },
            head = new { @ref = "feature/parser", sha = "head-sha", repo_id = headRepositoryId },
            @base = new { @ref = "main", sha = "base-sha", repo_id = 55 },
            merge_base = "merge-base-sha",
            requested_reviewers = (requestedReviewers ?? []).Select(login => new { login, full_name = "" }).ToArray(),
        };

    private static object Settings(string defaultStyle = "merge", bool squash = true, bool deleteBranch = false) =>
        new
        {
            id = 55,
            full_name = "team/repo",
            allow_merge_commits = true,
            allow_rebase = true,
            allow_rebase_explicit = true,
            allow_squash_merge = squash,
            allow_fast_forward_only_merge = true,
            default_merge_style = defaultStyle,
            default_delete_branch_after_merge = deleteBranch,
        };

    private static object Review(
        long id, string login, string state, bool dismissed = false, bool official = false, string submittedAt = "2026-12-01T09:00:00Z") =>
        new
        {
            id,
            user = new { login, full_name = login == "bob" ? "Bob" : "" },
            body = "",
            state,
            dismissed,
            official,
            stale = false,
            submitted_at = state is "PENDING" or "REQUEST_REVIEW" ? null : submittedAt,
            comments_count = 0,
        };

    private static object Status(long id, string context, string status) => new { id, context, status, description = "", target_url = "" };

    private static HttpResponseMessage Paged(params object[] items)
    {
        var response = ForgejoTestHelpers.CreateJsonResponse(items);
        response.Headers.TryAddWithoutValidation("X-Total-Count", items.Length.ToString(CultureInfo.InvariantCulture));
        return response;
    }
}
