// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewPullRequestSourceTests
{
    private readonly IPullRequestFetcher fetcher = Substitute.For<IPullRequestFetcher>();
    private readonly IReviewRepositoryWorkspaceManager workspaces = Substitute.For<IReviewRepositoryWorkspaceManager>();
    private readonly IReviewJobExecutionStore jobs = Substitute.For<IReviewJobExecutionStore>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);

    [Fact]
    public async Task PrepareWorkspace_PreparesFromTheBranchesOfThePullRequestWithTheSizeBound()
    {
        var revision = new ReviewRevision("head-sha", "base-sha", null, "3", null);
        this.job.SetReviewRevision(revision);
        this.fetcher.FetchRefAsync("https://dev.azure.com/org", "proj", "repo", 7, this.job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new PullRequestRef("feature", "main", PrStatus.Active));
        var prepared = new ReviewRepositoryWorkspacePreparationResult(null, null);
        this.workspaces.PrepareAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>()).Returns(prepared);

        var result = await this.Source().PrepareWorkspaceAsync(this.job, new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 250), CancellationToken.None);

        Assert.Same(prepared, result);
        await this.workspaces.Received(1).PrepareAsync(
            Arg.Is<ReviewRepositoryWorkspaceRequest>(request =>
                request.JobId == this.job.Id && request.ClientId == this.job.ClientId && request.PullRequestNumber == 7
                && request.Provider == this.job.Provider && request.ProviderScopePath == "https://dev.azure.com/org"
                && request.Repository == this.job.CodeReviewReference.Repository
                && request.SourceBranch == "feature" && request.TargetBranch == "main" && request.ReviewRevision == revision
                && request.MaxRepositoryMegabytes == 250),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrepareWorkspace_RequiresARevision()
    {
        this.fetcher.FetchRefAsync(default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(new PullRequestRef("feature", "main", PrStatus.Active));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.Source().PrepareWorkspaceAsync(this.job, ReviewAdmissionPolicy.None, CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_ReturnsAnActivePullRequestAndRecordsItsAuthor()
    {
        var author = new PullRequestAuthor(this.job.ProviderHost, "author-1", "dev");
        var pr = PullRequest(PrStatus.Active, author);
        var workspace = Substitute.For<IReviewRepositoryWorkspace>();
        this.fetcher.FetchAsync(
                "https://dev.azure.com/org", "proj", "repo", 7, 3, 2, this.job.ClientId, Arg.Any<CancellationToken>(), null, workspace,
                Arg.Is<IReadOnlyCollection<string>?>(paths => paths != null && paths.Single() == "src/failed.cs"))
            .Returns(pr);

        var fetched = await this.Source().FetchAsync(this.job, 2, null, workspace, ["src/failed.cs"], CancellationToken.None);

        Assert.Same(pr, fetched);
        await this.jobs.Received(1).UpdatePullRequestAuthorAsync(this.job.Id, author, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Fetch_RecordsNoAuthorForAPullRequestThatNamesNone()
    {
        var pr = PullRequest(PrStatus.Active, null);
        this.fetcher.FetchAsync(default!, default!, default!, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(pr);

        var fetched = await this.Source().FetchAsync(this.job, null, null, null, [], CancellationToken.None);

        Assert.Same(pr, fetched);
        await this.jobs.DidNotReceiveWithAnyArgs().UpdatePullRequestAuthorAsync(default, default!, default);
    }

    [Fact]
    public async Task Fetch_PassesNoAdditionalPathsAndKeepsAFailedAuthorWriteFromTheReview()
    {
        var pr = PullRequest(PrStatus.Active, new PullRequestAuthor(this.job.ProviderHost, "author-1"));
        this.fetcher.FetchAsync(default!, default!, default!, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(pr);
        this.jobs.UpdatePullRequestAuthorAsync(default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down"));

        var fetched = await this.Source().FetchAsync(this.job, null, null, null, [], CancellationToken.None);

        Assert.Same(pr, fetched);
        await this.jobs.Received(1).UpdatePullRequestAuthorAsync(this.job.Id, pr.Author!, Arg.Any<CancellationToken>());
        await this.fetcher.Received(1).FetchAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), 7, 3, null, this.job.ClientId, Arg.Any<CancellationToken>(), null, null, null);
    }

    [Fact]
    public async Task Fetch_PassesOnACancelledAuthorWrite()
    {
        this.fetcher.FetchAsync(default!, default!, default!, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(PullRequest(PrStatus.Active, new PullRequestAuthor(this.job.ProviderHost, "author-1")));
        this.jobs.UpdatePullRequestAuthorAsync(default, default!, default).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => this.Source().FetchAsync(this.job, null, null, null, [], CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_CancelsTheJobOfAnAbandonedPullRequest()
    {
        this.fetcher.FetchAsync(default!, default!, default!, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(PullRequest(PrStatus.Abandoned, null));

        Assert.Null(await this.Source().FetchAsync(this.job, null, null, null, [], CancellationToken.None));

        await this.jobs.Received(1).SetCancelledAsync(this.job.Id, Arg.Any<CancellationToken>());
        await this.jobs.DidNotReceiveWithAnyArgs().SetFailedAsync(default, default!, default);
    }

    [Fact]
    public async Task Fetch_FailsTheJobOfACompletedPullRequest()
    {
        this.fetcher.FetchAsync(default!, default!, default!, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(PullRequest(PrStatus.Completed, null));

        Assert.Null(await this.Source().FetchAsync(this.job, null, null, null, [], CancellationToken.None));

        await this.jobs.Received(1).SetFailedAsync(this.job.Id, "PR was closed or abandoned before review could begin", Arg.Any<CancellationToken>());
        await this.jobs.DidNotReceiveWithAnyArgs().SetCancelledAsync(default, default);
        await this.jobs.DidNotReceiveWithAnyArgs().UpdatePullRequestAuthorAsync(default, default!, default);
    }

    private static PullRequest PullRequest(PrStatus status, PullRequestAuthor? author)
    {
        return new PullRequest("https://dev.azure.com/org", "proj", "repo", "repo", 7, 3, "Title", null, "feature", "main", [], status, Author: author);
    }

    private ReviewPullRequestSource Source()
    {
        return new ReviewPullRequestSource(this.fetcher, this.workspaces, this.jobs, NullLogger<ReviewPullRequestSource>.Instance);
    }
}
