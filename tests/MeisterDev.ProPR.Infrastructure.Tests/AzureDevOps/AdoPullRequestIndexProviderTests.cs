// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public sealed class AdoPullRequestIndexProviderTests
{
    private static readonly Guid BuildPolicyType = new("0609b952-1397-4640-95ec-e00a01b2c241");
    private static readonly Guid MinimumReviewersPolicyType = new("fa4e907d-c16b-4a4c-9dfa-4906e5d171dd");
    private static readonly DateTime Created = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Watermark = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly Guid _projectGuid = Guid.NewGuid();
    private readonly string _repositoryId = Guid.NewGuid().ToString("D");
    private readonly GitHttpClient _git = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/acme"), new VssCredentials());
    private readonly List<Uri> _policyRequests = [];
    private Func<int?, HttpResponseMessage> _policyPage = _ => Evaluations();

    [Fact]
    public async Task ListPullRequestsAsync_FirstPageListsActivePullRequestsWithStateAuthorBranchesAndVotes()
    {
        var open = this.PullRequest(42);
        open.Title = "Update payments";
        open.SourceRefName = "refs/heads/feature/payments";
        open.TargetRefName = "refs/heads/main";
        open.LastMergeSourceCommit = new GitCommitRef { CommitId = "head42" };
        open.CompletionQueueTime = Created.AddDays(3);
        open.CreatedBy = new IdentityRef { Id = Guid.NewGuid().ToString(), UniqueName = "ann@example.com", DisplayName = "Ann" };
        open.Repository.Name = "payments";
        open.Reviewers =
        [
            Reviewer("approver", 10, true),
            Reviewer("suggester", 5, false),
            Reviewer("waiting", -5, false),
            Reviewer("rejecter", -10, true),
            Reviewer("silent", 0, false),
            new IdentityRefWithVote { Id = "", DisplayName = "No identifier", Vote = 10 },
        ];
        var draft = this.PullRequest(43);
        draft.IsDraft = true;
        draft.CreationDate = Created.AddDays(1);
        var foreign = this.PullRequest(44);
        foreign.Repository = new GitRepository { Id = Guid.NewGuid() };
        this.StubList((_, _) => [draft, open, foreign]);

        var page = await this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        await this._git.Received(1).GetPullRequestsAsync(
            "project", this._repositoryId,
            Arg.Is<GitPullRequestSearchCriteria>(criteria =>
                criteria.Status == PullRequestStatus.Active && criteria.MinTime == null && criteria.QueryTimeRangeType == null),
            null, null, 100, null, Arg.Any<CancellationToken>());
        Assert.Equal("closed:0", page.Continuation);
        Assert.Equal([42, 43], page.Items.Select(item => item.Number));

        var item = page.Items[0];
        Assert.Equal("42", item.ExternalId);
        Assert.Equal("Update payments", item.Title);
        Assert.Equal(CodeReviewState.Open, item.State);
        Assert.Equal(new PullRequestIndexPerson("ann@example.com", "Ann"), item.Author);
        Assert.Equal(new DateTimeOffset(Created), item.CreatedAt);
        Assert.Equal(new DateTimeOffset(Created.AddDays(3)), item.UpdatedAt);
        Assert.Null(item.ClosedAt);
        Assert.Equal("feature/payments", item.SourceBranch);
        Assert.Equal("main", item.TargetBranch);
        Assert.Equal("head42", item.HeadSha);
        Assert.Null(item.ProviderRevisionId);
        Assert.Equal("https://dev.azure.com/acme/project/_git/payments/pullrequest/42", item.WebUrl);
        Assert.Equal(
        [
            new PullRequestIndexReviewer(new("approver@example.com", "approver"), PullRequestVote.Approved, true),
            new PullRequestIndexReviewer(new("suggester@example.com", "suggester"), PullRequestVote.ApprovedWithSuggestions, false),
            new PullRequestIndexReviewer(new("waiting@example.com", "waiting"), PullRequestVote.WaitingForAuthor, false),
            new PullRequestIndexReviewer(new("rejecter@example.com", "rejecter"), PullRequestVote.ChangesRequested, true),
            new PullRequestIndexReviewer(new("silent@example.com", "silent"), PullRequestVote.None, false),
        ], item.Reviewers);

        var draftItem = page.Items[1];
        Assert.Equal(CodeReviewState.Draft, draftItem.State);
        Assert.Equal(new DateTimeOffset(Created.AddDays(1)), draftItem.UpdatedAt);
        Assert.NotNull(draftItem.Reviewers);
        Assert.Empty(draftItem.Reviewers);
    }

    [Fact]
    public async Task ListPullRequestsAsync_ClosedPhaseMapsMergedAndClosedSinceTheWatermark()
    {
        var merged = this.PullRequest(10);
        merged.Status = PullRequestStatus.Completed;
        merged.ClosedDate = new DateTime(2026, 11, 25, 9, 30, 0, DateTimeKind.Utc);
        var abandoned = this.PullRequest(11);
        abandoned.Status = PullRequestStatus.Abandoned;
        abandoned.ClosedDate = new DateTime(2026, 11, 26, 9, 30, 0, DateTimeKind.Utc);
        abandoned.IsDraft = true;
        var active = this.PullRequest(12);
        this.StubList((_, _) => [merged, abandoned, active]);

        var page = await this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, "closed:0"), CancellationToken.None);

        await this._git.Received(1).GetPullRequestsAsync(
            "project", this._repositoryId,
            Arg.Is<GitPullRequestSearchCriteria>(criteria =>
                criteria.Status == PullRequestStatus.All && criteria.MinTime == Watermark.UtcDateTime &&
                criteria.QueryTimeRangeType == PullRequestTimeRangeType.Closed),
            null, null, 100, null, Arg.Any<CancellationToken>());
        Assert.Null(page.Continuation);
        Assert.Collection(
            page.Items,
            item =>
            {
                Assert.Equal(11, item.Number);
                Assert.Equal(CodeReviewState.Closed, item.State);
                Assert.Equal(new DateTimeOffset(abandoned.ClosedDate), item.ClosedAt);
                Assert.Equal(item.ClosedAt, item.UpdatedAt);
            },
            item =>
            {
                Assert.Equal(10, item.Number);
                Assert.Equal(CodeReviewState.Merged, item.State);
                Assert.Equal(new DateTimeOffset(merged.ClosedDate), item.ClosedAt);
                Assert.Equal(item.ClosedAt, item.UpdatedAt);
            });
    }

    [Fact]
    public async Task ListPullRequestsAsync_ReadsEveryActivePageThenTheClosedPagesUntilAShortPage()
    {
        this.StubList((criteria, skip) =>
        {
            var closed = criteria.Status == PullRequestStatus.All;
            var count = (closed, skip ?? 0) switch
            {
                (false, 0) => 100,
                (false, 100) => 30,
                (true, 0) => 100,
                (true, 100) => 5,
                _ => throw new InvalidOperationException("Unexpected page."),
            };
            return Enumerable.Range((closed ? 1000 : 0) + (skip ?? 0) + 1, count).Select(number =>
            {
                var row = this.PullRequest(number);
                if (closed)
                {
                    row.Status = PullRequestStatus.Completed;
                    row.ClosedDate = Watermark.UtcDateTime.AddHours(number);
                }

                return row;
            }).ToList();
        });
        var sut = this.CreateProvider();
        var continuations = new List<string?>();
        var numbers = new List<int>();
        string? continuation = null;
        do
        {
            var page = await sut.ListPullRequestsAsync(
                this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, continuation), CancellationToken.None);
            numbers.AddRange(page.Items.Select(item => item.Number));
            continuation = page.Continuation;
            continuations.Add(continuation);
        } while (continuation is not null);

        Assert.Equal(["active:100", "closed:0", "closed:100", null], continuations);
        Assert.Equal(235, numbers.Distinct().Count());
        await this._git.Received(1).GetPullRequestsAsync(
            "project", this._repositoryId, Arg.Is<GitPullRequestSearchCriteria>(criteria => criteria.Status == PullRequestStatus.Active),
            null, 100, 100, null, Arg.Any<CancellationToken>());
        await this._git.Received(1).GetPullRequestsAsync(
            "project", this._repositoryId, Arg.Is<GitPullRequestSearchCriteria>(criteria => criteria.Status == PullRequestStatus.All),
            null, 100, 100, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListPullRequestsAsync_OpenOnlyReadsEveryActivePageAndNoClosedPage()
    {
        this.StubList((_, skip) => Enumerable.Range((skip ?? 0) + 1, skip is null ? 100 : 20).Select(this.PullRequest).ToList());
        var sut = this.CreateProvider();

        var first = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(DateTimeOffset.UtcNow, null, true), CancellationToken.None);
        var second = await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(DateTimeOffset.UtcNow, first.Continuation, true),
            CancellationToken.None);

        Assert.Equal("active:100", first.Continuation);
        Assert.Null(second.Continuation);
        Assert.Equal(120, first.Items.Concat(second.Items).Select(item => item.Number).Distinct().Count());
        await this._git.DidNotReceive().GetPullRequestsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Is<GitPullRequestSearchCriteria>(criteria => criteria.Status != PullRequestStatus.Active),
            Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(DateTimeOffset.UtcNow, "closed:0", true),
            CancellationToken.None));
    }

    [Fact]
    public async Task ListPullRequestsAsync_WholeHistoryAsksForClosedPullRequestsWithoutATimeFilter()
    {
        this.StubList((_, _) => []);

        var page = await this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(DateTimeOffset.MinValue, "closed:0"),
            CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Null(page.Continuation);
        await this._git.Received(1).GetPullRequestsAsync(
            "project", this._repositoryId,
            Arg.Is<GitPullRequestSearchCriteria>(criteria =>
                criteria.Status == PullRequestStatus.All && criteria.MinTime == null && criteria.QueryTimeRangeType == null),
            null, null, 100, null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, "active", null)]
    [InlineData("active:200", "active", "200")]
    [InlineData("closed:100", "all", "100")]
    public async Task ListPullRequestsAsync_SendsThePhaseAndOffsetInTheQuery(string? continuation, string status, string? skip)
    {
        var requests = new List<Uri>();
        using var git = RecordingGitClient(requests);
        var sut = this.CreateProvider();
        sut.GitClientResolver = (_, _, _) => Task.FromResult(git);

        await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, continuation), CancellationToken.None);

        var request = Assert.Single(requests);
        Assert.Equal($"/acme/project/_apis/git/repositories/{this._repositoryId}/pullRequests", request.AbsolutePath);
        var query = Query(request);
        Assert.Equal(status, query["searchCriteria[status]"], ignoreCase: true);
        Assert.Equal("100", query["$top"]);
        Assert.Equal(skip, query.GetValueOrDefault("$skip"));
        if (status == "all")
        {
            Assert.Equal("closed", query["searchCriteria[queryTimeRangeType]"], ignoreCase: true);
            Assert.Equal(
                Watermark.UtcDateTime,
                DateTime.Parse(
                    query["searchCriteria[minTime]"], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal));
        }
        else
        {
            Assert.DoesNotContain("searchCriteria[minTime]", query.Keys);
            Assert.DoesNotContain("searchCriteria[queryTimeRangeType]", query.Keys);
        }
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("active:50")]
    [InlineData("pending:0")]
    [InlineData("active:-100")]
    [InlineData("active:0100")]
    [InlineData("closed:100:1")]
    public async Task ListPullRequestsAsync_RejectsAnInvalidContinuationWithoutARequest(string continuation)
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, continuation), CancellationToken.None));

        Assert.Equal("The pull request index continuation is invalid.", failure.Message);
        await this._git.DidNotReceiveWithAnyArgs().GetPullRequestsAsync(
            default(string)!, default(string)!, default!, default, default, default, default!, default);
    }

    [Fact]
    public async Task ListPullRequestsAsync_RejectsAPageWithAnInvalidPullRequest()
    {
        this.StubList((_, _) => [this.PullRequest(42), this.PullRequest(0)]);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));

        Assert.Equal("The provider could not list pull requests.", failure.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ListPullRequestsAsync_RefusedRequestSurfacesAsReviewDiscoveryReportsIt(HttpStatusCode status)
    {
        using var git = SyntheticAdoReadClient.Create(status, false, status == HttpStatusCode.TooManyRequests ? "retry" : null);
        var sut = this.CreateProvider();
        sut.GitClientResolver = (_, _, _) => Task.FromResult(git);
        var operation = () => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        switch (status)
        {
            case HttpStatusCode.TooManyRequests:
                var throttled = await Assert.ThrowsAsync<ProviderThrottledException>(operation);
                Assert.Equal(TimeSpan.FromSeconds(30), throttled.RetryAfter);
                break;
            case HttpStatusCode.NotFound:
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(operation);
                Assert.Equal("The provider could not list pull requests.", failure.Message);
                break;
            default:
                var denial = await Assert.ThrowsAnyAsync<HttpRequestException>(operation);
                Assert.Equal(status, denial.StatusCode);
                Assert.DoesNotContain("Private detail", denial.Message, StringComparison.Ordinal);
                Assert.Equal(status == HttpStatusCode.Unauthorized, ProviderReadFailures.IsConnectionDenied(denial));
                break;
        }
    }

    // The client library turns an Azure DevOps error body with an unknown exception type into a VssServiceException
    // without the status code. The throttling error TF400733 is still reported as a throttle refusal, without a wait time.
    [Fact]
    public async Task ListPullRequestsAsync_ReportsTheThrottlingErrorTF400733AsAThrottleRefusal()
    {
        this._git.GetPullRequestsAsync(
                "project", this._repositoryId, Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns<Task<List<GitPullRequest>>>(_ => throw new VssServiceException(
                "TF400733: The request has been canceled: Request was blocked due to exceeding usage of resource 'Concurrency'."));

        var throttled = await Assert.ThrowsAsync<ProviderThrottledException>(() => this.CreateProvider().ListPullRequestsAsync(
            this._clientId, this.Repository(), this.Context(), new PullRequestIndexQuery(Watermark, null), CancellationToken.None));

        Assert.Null(throttled.RetryAfter);
        Assert.DoesNotContain("Concurrency", throttled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListPullRequestsAsync_UsesTheSelectedConnectionAndTheOrganizationOfTheContext()
    {
        this.StubList((_, _) => [this.PullRequest(42)]);
        var connections = this.SelectedConnection();
        var organizations = new List<string>();
        var credentials = new List<AdoConnectionCredentials>();
        var sut = this.CreateProvider(connections);
        sut.GitClientResolver = (organization, credential, _) =>
        {
            organizations.Add(organization);
            credentials.Add(credential);
            return Task.FromResult(this._git);
        };

        await sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), new ReviewDiscoveryContext(this._connectionId, "https://dev.azure.com/acme/"),
            new PullRequestIndexQuery(Watermark, null), CancellationToken.None);

        Assert.Equal(["https://dev.azure.com/acme"], organizations);
        var credential = Assert.Single(credentials);
        Assert.Equal(ScmAuthenticationKind.PersonalAccessToken, credential.AuthenticationKind);
        Assert.Equal("selected-fixture", credential.Secret);
        await connections.Received(1).GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListPullRequestsAsync_UnknownConnectionFailsBeforeAnyRequest()
    {
        var sut = this.CreateProvider();
        var called = false;
        sut.GitClientResolver = (_, _, _) =>
        {
            called = true;
            return Task.FromResult(this._git);
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ListPullRequestsAsync(
            this._clientId, this.Repository(), new ReviewDiscoveryContext(Guid.NewGuid(), "https://dev.azure.com/acme"),
            new PullRequestIndexQuery(Watermark, null), CancellationToken.None));

        Assert.False(called);
    }

    [Fact]
    public async Task GetDetailsAsync_ReusesTheListedReviewersAndReadsPoliciesAndStatuses()
    {
        var repository = this.Repository(this._projectGuid.ToString("D"));
        var reviewers = new[] { new PullRequestIndexReviewer(new("ann@example.com", "Ann"), PullRequestVote.Approved, true) };
        this._policyPage = _ => Evaluations((BuildPolicyType, "approved"));
        this.StubStatuses(repository);

        var details = await this.CreateProvider().GetDetailsAsync(this._clientId, repository, this.Context(), this.Item(reviewers), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.Succeeded, details.BuildStatus);
        Assert.Same(reviewers, details.Reviewers);
        var request = Assert.Single(this._policyRequests);
        Assert.Equal($"/acme/{this._projectGuid:D}/_apis/policy/evaluations", request.AbsolutePath);
        var query = Query(request);
        Assert.Equal($"vstfs:///CodeReview/CodeReviewId/{this._projectGuid:D}/42", query["artifactId"]);
        Assert.Equal("false", query["includeNotApplicable"], ignoreCase: true);
        Assert.Equal("100", query["$top"]);
        Assert.DoesNotContain("$skip", query.Keys);
        await this._git.Received(1).GetPullRequestStatusesAsync(repository.OwnerOrNamespace, this._repositoryId, 42, null, Arg.Any<CancellationToken>());
        await this._git.DidNotReceiveWithAnyArgs().GetPullRequestAsync(
            default(string)!, default(string)!, default, default, default, default, default, default, default!, default);
    }

    [Fact]
    public async Task GetDetailsAsync_ReadsThePullRequestWhenTheListCarriedNoReviewers()
    {
        var current = this.PullRequest(42);
        current.Repository.ProjectReference = new TeamProjectReference { Id = this._projectGuid };
        current.Reviewers = [Reviewer("rejecter", -10, true), Reviewer("approver", 10, false)];
        this._git.GetPullRequestAsync("project", this._repositoryId, 42, null, null, null, null, null, null, Arg.Any<CancellationToken>())
            .Returns(current);
        this.StubStatuses(this.Repository());

        var details = await this.CreateProvider().GetDetailsAsync(this._clientId, this.Repository(), this.Context(), this.Item(null), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.None, details.BuildStatus);
        Assert.Equal(
        [
            new PullRequestIndexReviewer(new("rejecter@example.com", "rejecter"), PullRequestVote.ChangesRequested, true),
            new PullRequestIndexReviewer(new("approver@example.com", "approver"), PullRequestVote.Approved, false),
        ], details.Reviewers);

        // The repository names its project by name, so the policy artifact takes the identifier from the pull request.
        var request = Assert.Single(this._policyRequests);
        Assert.Equal("/acme/project/_apis/policy/evaluations", request.AbsolutePath);
        Assert.Equal($"vstfs:///CodeReview/CodeReviewId/{this._projectGuid:D}/42", Query(request)["artifactId"]);
    }

    [Fact]
    public async Task GetDetailsAsync_ReadsEveryPageOfPolicyEvaluations()
    {
        var repository = this.Repository(this._projectGuid.ToString("D"));
        this._policyPage = skip => skip is null
            ? Evaluations(Enumerable.Range(0, 100).Select(_ => (BuildPolicyType, "approved")).ToArray())
            : Evaluations((BuildPolicyType, "rejected"));
        this.StubStatuses(repository);

        var details = await this.CreateProvider().GetDetailsAsync(this._clientId, repository, this.Context(), this.Item([]), CancellationToken.None);

        Assert.Equal(PullRequestBuildStatus.Failed, details.BuildStatus);
        Assert.Equal([null, "100"], this._policyRequests.Select(request => Query(request).GetValueOrDefault("$skip")));
    }

    [Theory]
    [InlineData(new string[0], new string[0], PullRequestBuildStatus.None)]
    [InlineData(new[] { "Approved" }, new string[0], PullRequestBuildStatus.Succeeded)]
    [InlineData(new[] { "Approved", "Running" }, new string[0], PullRequestBuildStatus.Pending)]
    [InlineData(new[] { "Approved", "Queued" }, new string[0], PullRequestBuildStatus.Pending)]
    [InlineData(new[] { "Approved", "Running", "Rejected" }, new string[0], PullRequestBuildStatus.Failed)]
    [InlineData(new[] { "Broken" }, new string[0], PullRequestBuildStatus.Failed)]
    [InlineData(new[] { "NotApplicable" }, new string[0], PullRequestBuildStatus.None)]
    [InlineData(new[] { "Approved", "NotApplicable" }, new string[0], PullRequestBuildStatus.Succeeded)]
    [InlineData(new[] { "ReviewersRejected" }, new string[0], PullRequestBuildStatus.None)]
    [InlineData(new string[0], new[] { "ci/build=Failed@1", "ci/build=Succeeded@2" }, PullRequestBuildStatus.Succeeded)]
    [InlineData(new string[0], new[] { "ci/build=Succeeded@1", "CI/Build=Failed@2" }, PullRequestBuildStatus.Failed)]
    [InlineData(new string[0], new[] { "ci/build=Succeeded@1", "ci/lint=Pending@1" }, PullRequestBuildStatus.Pending)]
    [InlineData(new string[0], new[] { "ci/build=Error@1" }, PullRequestBuildStatus.Failed)]
    [InlineData(new string[0], new[] { "ci/build=PartiallySucceeded@1" }, PullRequestBuildStatus.Succeeded)]
    [InlineData(new string[0], new[] { "ci/build=NotApplicable@1", "ci/other=NotSet@1" }, PullRequestBuildStatus.None)]
    [InlineData(new string[0], new[] { "ci/build=Succeeded@1", "ci/skipped=NotApplicable@2" }, PullRequestBuildStatus.Succeeded)]
    [InlineData(new[] { "Approved" }, new[] { "ci/lint=Failed@1" }, PullRequestBuildStatus.Failed)]
    [InlineData(new[] { "Running" }, new[] { "ci/lint=Succeeded@1" }, PullRequestBuildStatus.Pending)]
    [InlineData(new[] { "Rejected" }, new[] { "ci/lint=Pending@1" }, PullRequestBuildStatus.Failed)]
    public async Task GetDetailsAsync_CombinesBuildPoliciesAndStatuses(string[] policies, string[] statuses, PullRequestBuildStatus expected)
    {
        var repository = this.Repository(this._projectGuid.ToString("D"));
        this._policyPage = _ => Evaluations(
            policies.Select(policy => policy == "ReviewersRejected"
                ? (MinimumReviewersPolicyType, "rejected")
                : (BuildPolicyType, JsonNamingPolicy.CamelCase.ConvertName(policy))).ToArray());
        this.StubStatuses(repository, statuses.Select((status, index) => Status(index + 1, status)).ToArray());

        var details = await this.CreateProvider().GetDetailsAsync(this._clientId, repository, this.Context(), this.Item([]), CancellationToken.None);

        Assert.Equal(expected, details.BuildStatus);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task GetDetailsAsync_RefusedRequestSurfacesAsReviewDiscoveryReportsIt(HttpStatusCode status)
    {
        var repository = this.Repository(this._projectGuid.ToString("D"));
        this.StubStatuses(repository);
        this._policyPage = _ =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"message\":\"Private detail\"}", Encoding.UTF8, "application/json"),
            };
            if (status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            }

            return response;
        };
        var operation = () => this.CreateProvider().GetDetailsAsync(this._clientId, repository, this.Context(), this.Item([]), CancellationToken.None);

        switch (status)
        {
            case HttpStatusCode.TooManyRequests:
                var throttled = await Assert.ThrowsAsync<ProviderThrottledException>(operation);
                Assert.Equal(TimeSpan.FromSeconds(30), throttled.RetryAfter);
                break;
            case HttpStatusCode.NotFound:
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(operation);
                Assert.Equal("The provider could not read the pull request details.", failure.Message);
                break;
            default:
                var denial = await Assert.ThrowsAnyAsync<HttpRequestException>(operation);
                Assert.Equal(status, denial.StatusCode);
                Assert.DoesNotContain("Private detail", denial.Message, StringComparison.Ordinal);
                break;
        }
    }

    private static IdentityRefWithVote Reviewer(string name, short vote, bool required) => new()
    {
        Id = Guid.NewGuid().ToString(), UniqueName = $"{name}@example.com", DisplayName = name, Vote = vote, IsRequired = required,
    };

    /// <summary>A policy evaluation list as Azure DevOps returns it, with one record per policy type and status.</summary>
    private static HttpResponseMessage Evaluations(params (Guid Type, string Status)[] records) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(
                new
                {
                    count = records.Length,
                    value = records.Select(record => new
                    {
                        evaluationId = Guid.NewGuid(),
                        status = record.Status,
                        configuration = new
                        {
                            id = 1, revision = 1, isEnabled = true, isBlocking = true, isDeleted = false, settings = new { },
                            type = new { id = record.Type },
                        },
                    }),
                }),
            Encoding.UTF8,
            "application/json"),
    };

    private static IReadOnlyDictionary<string, string> Query(Uri request) => request.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split('=', 2))
        .ToDictionary(part => Uri.UnescapeDataString(part[0]), part => Uri.UnescapeDataString(part[1]), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     A policy client whose requests pass the response handler of the overview connection and reach a handler that
    ///     records the address and answers with the configured page.
    /// </summary>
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
        var handler = new AdoOverviewResponseHandler
        {
            InnerHandler = new RespondingHandler(request =>
            {
                this._policyRequests.Add(request.RequestUri!);
                var skip = Query(request.RequestUri!).GetValueOrDefault("$skip");
                return this._policyPage(skip is null ? null : int.Parse(skip, System.Globalization.CultureInfo.InvariantCulture));
            }),
        };
        var client = new PolicyHttpClient(new Uri("https://dev.azure.com/acme"), handler, true);
        client.SetResourceLocations(locations);
        return client;
    }

    /// <summary>Builds a status from <c>genre/name=State@minute</c>, where the minute orders the statuses in time.</summary>
    private static GitPullRequestStatus Status(int id, string text)
    {
        var (context, rest) = (text.Split('=')[0], text.Split('=')[1]);
        var minute = int.Parse(rest.Split('@')[1], System.Globalization.CultureInfo.InvariantCulture);
        return new GitPullRequestStatus
        {
            Id = id,
            State = Enum.Parse<GitStatusState>(rest.Split('@')[0]),
            Context = new GitStatusContext { Genre = context.Split('/')[0], Name = context.Split('/')[1] },
            CreationDate = Created.AddMinutes(minute),
            UpdatedDate = Created.AddMinutes(minute),
        };
    }

    /// <summary>A client whose requests reach a handler that records the address and answers with an empty list.</summary>
    private static GitHttpClient RecordingGitClient(List<Uri> requests)
    {
        var locations = new ApiResourceLocationCollection();
        locations.AddResourceLocation(
            new()
            {
                Id = new Guid("9946fd70-0d40-406e-b686-b4744cbbcc37"), Area = "git", ResourceName = "pullRequests",
                RouteTemplate = "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}",
                ResourceVersion = 1, MinVersion = new Version(1, 0), MaxVersion = new Version(8, 0), ReleasedVersion = new Version(7, 1),
            });
        var client = new GitHttpClient(
            new Uri("https://dev.azure.com/acme"),
            new RespondingHandler(request =>
            {
                requests.Add(request.RequestUri!);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"count\":0,\"value\":[]}", Encoding.UTF8, "application/json"),
                };
            }),
            true);
        client.SetResourceLocations(locations);
        return client;
    }

    private void StubList(Func<GitPullRequestSearchCriteria, int?, List<GitPullRequest>> rows) =>
        this._git.GetPullRequestsAsync(
                "project", this._repositoryId, Arg.Any<GitPullRequestSearchCriteria>(),
                Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(call => rows(call.ArgAt<GitPullRequestSearchCriteria>(2), call.ArgAt<int?>(4)));

    private void StubStatuses(RepositoryRef repository, params GitPullRequestStatus[] statuses) =>
        this._git.GetPullRequestStatusesAsync(repository.OwnerOrNamespace, this._repositoryId, 42, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(statuses.ToList());

    private AdoPullRequestIndexProvider CreateProvider(IClientScmConnectionRepository? connections = null) => new(
        connections ?? this.SelectedConnection(), Substitute.For<IClientScmScopeRepository>(),
        new VssConnectionFactory(Substitute.For<TokenCredential>()))
    {
        GitClientResolver = (_, _, _) => Task.FromResult(this._git),
        PolicyClientResolver = (_, _, _) => Task.FromResult(this.PolicyClient()),
    };

    private IClientScmConnectionRepository SelectedConnection()
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.AzureDevOps,
                    "https://dev.azure.com/acme", ScmAuthenticationKind.PersonalAccessToken, "Selected", "selected-fixture", true));
        return connections;
    }

    private ReviewDiscoveryContext Context() => new(this._connectionId, "https://dev.azure.com/acme");

    private RepositoryRef Repository(string project = "project") => new(
        new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/acme"), this._repositoryId, project, project);

    private GitPullRequest PullRequest(int number) => new()
    {
        PullRequestId = number, Title = $"Change {number}", Status = PullRequestStatus.Active, CreationDate = Created,
        Repository = new GitRepository { Id = Guid.Parse(this._repositoryId) },
    };

    private PullRequestIndexItem Item(IReadOnlyList<PullRequestIndexReviewer>? reviewers) => new(
        42, "42", "Change 42", CodeReviewState.Open, null, Created, Created, null, "feature", "main", "head42", null, null, reviewers);

    private sealed class RespondingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
