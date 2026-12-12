// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

public sealed partial class GitLabPullRequestViewReaderTests
{
    private const string HostBaseUrl = "https://gitlab.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v4";
    private const string MergeRequest = ApiBase + "/projects/101/merge_requests/7";
    private const string Token = "glpat-view";
    private const string Reviewed = "1111111111111111111111111111111111111111";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(string Uri, string? Token)> _requests = [];
    private Func<HttpResponseMessage>? _userResponse;

    public GitLabPullRequestViewReaderTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl,
                    ScmAuthenticationKind.PersonalAccessToken, "GitLab", Token, true));
    }

    [Fact]
    public async Task ReadOverviewAsync_DraftMergeRequest_ReturnsItsOverviewAndTheIssuesItClosesWithTheirState()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    project_id = 101,
                    iid = 7,
                    title = "Add the parser",
                    description = "Closes #3",
                    state = "opened",
                    draft = true,
                    author = new { username = "alice", name = "Alice Example" },
                    source_branch = "feature/parser",
                    target_branch = "main",
                    web_url = "https://gitlab.example.com/team/repo/-/merge_requests/7",
                    sha = "head-sha",
                    diff_refs = new { base_sha = "base-sha", head_sha = "head-sha", start_sha = "start-sha" },
                }),
            MergeRequest + "/closes_issues" => GitLabTestHelpers.CreateJsonResponse(
                new[]
                {
                    new
                    {
                        iid = 3,
                        title = "Parser fails on empty input",
                        description = "Steps",
                        state = "opened",
                        web_url = "https://gitlab.example.com/team/repo/-/issues/3",
                    },
                }),
            _ => null,
        });

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal("Add the parser", overview.Title);
        Assert.Equal("Closes #3", overview.Description);
        Assert.Equal(CodeReviewState.Draft, overview.State);
        Assert.Equal(new PullRequestIndexPerson("alice", "Alice Example"), overview.Author);
        Assert.Equal("feature/parser", overview.SourceBranch);
        Assert.Equal("main", overview.TargetBranch);
        Assert.Equal("https://gitlab.example.com/team/repo/-/merge_requests/7", overview.WebUrl);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), overview.Revision);
        var issue = Assert.Single(overview.LinkedItems);
        Assert.Equal(
            new PullRequestViewLinkedItem("3", "Issue", "Parser fails on empty input", "opened", "https://gitlab.example.com/team/repo/-/issues/3"),
            issue);

        // Every request, also the one for the linked issues, uses the token of the named connection, and no connection is
        // resolved by host.
        Assert.All(this._requests, request => Assert.Equal(Token, request.Token));
        Assert.Contains(this._requests, request => request.Uri.StartsWith(MergeRequest + "/closes_issues", StringComparison.Ordinal));
        await this._connections.DidNotReceiveWithAnyArgs().GetOperationalConnectionAsync(default, default!, default);
    }

    [Theory]
    [InlineData("opened", false, CodeReviewState.Open)]
    [InlineData("opened", true, CodeReviewState.Draft)]
    [InlineData("locked", false, CodeReviewState.Open)]
    [InlineData("merged", false, CodeReviewState.Merged)]
    [InlineData("closed", false, CodeReviewState.Closed)]
    [InlineData("archived", false, CodeReviewState.Closed)]
    public void MapState_GitLabState_MapsToTheStateOfThePrView(string state, bool draft, CodeReviewState expected)
    {
        Assert.Equal(expected, GitLabPullRequestViewReader.MapState(state, draft));
    }

    [Fact]
    public async Task ReadOverviewAsync_AnswerForAnotherProject_IsNotFound()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequest
            ? GitLabTestHelpers.CreateJsonResponse(new { project_id = 202, iid = 7, title = "Other", state = "opened" })
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, exception.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PullRequestViewReadFailure.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.Forbidden, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    public async Task ReadOverviewAsync_FailedAnswer_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequest
            ? new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"secret detail\"}") }
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
        Assert.DoesNotContain("secret detail", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOverviewAsync_MergeRequestClosesMoreThanOnePageOfIssues_ReturnsTheIssuesOfEveryPage()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(new { project_id = 101, iid = 7, title = "Close many", state = "opened" }),
            MergeRequest + "/closes_issues" => request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                ? Page(string.Empty, Issue(101, 3))
                : Page("2", Enumerable.Range(1, 100).Select(index => Issue(1000 + index, 100 + index)).ToArray()),
            _ => null,
        });

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal(101, overview.LinkedItems.Count);
        Assert.Equal("101", overview.LinkedItems[0].Key);
        Assert.Equal("3", overview.LinkedItems[^1].Key);
        Assert.Equal(2, this._requests.Count(request => request.Uri.StartsWith(MergeRequest + "/closes_issues", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    public async Task ReadOverviewAsync_VerificationRequestFails_RaisesTheFailureOfTheAnswer(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        this._userResponse = () => new HttpResponseMessage(status);
        var sut = this.CreateReader(_ => null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
        Assert.Equal([ApiBase + "/user"], this._requests.Select(request => request.Uri));
    }

    [Fact]
    public async Task ReadOverviewAsync_UnavailableConnection_IsRefusedWithoutReadingTheMergeRequest()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns((ClientScmConnectionCredentialDto?)null);
        var sut = this.CreateReader(_ => null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, exception.Failure);
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task ReadOverviewAsync_TargetOnAnotherHostThanTheConnection_IsRefused()
    {
        var sut = this.CreateReader(_ => null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadOverviewAsync(this.Target() with { HostBaseUrl = "https://gitlab.other.example" }, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Refused, exception.Failure);
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task ReadConversationAsync_Discussions_MapToActivityGeneralAndFileThreads()
    {
        var sut = this.CreateReader(request =>
        {
            if (request.RequestUri!.GetLeftPart(UriPartial.Path) != MergeRequest + "/discussions")
            {
                return null;
            }

            return request.RequestUri.Query.EndsWith("&page=1", StringComparison.Ordinal)
                ? Page(
                    "2",
                    new
                    {
                        id = "d-system",
                        individual_note = true,
                        notes = new[] { Note(11, "bob", "added 1 commit", system: true) },
                    },
                    new
                    {
                        id = "d-general",
                        individual_note = true,
                        notes = new[] { Note(12, "alice", "Looks fine", updatedAt: "2026-11-02T09:30:00Z") },
                    },
                    new
                    {
                        id = "d-resolved",
                        individual_note = false,
                        notes = new[]
                        {
                            Note(
                                13, "propr-bot", "Null check missing", resolvable: true, resolved: true,
                                position: new
                                {
                                    new_path = "src/Parser.cs", old_path = "src/Parser.cs", new_line = 42, old_line = (int?)null,
                                    line_range = new
                                    {
                                        start = new { old_line = 38, new_line = 40 },
                                        end = new { old_line = (int?)null, new_line = 42 },
                                    },
                                }),
                            Note(
                                14, "alice", "Fixed", resolvable: true, resolved: true,
                                position: new { new_path = "src/Parser.cs", old_path = "src/Parser.cs", new_line = 42 }),
                        },
                    })
                : Page(
                    "",
                    new
                    {
                        id = "d-removed-line",
                        individual_note = false,
                        notes = new[]
                        {
                            Note(
                                15, "alice", "Why removed?", resolvable: true,
                                position: new { new_path = (string?)null, old_path = "src/Old.cs", new_line = (int?)null, old_line = 7 }),
                        },
                    },
                    new
                    {
                        id = "d-thread",
                        individual_note = false,
                        notes = new[] { Note(16, "carol", "Posted for ProPR") },
                    });
        });
        var jobId = Guid.NewGuid();
        var ownership = ThreadOwnershipResolver.Create(
            [new PostedCommentOriginRow(null, "16", jobId)], ThreadOwnerIdentity.None, ProviderCommentIdScope.PullRequest);

        var conversation = await sut.ReadConversationAsync(this.Target(), ownership, CancellationToken.None);

        Assert.Contains(this._requests, request => request.Uri.EndsWith("/discussions?per_page=100&page=2", StringComparison.Ordinal));
        Assert.Equal("propr-bot", ownership.Identity.Login);
        Assert.Equal(["d-system", "d-general", "d-resolved", "d-removed-line", "d-thread"], conversation.Threads.Select(thread => thread.ThreadId));

        var activity = conversation.Threads[0];
        Assert.Equal(PullRequestViewThreadKind.Activity, activity.Kind);
        Assert.Null(activity.Status);
        Assert.True(activity.Comments[0].IsSystem);
        Assert.False(activity.Comments[0].IsAiAuthored);

        var general = conversation.Threads[1];
        Assert.Equal(PullRequestViewThreadKind.General, general.Kind);
        Assert.Equal("d-general", general.ProviderThreadId);
        Assert.Null(general.Status);
        var generalComment = Assert.Single(general.Comments);
        Assert.Equal("12", generalComment.CommentId);
        Assert.Equal("alice", generalComment.AuthorLogin);
        Assert.Equal("Alice Example", generalComment.AuthorDisplayName);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero), generalComment.PublishedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 9, 30, 0, TimeSpan.Zero), generalComment.EditedAt);
        Assert.Equal("Looks fine", generalComment.Body);
        Assert.False(generalComment.IsAiAuthored);

        var resolved = conversation.Threads[2];
        Assert.Equal(PullRequestViewThreadKind.File, resolved.Kind);
        Assert.Equal("src/Parser.cs", resolved.FilePath);
        // A range gives its last line in the position and its first line in line_range, on the side of the thread.
        Assert.Equal((42, null, 40), (resolved.Line, resolved.OldLine, resolved.StartLine));
        Assert.Equal("Fixed", resolved.Status);
        Assert.Equal([true, false], resolved.Comments.Select(comment => comment.IsAiAuthored));
        Assert.All(resolved.Comments, comment => Assert.Null(comment.EditedAt));

        var removedLine = conversation.Threads[3];
        Assert.Equal(PullRequestViewThreadKind.File, removedLine.Kind);
        Assert.Equal("src/Old.cs", removedLine.FilePath);
        Assert.Equal((null, 7, null), (removedLine.Line, removedLine.OldLine, removedLine.StartLine));
        Assert.Equal("Active", removedLine.Status);

        // A comment that ProPR posted under another account is recognized by its recorded provenance.
        var thread = conversation.Threads[4];
        Assert.Equal(PullRequestViewThreadKind.General, thread.Kind);
        Assert.Null(thread.Status);
        var posted = Assert.Single(thread.Comments);
        Assert.True(posted.IsAiAuthored);
        Assert.Equal(jobId, posted.OriginatingJobId);
    }

    // A failed second page of the closed issues fails the overview with the failure of its status, so the issues of the
    // first page never count as the complete list.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, PullRequestViewReadFailure.Throttled)]
    [InlineData(HttpStatusCode.InternalServerError, PullRequestViewReadFailure.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.Forbidden, PullRequestViewReadFailure.Refused)]
    [InlineData(HttpStatusCode.NotFound, PullRequestViewReadFailure.NotFound)]
    public async Task ReadOverviewAsync_FailedPageOfTheClosedIssues_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(new { project_id = 101, iid = 7, title = "Close many", state = "opened" }),
            MergeRequest + "/closes_issues" => request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                ? new HttpResponseMessage(status)
                : Page("2", Issue(1001, 1)),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
    }

    // An empty page of the closed issues while X-Next-Page points to another page fails the overview, so the issues of the
    // first page never count as the complete list.
    [Fact]
    public async Task ReadOverviewAsync_EmptyPageOfTheClosedIssuesBeforeTheLastPage_IsAFailedRead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(new { project_id = 101, iid = 7, title = "Close many", state = "opened" }),
            MergeRequest + "/closes_issues" => request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                ? Page("3")
                : Page("2", Issue(1001, 1)),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
        Assert.Equal(2, this._requests.Count(request => request.Uri.StartsWith(MergeRequest + "/closes_issues", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReadOverviewAsync_NetworkErrorOnTheClosedIssues_IsAFailedRead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(new { project_id = 101, iid = 7, title = "Close many", state = "opened" }),
            MergeRequest + "/closes_issues" => throw new HttpRequestException("The connection was reset."),
            _ => null,
        });

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadOverviewAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
    }

    // The linked items of a review stay fail-soft: a failed page of the closed issues leaves the list empty, and the
    // review goes on without them.
    [Fact]
    public async Task DiscoverLinkedItemsAsync_FailedPageOfTheClosedIssues_ReturnsNoIssueForTheReview()
    {
        this._connections.GetOperationalConnectionAsync(this._clientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitLab", Token,
                    true));
        var factory = GitLabTestHelpers.CreateHttpClientFactory(request =>
            request.RequestUri!.AbsoluteUri == ApiBase + "/user"
                ? GitLabTestHelpers.CreateJsonResponse(new { username = "propr-bot" })
                : request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : Page("2", Issue(1001, 1)));
        var provider = new GitLabLinkedItemProvider(
            new GitLabConnectionVerifier(this._connections, factory), factory, NullLogger<GitLabLinkedItemProvider>.Instance);

        var items = await provider.DiscoverLinkedItemsAsync(
            this._clientId, new PullRequest(HostBaseUrl, "team", "101", "repo", 7, 1, "Close many", null, "feature", "main", []));

        Assert.Empty(items);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, PullRequestViewReadFailure.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestViewReadFailure.Refused)]
    public async Task ReadConversationAsync_FailedAnswer_RaisesTheMatchingFailure(HttpStatusCode status, PullRequestViewReadFailure expected)
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequest + "/discussions"
            ? new HttpResponseMessage(status)
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(expected, exception.Failure);
    }

    // A long-running merge request can hold more than 30 pages of discussions, because every system note is one. The
    // view reads them all, past the 30 pages that the other readers of GitLab collections allow.
    [Fact]
    public async Task ReadConversationAsync_MoreThanThirtyPagesOfDiscussions_ReadsEveryPage()
    {
        var sut = this.CreateReader(request =>
        {
            if (request.RequestUri!.GetLeftPart(UriPartial.Path) != MergeRequest + "/discussions")
            {
                return null;
            }

            var page = int.Parse(request.RequestUri.Query.Split("page=")[^1], System.Globalization.CultureInfo.InvariantCulture);
            return Page(
                page < 35 ? (page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty,
                new { id = $"d-{page}", individual_note = true, notes = new[] { Note(page, "alice", $"Comment {page}") } });
        });

        var conversation = await sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None);

        Assert.Equal(35, conversation.Threads.Count);
    }

    // GitLab or a proxy can answer 200 with the JSON value null. That is no empty conversation, so the read fails.
    [Fact]
    public async Task ReadConversationAsync_NullDiscussionPayload_IsAFailedRead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == MergeRequest + "/discussions"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", System.Text.Encoding.UTF8, "application/json") }
            : null);

        var exception = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            sut.ReadConversationAsync(this.Target(), ThreadOwnershipResolver.None, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, exception.Failure);
    }

    // An issue of another project can have the internal identifier of an issue of the own project. It gets its full
    // reference as key, and the detail and discussion lookups read it in its own project. The issue of the own project
    // keeps its internal identifier as key.
    [Fact]
    public async Task ReadOverviewAsync_IssueOfAnotherProject_HasAKeyThatNamesItsProject_AndIsLookedUpThere()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(new { project_id = 101, iid = 7, title = "Close two", state = "opened" }),
            MergeRequest + "/closes_issues" => GitLabTestHelpers.CreateJsonResponse(
                new object[]
                {
                    new { id = 5001, project_id = 101, iid = 3, title = "Own", state = "opened", references = new { full = "team/repo#3" } },
                    new { id = 5002, project_id = 202, iid = 3, title = "Other", state = "closed", references = new { full = "team/other#3" } },
                }),
            _ => null,
        });

        var overview = await sut.ReadOverviewAsync(this.Target(), CancellationToken.None);

        Assert.Equal(new[] { "3", "team/other#3" }, overview.LinkedItems.Select(item => item.Key));

        var lookups = new List<string>();
        var provider = this.CreateLinkedItemProvider(lookups);
        var pullRequest = new PullRequest(HostBaseUrl, "team", "101", "repo", 7, 1, "Close two", null, "feature", "main", []);

        var details = await provider.GetItemDetailsAsync(this._clientId, pullRequest, "team/other#3");
        await provider.GetItemDiscussionAsync(this._clientId, pullRequest, "team/other#3");
        await provider.GetItemDetailsAsync(this._clientId, pullRequest, "3");

        Assert.Equal("Other", details!.Title);
        Assert.Contains("/api/v4/projects/team%2Fother/issues/3", lookups);
        Assert.Contains("/api/v4/projects/team%2Fother/issues/3/notes", lookups);
        Assert.Contains("/api/v4/projects/101/issues/3", lookups);
    }

    // The review tools pass keys that the model chooses. A key of another project that the merge request does not
    // close is refused like an unknown issue, and ProPR sends no request to that project.
    [Fact]
    public async Task LookupsOfAnIssueOfAnotherProjectThatTheMergeRequestDoesNotClose_AreRefusedWithoutARequestToThatProject()
    {
        var lookups = new List<string>();
        var provider = this.CreateLinkedItemProvider(lookups);
        var pullRequest = new PullRequest(HostBaseUrl, "team", "101", "repo", 7, 1, "Close two", null, "feature", "main", []);

        var details = await provider.GetItemDetailsAsync(this._clientId, pullRequest, "private/other#3");
        var discussion = await provider.GetItemDiscussionAsync(this._clientId, pullRequest, "private/other#3");
        var related = await provider.ResolveRelatedLinkAsync(this._clientId, pullRequest, "999#3");

        Assert.Null(details);
        Assert.Empty(discussion);
        Assert.Null(related);
        Assert.DoesNotContain(lookups, path => path.Contains("/projects/private%2Fother/", StringComparison.Ordinal));
        Assert.DoesNotContain(lookups, path => path.Contains("/projects/999/", StringComparison.Ordinal));
    }

    // With a project path as repository, an issue without a full reference cannot be compared with the project of the
    // merge request, so its key keeps the numeric project identifier, and a lookup reads the issue in that project.
    [Fact]
    public async Task IssueWithoutAReference_ForAProjectPath_KeepsItsProjectIdentifierInTheKey()
    {
        var lookups = new List<string>();
        var provider = this.CreateLinkedItemProvider(
            lookups,
            new { id = 5002, project_id = 202, iid = 3, title = "Other", state = "closed" });
        var pullRequest = new PullRequest(HostBaseUrl, "team", "team/repo", "repo", 7, 1, "Close one", null, "feature", "main", []);

        var items = await provider.DiscoverLinkedItemsAsync(this._clientId, pullRequest);
        var details = await provider.GetItemDetailsAsync(this._clientId, pullRequest, "202#3");

        Assert.Equal("202#3", Assert.Single(items).ProviderKey);
        Assert.Equal("Other", details!.Title);
        Assert.Contains("/api/v4/projects/202/issues/3", lookups);
    }

    // The change listing holds the diff of every file. A renamed file names its old path in the diff headers, the line
    // counts come from the diff, and a diff that GitLab reports as too large or collapsed is unavailable with the reason.
    // The diff version of a file is a SHA-256 of its diff, and a file without a diff has none.
    [Fact]
    public async Task ReadChangesAsync_MapsTheChangeListingWithRenamesAndDiffsThatGitLabLeftOut()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/changes"
            ? GitLabTestHelpers.CreateJsonResponse(ChangeListing(overflow: false))
            : null);

        var changes = await sut.ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), changes.Revision);
        Assert.Equal(
        [
            new PullRequestViewChangedFile("lib/parser.rb", null, ChangeType.Edit, 1, 1, Sha256("@@ -1 +1 @@\n-a\n+b\n")),
            new PullRequestViewChangedFile("lib/reader.rb", "lib/old_reader.rb", ChangeType.Rename, 1, 1, Sha256("@@ -1 +1 @@\n-x\n+y\n")),
            new PullRequestViewChangedFile("lib/legacy.rb", null, ChangeType.Delete, 0, 2, Sha256("@@ -1,2 +0,0 @@\n-a\n-b\n")),
            new PullRequestViewChangedFile("db/dump.sql", null, ChangeType.Add),
            new PullRequestViewChangedFile("lib/generated.rb", null, ChangeType.Edit),
        ], changes.Files);
        Assert.Equal("--- a/lib/old_reader.rb\n+++ b/lib/reader.rb\n@@ -1 +1 @@\n-x\n+y\n", changes.Diffs[1].UnifiedDiff);
        Assert.Equal(FileDiffAvailability.ProviderUnavailable, changes.Diffs[3].Availability);
        Assert.Contains("too large", changes.Diffs[3].Message, StringComparison.Ordinal);
        Assert.Contains("collapsed", changes.Diffs[4].Message, StringComparison.Ordinal);
    }

    // GitLab leaves files out of the listing past the diff limits of the host and sets the overflow flag. The read fails
    // with a message, so the page does not show part of the changes as all of them.
    [Fact]
    public async Task ReadChangesAsync_ListingThatOverflows_FailsWithAMessage()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/changes"
            ? GitLabTestHelpers.CreateJsonResponse(ChangeListing(overflow: true))
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadChangesAsync(this.Target(), null, CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Equal("GitLab returned only part of the changes of merge request !7, because they exceed the diff limits of the host.", failure.Message);
    }

    // GitLab compares from the merge base unless straight is set, so the reader asks for the direct comparison of the
    // reviewed head with the head, which stays right after a rebase or a force push.
    [Fact]
    public async Task ReadChangesAsync_WithAComparison_ComparesTheReviewedHeadWithTheHead()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            MergeRequest => GitLabTestHelpers.CreateJsonResponse(
                new { project_id = 101, iid = 7, sha = "head-sha", diff_refs = new { base_sha = "base-sha", head_sha = "head-sha" } }),
            ApiBase + "/projects/101/repository/compare" when request.RequestUri!.Query == $"?from={Reviewed}&to=head-sha&straight=true" =>
                GitLabTestHelpers.CreateJsonResponse(new { diffs = new[] { Change("lib/parser.rb", diff: "@@ -1 +1 @@\n-a\n+b\n") }, compare_timeout = false }),
            _ => null,
        });

        var changes = await sut.ReadChangesAsync(this.Target(), Reviewed, CancellationToken.None);

        Assert.Equal("lib/parser.rb", Assert.Single(changes.Files).Path);
        Assert.Equal(new PullRequestViewRevision("head-sha", "base-sha"), changes.Revision);
        Assert.DoesNotContain(this._requests, request => request.Uri.EndsWith("/changes", StringComparison.Ordinal));
    }

    // An empty diff without a flag of GitLab leaves the content of the file unknown, so its diff is unavailable. A renamed
    // file with an empty diff kept its content, and its diff has the file headers and no hunk.
    [Fact]
    public async Task ReadChangesAsync_EmptyDiff_IsUnavailableUnlessTheFileWasOnlyRenamed()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/changes"
            ? GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    project_id = 101,
                    sha = "head-sha",
                    diff_refs = new { base_sha = "base-sha", head_sha = "head-sha" },
                    overflow = false,
                    changes = new[] { Change("lib/parser.rb"), Change("lib/reader.rb", "lib/old_reader.rb", renamed: true) },
                })
            : null);

        var changes = await sut.ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, changes.Diffs[0].Availability);
        Assert.Equal("GitLab returns no diff for this file.", changes.Diffs[0].Message);
        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[1].Availability);
        Assert.Equal("--- a/lib/old_reader.rb\n+++ b/lib/reader.rb\n", changes.Diffs[1].UnifiedDiff);
    }

    // A new or a deleted file for which GitLab returns an empty diff and neither the too-large nor the collapsed flag is
    // empty, such as an __init__.rb or a .gitkeep, and its diff has the file headers and no hunk.
    [Fact]
    public async Task ReadChangesAsync_NewOrDeletedEmptyFile_HasTheHeadersWithoutHunks()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/changes"
            ? GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    project_id = 101,
                    sha = "head-sha",
                    diff_refs = new { base_sha = "base-sha", head_sha = "head-sha" },
                    overflow = false,
                    changes = new[] { Change("lib/__init__.rb", added: true), Change("log/.gitkeep", deleted: true) },
                })
            : null);

        var changes = await sut.ReadChangesAsync(this.Target(), null, CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[0].Availability);
        Assert.Equal("--- a/lib/__init__.rb\n+++ b/lib/__init__.rb\n", changes.Diffs[0].UnifiedDiff);
        Assert.Equal(FileDiffAvailability.Available, changes.Diffs[1].Availability);
        Assert.Equal("--- a/log/.gitkeep\n+++ b/log/.gitkeep\n", changes.Diffs[1].UnifiedDiff);
    }

    private static string Sha256(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static object ChangeListing(bool overflow) => new
    {
        project_id = 101,
        sha = "head-sha",
        diff_refs = new { base_sha = "base-sha", head_sha = "head-sha" },
        overflow,
        changes = new[]
        {
            Change("lib/parser.rb", diff: "@@ -1 +1 @@\n-a\n+b\n"),
            Change("lib/reader.rb", "lib/old_reader.rb", renamed: true, diff: "@@ -1 +1 @@\n-x\n+y\n"),
            Change("lib/legacy.rb", deleted: true, diff: "@@ -1,2 +0,0 @@\n-a\n-b\n"),
            Change("db/dump.sql", added: true, tooLarge: true),
            Change("lib/generated.rb", collapsed: true),
        },
    };

    private static object Change(
        string path,
        string? oldPath = null,
        bool added = false,
        bool deleted = false,
        bool renamed = false,
        bool tooLarge = false,
        bool collapsed = false,
        string diff = "") => new
    {
        old_path = oldPath ?? path,
        new_path = path,
        new_file = added,
        deleted_file = deleted,
        renamed_file = renamed,
        too_large = tooLarge,
        collapsed,
        diff,
    };

    // GitLab lists the commits of a merge request newest first, with the first line of the message as title.
    [Fact]
    public async Task ReadRevisionsAsync_ListsTheCommitsOfTheMergeRequestNewestFirst()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/commits?per_page=100&page=1"
            ? GitLabTestHelpers.CreateJsonResponse(
                new object[]
                {
                    new
                    {
                        id = "c2", title = "Apply the discount", message = "Apply the discount\n\nThe rate is 15 percent.", author_name = "Alice",
                        committed_date = "2026-12-01T10:00:00Z",
                    },
                    new { id = "c1", title = "", message = "Start\n", author_name = "Bob", committed_date = "2026-12-01T09:00:00Z" },
                })
            : null);

        var revisions = await sut.ReadRevisionsAsync(this.Target(), CancellationToken.None);

        Assert.Equal(["c2", "c1"], revisions.Revisions.Select(revision => revision.HeadSha));
        Assert.Equal(["Apply the discount", "Start"], revisions.Revisions.Select(revision => revision.Title));
        Assert.Equal("Alice", revisions.Revisions[0].Author);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), revisions.Revisions[0].CreatedAt);
        Assert.False(revisions.Truncated);
    }

    private GitLabPullRequestViewReader CreateReader(Func<HttpRequestMessage, HttpResponseMessage?> responder)
    {
        var factory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            this._requests.Add(
                (request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues("PRIVATE-TOKEN", out var values) ? values.Single() : null));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return this._userResponse?.Invoke() ?? GitLabTestHelpers.CreateJsonResponse(new { username = "propr-bot" });
            }

            return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var verifier = new GitLabConnectionVerifier(this._connections, factory);
        return new GitLabPullRequestViewReader(
            verifier, factory, new GitLabLinkedItemProvider(verifier, factory, NullLogger<GitLabLinkedItemProvider>.Instance));
    }

    // A linked item provider for the lookups of the review tools. GitLab answers the closed issues of the merge request
    // with the given issues, every issue lookup with the issue of project 202, and every notes lookup with no note.
    private GitLabLinkedItemProvider CreateLinkedItemProvider(List<string> lookups, params object[] closed)
    {
        this._connections.GetOperationalConnectionAsync(this._clientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitLab", Token,
                    true));
        var closedIssues = closed.Length > 0
            ? closed
            : new object[]
            {
                new { id = 5001, project_id = 101, iid = 3, title = "Own", state = "opened", references = new { full = "team/repo#3" } },
                new { id = 5002, project_id = 202, iid = 3, title = "Other", state = "closed", references = new { full = "team/other#3" } },
            };
        var factory = GitLabTestHelpers.CreateHttpClientFactory(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            lookups.Add(path);
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = "propr-bot" });
            }

            if (path.EndsWith("/closes_issues", StringComparison.Ordinal))
            {
                return GitLabTestHelpers.CreateJsonResponse(closedIssues);
            }

            return path.EndsWith("/notes", StringComparison.Ordinal)
                ? GitLabTestHelpers.CreateJsonResponse(Array.Empty<object>())
                : GitLabTestHelpers.CreateJsonResponse(new { id = 5002, project_id = 202, iid = 3, title = "Other", state = "closed" });
        });
        return new GitLabLinkedItemProvider(new GitLabConnectionVerifier(this._connections, factory), factory, NullLogger<GitLabLinkedItemProvider>.Instance);
    }

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitLab, HostBaseUrl, HostBaseUrl, "team", "101", 7);

    private static object Issue(long id, int iid) => new
    {
        id,
        iid,
        title = $"Issue {iid}",
        description = "",
        state = "opened",
        web_url = $"https://gitlab.example.com/team/repo/-/issues/{iid}",
    };

    private static HttpResponseMessage Page(string nextPage, params object[] discussions)
    {
        var response = GitLabTestHelpers.CreateJsonResponse(discussions);
        response.Headers.TryAddWithoutValidation("X-Next-Page", nextPage);
        return response;
    }

    private static object Note(
        long id,
        string login,
        string body,
        bool system = false,
        bool resolvable = false,
        bool resolved = false,
        object? position = null,
        string updatedAt = "2026-11-02T09:00:00Z") =>
        new
        {
            id,
            body,
            author = new { username = login, name = char.ToUpperInvariant(login[0]) + login[1..] + " Example" },
            created_at = "2026-11-02T09:00:00Z",
            updated_at = updatedAt,
            system,
            resolvable,
            resolved,
            position,
        };
}
