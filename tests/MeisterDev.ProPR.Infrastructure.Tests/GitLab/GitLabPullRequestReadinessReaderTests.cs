// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

/// <summary>
///     The GitLab readiness comes from the merge request, its reviewers, its approvals, the merge settings of the project
///     and the approval settings of the project, read with the connection.
/// </summary>
public sealed class GitLabPullRequestReadinessReaderTests
{
    private const string HostBaseUrl = "https://gitlab.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v4";
    private const string Project = ApiBase + "/projects/101";
    private const string MergeRequest = Project + "/merge_requests/7";
    private const string Token = "glpat-view";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();

    public GitLabPullRequestReadinessReaderTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "GitLab", Token, true));
    }

    [Fact]
    public async Task ReadsTheReviewStates_TheApprovers_AndTheMissingApprovals()
    {
        var sut = this.CreateReader(path => path switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(MergeRequestAnswer("not_approved")),
            MergeRequest + "/reviewers" => GitLabTestHelpers.CreateJsonResponse(
                new object[]
                {
                    Reviewer("bob", "Bob", "requested_changes"),
                    Reviewer("carol", "Carol", "unreviewed"),
                    Reviewer("dave", "Dave", "reviewed"),
                }),
            MergeRequest + "/approvals" => GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    approved_by = new[] { new { user = User("dave", "Dave") }, new { user = User("erin", "Erin") } }, approvals_required = 3, approvals_left = 1
                }),
            Project => GitLabTestHelpers.CreateJsonResponse(
                new { id = 101, merge_method = "rebase_merge", squash_option = "default_on", remove_source_branch_after_merge = true }),
            Project + "/approvals" => GitLabTestHelpers.CreateJsonResponse(new { merge_requests_author_approval = false }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(CodeReviewState.Open, readiness.State);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), readiness.Revision);
        Assert.Equal("alice", readiness.AuthorLogin);
        Assert.Equal(
            [
                new PullRequestReadinessReviewer("bob", "Bob", PullRequestVotes.RequestChanges),
                new PullRequestReadinessReviewer("carol", "Carol", null),
                new PullRequestReadinessReviewer("dave", "Dave", PullRequestVotes.Approve),
                new PullRequestReadinessReviewer("erin", "Erin", PullRequestVotes.Approve),
            ],
            readiness.Reviewers);
        Assert.Equal(PullRequestMergeability.Blocked, readiness.Mergeability);
        Assert.Equal(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "2 of 3 required approvals"), Assert.Single(readiness.Blockers));
        Assert.Equal([new PullRequestMergeStrategy("rebase_merge", "Merge commit with semi-linear history")], readiness.MergeOptions.Strategies);
        Assert.Equal(new PullRequestSquashOption(PullRequestSquashMode.Optional, true), readiness.MergeOptions.Squash);

        // The merge request keeps the source branch, although the project deletes source branches by default.
        Assert.Equal(new PullRequestBranchDeletion(true, false, false), readiness.MergeOptions.DeleteSourceBranch);
        Assert.False(readiness.AuthorApprovalCounts);
    }

    [Theory]
    [InlineData("mergeable", PullRequestMergeability.Mergeable, null)]
    [InlineData("checking", PullRequestMergeability.Checking, null)]
    [InlineData("conflict", PullRequestMergeability.Conflicts, PullRequestBlockerKinds.Conflicts)]
    [InlineData("need_rebase", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Behind)]
    [InlineData("discussions_not_resolved", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Discussions)]
    [InlineData("ci_still_running", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Checks)]
    [InlineData("requested_changes", PullRequestMergeability.Blocked, PullRequestBlockerKinds.ChangesRequested)]
    [InlineData("jira_association_missing", PullRequestMergeability.Blocked, PullRequestBlockerKinds.Other)]
    public async Task MapsTheDetailedMergeStatus(string status, PullRequestMergeability expected, string? blocker)
    {
        var sut = this.CreateReader(path => path switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(MergeRequestAnswer(status)),
            MergeRequest + "/reviewers" => GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
            MergeRequest + "/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = Array.Empty<object>() }),
            Project => GitLabTestHelpers.CreateJsonResponse(new { id = 101, merge_method = "merge", squash_option = "never" }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(expected, readiness.Mergeability);
        Assert.Equal(blocker, readiness.Blockers.SingleOrDefault()?.Kind);
    }

    [Fact]
    public async Task LeavesTheApprovalOfTheAuthorOpen_WhenTheProjectHasNoApprovalSettings()
    {
        var sut = this.CreateReader(path => path switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(MergeRequestAnswer("mergeable", sourceProjectId: 202)),
            MergeRequest + "/reviewers" => GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
            MergeRequest + "/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = Array.Empty<object>() }),
            Project => GitLabTestHelpers.CreateJsonResponse(new { id = 101, merge_method = "ff", squash_option = "always" }),
            Project + "/approvals" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Null(readiness.AuthorApprovalCounts);
        Assert.Equal(new PullRequestSquashOption(PullRequestSquashMode.Always, true), readiness.MergeOptions.Squash);
        Assert.True(readiness.SourceIsFork);
        Assert.False(readiness.MergeOptions.DeleteSourceBranch.Available);
    }

    // GitLab stores the option "Delete source branch" of the merge request in force_remove_source_branch, and the choice of
    // a requested merge in should_remove_source_branch. Without either, the project default applies. No project setting
    // forces the deletion, so the option stays changeable.
    [Theory]
    [InlineData(false, null, true, false)]
    [InlineData(true, null, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(null, null, true, true)]
    [InlineData(null, null, null, false)]
    public async Task TakesTheDeletionChoiceOfTheMergeRequest(bool? force, bool? should, bool? projectDefault, bool expected)
    {
        var sut = this.CreateReader(path => path switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(
                new Dictionary<string, object?>(MergeRequestFields("mergeable"))
                {
                    ["force_remove_source_branch"] = force, ["should_remove_source_branch"] = should,
                }),
            MergeRequest + "/reviewers" => GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>()),
            MergeRequest + "/approvals" => GitLabTestHelpers.CreateJsonResponse(new { approved_by = Array.Empty<object>() }),
            Project => GitLabTestHelpers.CreateJsonResponse(
                new { id = 101, merge_method = "merge", squash_option = "never", remove_source_branch_after_merge = projectDefault }),
            _ => null,
        });

        var readiness = await sut.ReadReadinessAsync(this.Target(), CancellationToken.None);

        Assert.Equal(new PullRequestBranchDeletion(true, expected, false), readiness.MergeOptions.DeleteSourceBranch);
    }

    private GitLabPullRequestViewReader CreateReader(Func<string, HttpResponseMessage?> responder)
    {
        var factory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            Assert.Equal(Token, request.Headers.GetValues("PRIVATE-TOKEN").Single());
            if (request.RequestUri!.AbsoluteUri == ApiBase + "/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "propr-bot" });
            }

            return responder(request.RequestUri.GetLeftPart(UriPartial.Path)) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var verifier = new GitLabConnectionVerifier(this._connections, factory);
        return new GitLabPullRequestViewReader(
            verifier, factory, new GitLabLinkedItemProvider(verifier, factory, NullLogger<GitLabLinkedItemProvider>.Instance));
    }

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitLab, HostBaseUrl, HostBaseUrl, "team", "101", 7);

    private static object MergeRequestAnswer(string detailedMergeStatus, long sourceProjectId = 101) =>
        new Dictionary<string, object?>(MergeRequestFields(detailedMergeStatus, sourceProjectId)) { ["force_remove_source_branch"] = false };

    private static Dictionary<string, object?> MergeRequestFields(string detailedMergeStatus, long sourceProjectId = 101) => new()
    {
        ["project_id"] = 101,
        ["iid"] = 7,
        ["title"] = "Change",
        ["description"] = "",
        ["state"] = "opened",
        ["draft"] = false,
        ["work_in_progress"] = false,
        ["author"] = User("alice", "Alice"),
        ["source_branch"] = "feature/parser",
        ["target_branch"] = "main",
        ["web_url"] = HostBaseUrl + "/team/repo/-/merge_requests/7",
        ["sha"] = "head-sha",
        ["diff_refs"] = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
        ["detailed_merge_status"] = detailedMergeStatus,
        ["source_project_id"] = sourceProjectId,
        ["target_project_id"] = 101,
    };

    private static object Reviewer(string username, string name, string state) =>
        new { user = User(username, name), state, created_at = "2026-12-01T09:00:00Z" };

    private static object User(string username, string name) => new { id = username.Length, username, name };
}
