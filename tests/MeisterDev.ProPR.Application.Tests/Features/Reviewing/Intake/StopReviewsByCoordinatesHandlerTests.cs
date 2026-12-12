// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Intake;

public sealed class StopReviewsByCoordinatesHandlerTests
{
    private static readonly Guid ClientId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid UserId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static readonly PullRequestReviewSuppressionKey Key = new(ClientId, "https://dev.azure.com/org", "project", "repo-1", 42);

    [Fact]
    public async Task HandleAsync_StopsTheActiveJobsOfThePullRequestAndPausesAtTheHeadOfTheNewest()
    {
        var older = Job(42, "older-head", Now.AddMinutes(-10));
        var newer = Job(42, "newer-head", Now.AddMinutes(-1));
        var otherPullRequest = Job(43, "other-head", Now);
        var fixture = new Fixture(older, newer, otherPullRequest);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([newer.Id, older.Id], result.StoppedJobIds);
        Assert.Equal("newer-head", result.HeadSha);
        await fixture.Jobs.Received(1).SetStoppedAsync(older.Id, Arg.Any<CancellationToken>());
        await fixture.Jobs.Received(1).SetStoppedAsync(newer.Id, Arg.Any<CancellationToken>());
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(otherPullRequest.Id, Arg.Any<CancellationToken>());
        fixture.Cancellation.Received(1).Cancel(older.Id);
        fixture.Cancellation.Received(1).Cancel(newer.Id);
        await fixture.Suppressions.Received(1).SuppressAsync(
            new PullRequestReviewSuppression(Key, "newer-head", UserId, Now),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_WithoutAnActiveJob_PausesAtTheHeadThatThePullRequestIndexRecorded()
    {
        var fixture = new Fixture();
        var sourceId = Guid.NewGuid();
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(sourceId)]);
        fixture.Index.GetEntriesAsync(sourceId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PullRequestIndexEntry> { [42] = Entry(sourceId, "indexed-head") });

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Empty(result.StoppedJobIds);
        Assert.Equal("indexed-head", result.HeadSha);
        await fixture.Suppressions.Received(1).SuppressAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression => suppression.Key == Key && suppression.HeadSha == "indexed-head"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_WhenNoHeadIsKnown_RecordsThePauseWithoutAHead()
    {
        var fixture = new Fixture();
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<PullRequestIndexSource>>(_ => throw new InvalidOperationException("index unavailable"));

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Null(result.HeadSha);
        await fixture.Suppressions.Received(1).SuppressAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression => suppression.Key == Key && suppression.HeadSha == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_AlsoStopsAnActiveJobOfTheIndexedRepositoryThatRecordedOtherCoordinates()
    {
        var listed = Job(42, "listed-head", Now.AddMinutes(-2));
        var fixture = new Fixture();
        fixture.Jobs.GetById(listed.Id).Returns(listed);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(Guid.NewGuid())]);
        fixture.Lookup.GetJobsAsync(
                ClientId,
                "repo-1",
                42,
                Arg.Is<IReadOnlyCollection<JobStatus>>(statuses => statuses.Contains(JobStatus.Pending) && statuses.Contains(JobStatus.AdmissionHeld)
                                                                                                        && !statuses.Contains(JobStatus.Completed)),
                Arg.Any<CancellationToken>())
            .Returns([Latest(listed, JobStatus.Processing, "https://dev.azure.com/")]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([listed.Id], result.StoppedJobIds);
        Assert.Equal("listed-head", result.HeadSha);
        fixture.Cancellation.Received(1).Cancel(listed.Id);
    }

    [Fact]
    public async Task HandleAsync_LeavesTheLatestJobOfAnotherHostAsItIs()
    {
        var foreign = Job(42, "foreign-head", Now.AddMinutes(-2));
        var fixture = new Fixture();
        fixture.Jobs.GetById(foreign.Id).Returns(foreign);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(Guid.NewGuid())]);
        fixture.Lookup.GetJobsAsync(ClientId, "repo-1", 42, Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
            .Returns([Latest(foreign, JobStatus.Processing, "https://azure.example.com")]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Empty(result.StoppedJobIds);
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(foreign.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(JobStatus.BudgetHeld)]
    [InlineData(JobStatus.BudgetExceeded)]
    [InlineData(JobStatus.AdmissionHeld)]
    public async Task HandleAsync_StopsAHeldJobOfThePullRequest(JobStatus status)
    {
        var held = Job(42, "held-head", Now.AddMinutes(-3));
        held.Status = status;
        var fixture = new Fixture(held);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([held.Id], result.StoppedJobIds);
        Assert.Equal("held-head", result.HeadSha);
        await fixture.Jobs.Received(1).SetStoppedAsync(held.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(JobStatus.BudgetHeld)]
    [InlineData(JobStatus.AdmissionHeld)]
    public async Task HandleAsync_StopsAHeldLatestJobThatThePullRequestListShows(JobStatus status)
    {
        var listed = Job(42, "listed-head", Now.AddMinutes(-2));
        listed.Status = status;
        var fixture = new Fixture();
        fixture.Jobs.GetById(listed.Id).Returns(listed);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(Guid.NewGuid())]);

        fixture.Lookup.GetJobsAsync(ClientId, "repo-1", 42, Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
            .Returns([Latest(listed, status, "https://dev.azure.com/")]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([listed.Id], result.StoppedJobIds);
        await fixture.Jobs.Received(1).SetStoppedAsync(listed.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_LeavesAJobThatFinishedMeanwhileAsItIs()
    {
        var finished = Job(42, "head", Now.AddMinutes(-1));
        var fixture = new Fixture(finished);
        finished.Status = JobStatus.Completed;

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Empty(result.StoppedJobIds);
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(finished.Id, Arg.Any<CancellationToken>());
        await fixture.Suppressions.Received(1).SuppressAsync(Arg.Any<PullRequestReviewSuppression>(), Arg.Any<CancellationToken>());
    }

    // The pull request moved on after the newest job was submitted: the index saw another head later than that, so the
    // pause records the head of the index.
    [Fact]
    public async Task HandleAsync_IndexSawAnotherHeadAfterTheNewestJobWasSubmitted_PausesAtTheIndexHead()
    {
        var job = Job(42, "job-head", Now.AddMinutes(-10));
        var fixture = new Fixture(job);
        fixture.IndexHead("index-head", headSeenAt: Now.AddMinutes(-1));

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([job.Id], result.StoppedJobIds);
        Assert.Equal("index-head", result.HeadSha);
        await fixture.Suppressions.Received(1).SuppressAsync(
            Arg.Is<PullRequestReviewSuppression>(suppression => suppression.HeadSha == "index-head"),
            Arg.Any<CancellationToken>());
    }

    // The job reviews a head that the index has not seen yet, because the last refresh of the index ran before the push.
    [Fact]
    public async Task HandleAsync_NewestJobReviewsAHeadNewerThanTheIndexHead_PausesAtTheJobHead()
    {
        var job = Job(42, "job-head", Now.AddMinutes(-1));
        var fixture = new Fixture(job);
        fixture.IndexHead("index-head", headSeenAt: Now.AddMinutes(-10));

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal("job-head", result.HeadSha);
    }

    [Fact]
    public async Task HandleAsync_IndexHeadWithoutTheTimeItWasSeen_PausesAtTheJobHead()
    {
        var job = Job(42, "job-head", Now.AddMinutes(-10));
        var fixture = new Fixture(job);
        fixture.IndexHead("index-head", headSeenAt: null);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal("job-head", result.HeadSha);
    }

    // An automatic pass that read no pause queues its job between the first read and the write of the pause. The second
    // read finds the job and the stop covers it.
    [Fact]
    public async Task HandleAsync_JobQueuedBeforeThePauseWasWritten_IsStoppedByTheSecondRead()
    {
        var early = Job(42, "head", Now.AddMinutes(-5));
        var late = Job(42, "head", Now.AddSeconds(-1));
        var fixture = new Fixture();
        fixture.Jobs.GetById(early.Id).Returns(early);
        fixture.Jobs.GetById(late.Id).Returns(late);
        fixture.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns(new[] { early }, new[] { early, late });

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([late.Id, early.Id], result.StoppedJobIds);
        Received.InOrder(() =>
        {
            fixture.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>());
            fixture.Suppressions.SuppressAsync(Arg.Any<PullRequestReviewSuppression>(), Arg.Any<CancellationToken>());
            fixture.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>());
            fixture.Jobs.SetStoppedAsync(late.Id, Arg.Any<CancellationToken>());
        });
    }

    // A job that an automatic pass queued before the pause can be missing when the second read fails, so the request
    // fails after the jobs of the first read are stopped, and the user can repeat the stop.
    [Fact]
    public async Task HandleAsync_WhenTheSecondReadFails_StopsTheJobsOfTheFirstReadAndThenFails()
    {
        var job = Job(42, "head", Now.AddMinutes(-5));
        var fixture = new Fixture();
        fixture.Jobs.GetById(job.Id).Returns(job);
        fixture.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
            .Returns(_ => new[] { job }, _ => throw new InvalidOperationException("database unavailable"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Handler().HandleAsync(Command()));

        Assert.Equal("database unavailable", failure.Message);
        await fixture.Jobs.Received(1).SetStoppedAsync(job.Id, Arg.Any<CancellationToken>());
        await fixture.Suppressions.Received(1).SuppressAsync(Arg.Any<PullRequestReviewSuppression>(), Arg.Any<CancellationToken>());
    }

    // A transient failure at the stop of the newest job does not keep the older job running. The request fails after
    // both jobs got their stop, so the user can repeat it.
    [Fact]
    public async Task HandleAsync_WhenTheStopOfOneJobFails_StopsTheOtherJobsAndThenFails()
    {
        var newest = Job(42, "new-head", Now.AddMinutes(-1));
        var older = Job(42, "old-head", Now.AddMinutes(-5));
        var fixture = new Fixture(newest, older);
        fixture.Jobs.SetStoppedAsync(newest.Id, Arg.Any<CancellationToken>()).Returns<bool>(_ => throw new InvalidOperationException("database unavailable"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Handler().HandleAsync(Command()));

        Assert.Equal("database unavailable", failure.Message);
        await fixture.Jobs.Received(1).SetStoppedAsync(older.Id, Arg.Any<CancellationToken>());
        fixture.Cancellation.Received(1).Cancel(older.Id);
    }

    [Fact]
    public async Task HandleAsync_WhenSeveralStopsFail_FailsWithEveryFailure()
    {
        var newest = Job(42, "new-head", Now.AddMinutes(-1));
        var older = Job(42, "old-head", Now.AddMinutes(-5));
        var fixture = new Fixture(newest, older);
        fixture.Jobs.SetStoppedAsync(newest.Id, Arg.Any<CancellationToken>()).Returns<bool>(_ => throw new InvalidOperationException("first"));
        fixture.Jobs.SetStoppedAsync(older.Id, Arg.Any<CancellationToken>()).Returns<bool>(_ => throw new TimeoutException("second"));

        var failure = await Assert.ThrowsAsync<AggregateException>(() => fixture.Handler().HandleAsync(Command()));

        Assert.Equal(["first", "second"], failure.InnerExceptions.Select(inner => inner.Message));
    }

    // The Azure DevOps job is from before ProPR recorded the host, and it names the project by its identifier, where the
    // index source and the stop name it by its name. The stop finds no job under the project name, but the scope
    // coordinate of the job begins with the host of the source, so the stop reaches the job.
    [Fact]
    public async Task HandleAsync_StopsAJobWithoutARecordedHostWhoseScopeIsOnTheHostOfTheIndexedRepository()
    {
        var hostless = Job(42, "hostless-head", Now.AddMinutes(-2));
        var fixture = new Fixture(hostless);
        fixture.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "Shop", Arg.Any<CancellationToken>()).Returns([]);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>())
            .Returns([Source(Guid.NewGuid()) with { ProviderProjectKey = "Shop" }]);
        fixture.Lookup.GetJobsAsync(ClientId, "repo-1", 42, Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
            .Returns([Latest(hostless, JobStatus.Processing, null) with { ProviderScopePath = "https://dev.azure.com/org" }]);

        var result = await fixture.Handler().HandleAsync(Command() with { ProviderProjectKey = "Shop" });

        Assert.Equal([hostless.Id], result.StoppedJobIds);
        Assert.Equal("hostless-head", result.HeadSha);
        fixture.Cancellation.Received(1).Cancel(hostless.Id);
    }

    // Repository identifiers and pull request numbers repeat across the hosts of one provider, so a job from before the
    // host was recorded stays running when its scope coordinate names another host, or when it has none.
    [Theory]
    [InlineData("https://azure.example.com/org")]
    [InlineData("https://dev.azure.com.example.com/org")]
    [InlineData(null)]
    public async Task HandleAsync_LeavesAJobWithoutARecordedHostWhoseScopeIsOnAnotherHost(string? scope)
    {
        var hostless = Job(42, "head", Now.AddMinutes(-2));
        var fixture = new Fixture();
        fixture.Jobs.GetById(hostless.Id).Returns(hostless);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(Guid.NewGuid())]);
        fixture.Lookup.GetJobsAsync(ClientId, "repo-1", 42, Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
            .Returns([Latest(hostless, JobStatus.Processing, null) with { ProviderScopePath = scope }]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Empty(result.StoppedJobIds);
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(hostless.Id, Arg.Any<CancellationToken>());
    }

    // The pull request index does not list the pull request, so the PR view describes it by its newest review job, which
    // completed at the coordinates of the request on dev.azure.com. The PR view also counts an older running job of the
    // pull request on that host, which recorded the scope and project coordinates in another spelling. The stop takes the
    // host from the newest job and reaches the older one. The repository identifier repo-1 can be a bare repository name,
    // which another project of the organization can hold as well, so the running job of that project stays as it is, and
    // so does a running job of another host.
    [Fact]
    public async Task HandleAsync_WithoutAnIndexedRepository_StopsTheActiveJobsOfThePullRequestOnTheHostOfItsJobs()
    {
        var newest = Job(42, "newest-head", Now.AddMinutes(-1));
        var older = Job(42, "older-head", Now.AddMinutes(-5));
        var otherProject = Job(42, "other-project-head", Now.AddMinutes(-4));
        var foreign = Job(42, "foreign-head", Now.AddMinutes(-3));
        var fixture = new Fixture();
        fixture.Jobs.GetById(older.Id).Returns(older);
        fixture.Jobs.GetById(otherProject.Id).Returns(otherProject);
        fixture.Jobs.GetById(foreign.Id).Returns(foreign);
        var olderReview = Latest(older, JobStatus.Processing, "https://dev.azure.com/") with
        {
            ProviderScopePath = "https://dev.azure.com/ORG/", ProviderProjectKey = " Project",
        };
        var otherProjectReview = Latest(otherProject, JobStatus.Processing, "https://dev.azure.com") with
        {
            ProviderScopePath = "https://dev.azure.com/org", ProviderProjectKey = "other-project",
        };
        var foreignReview = Latest(foreign, JobStatus.Processing, "https://azure.example.com") with
        {
            ProviderScopePath = "https://azure.example.com/org", ProviderProjectKey = "project",
        };
        fixture.Lookup.GetJobsAsync(
                ClientId, "repo-1", 42, Arg.Is<IReadOnlyCollection<JobStatus>>(statuses => statuses.Contains(JobStatus.Completed)),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                Latest(newest, JobStatus.Completed, "https://dev.azure.com") with
                {
                    ProviderScopePath = "https://dev.azure.com/org/", ProviderProjectKey = "project",
                },
                olderReview,
                otherProjectReview,
                foreignReview,
            ]);
        fixture.Lookup.GetJobsAsync(
                ClientId, "repo-1", 42, Arg.Is<IReadOnlyCollection<JobStatus>>(statuses => !statuses.Contains(JobStatus.Completed)),
                Arg.Any<CancellationToken>())
            .Returns([olderReview, otherProjectReview, foreignReview]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal([older.Id], result.StoppedJobIds);
        fixture.Cancellation.Received(1).Cancel(older.Id);
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(otherProject.Id, Arg.Any<CancellationToken>());
        await fixture.Jobs.DidNotReceive().SetStoppedAsync(foreign.Id, Arg.Any<CancellationToken>());
    }

    // An Azure DevOps repository GUID names one repository in the organization, so without an indexed repository the
    // stop also reaches a running job of the pull request that recorded another project coordinate, such as the project
    // identifier where the request has the project name.
    [Fact]
    public async Task HandleAsync_WithoutAnIndexedRepository_StopsAJobOfAnotherProjectCoordinate_WhenTheRepositoryIsAGuid()
    {
        const string repository = "6f0c1a52-3b7e-4d2a-9c41-5e8f2b7a9d10";
        var newest = Job(42, "newest-head", Now.AddMinutes(-1));
        var older = Job(42, "older-head", Now.AddMinutes(-5));
        var fixture = new Fixture();
        fixture.Jobs.GetById(older.Id).Returns(older);
        var olderReview = Latest(older, JobStatus.Processing, "https://dev.azure.com") with
        {
            RepositoryId = repository, ProviderScopePath = "https://dev.azure.com/org", ProviderProjectKey = "3d9b2c64-0f1e-4c8a-a7b5-91e2d4c6f803",
        };
        fixture.Lookup.GetJobsAsync(
                ClientId, repository, 42, Arg.Is<IReadOnlyCollection<JobStatus>>(statuses => statuses.Contains(JobStatus.Completed)),
                Arg.Any<CancellationToken>())
            .Returns(
            [
                Latest(newest, JobStatus.Completed, "https://dev.azure.com") with
                {
                    RepositoryId = repository, ProviderScopePath = "https://dev.azure.com/org", ProviderProjectKey = "project",
                },
                olderReview,
            ]);
        fixture.Lookup.GetJobsAsync(
                ClientId, repository, 42, Arg.Is<IReadOnlyCollection<JobStatus>>(statuses => !statuses.Contains(JobStatus.Completed)),
                Arg.Any<CancellationToken>())
            .Returns([olderReview]);

        var result = await fixture.Handler().HandleAsync(Command() with { RepositoryId = repository });

        Assert.Equal([older.Id], result.StoppedJobIds);
    }

    // A crawl or webhook pass checks the pause under the coordinates of its own configuration. The stop found a running
    // job of the indexed repository that recorded the project identifier where the request has the project name, so the
    // pause is recorded for the coordinates of that job as well as for the coordinates of the request. A job at the
    // coordinates of the request in another spelling shares the pause of the request.
    [Fact]
    public async Task HandleAsync_PausesTheAutomaticReviewsUnderTheCoordinatesOfEveryJobItStops()
    {
        var exact = Job(42, "head", Now.AddMinutes(-2));
        var other = Job(42, "head", Now.AddMinutes(-3));
        var fixture = new Fixture(exact);
        fixture.Jobs.GetById(other.Id).Returns(other);
        fixture.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(Guid.NewGuid())]);
        fixture.Lookup.GetJobsAsync(ClientId, "repo-1", 42, Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                Latest(exact, JobStatus.Processing, "https://dev.azure.com") with
                {
                    ProviderScopePath = "https://dev.azure.com/ORG/", ProviderProjectKey = "Project",
                },
                Latest(other, JobStatus.Processing, "https://dev.azure.com") with
                {
                    ProviderScopePath = "https://dev.azure.com/org", ProviderProjectKey = "project-id",
                },
            ]);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Equal(new[] { exact.Id, other.Id }.Order(), result.StoppedJobIds.Order());
        var keys = fixture.Suppressions.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IPullRequestReviewSuppressionStore.SuppressAsync))
            .Select(call => ((PullRequestReviewSuppression)call.GetArguments()[0]!).Key.Normalize())
            .ToList();
        Assert.Equal(
            new[]
            {
                new PullRequestReviewSuppressionKey(ClientId, "https://dev.azure.com/org", "project", "repo-1", 42),
                new PullRequestReviewSuppressionKey(ClientId, "https://dev.azure.com/org", "project-id", "repo-1", 42),
            },
            keys);
    }

    // The first read found the job active, and another worker completed it before the stop was stored. The store leaves
    // the completed job as it is, and the stop does not report it as stopped.
    [Fact]
    public async Task HandleAsync_JobCompletedBetweenTheReadAndTheStop_IsNotReportedAsStopped()
    {
        var job = Job(42, "head", Now.AddMinutes(-1));
        var fixture = new Fixture(job);
        fixture.Jobs.SetStoppedAsync(job.Id, Arg.Any<CancellationToken>()).Returns(false);
        fixture.Jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Completed);

        var result = await fixture.Handler().HandleAsync(Command());

        Assert.Empty(result.StoppedJobIds);
        fixture.Cancellation.DidNotReceive().Cancel(job.Id);
    }

    private static StopReviewsByCoordinatesCommand Command() =>
        new(ClientId, "https://dev.azure.com/org", "project", "repo-1", 42, UserId);

    private static ReviewJob Job(int pullRequestId, string headSha, DateTimeOffset submittedAt)
    {
        var job = new ReviewJob(Guid.NewGuid(), ClientId, "https://dev.azure.com/org", "project", "repo-1", pullRequestId, 7)
        {
            SubmittedAt = submittedAt,
            Status = JobStatus.Processing,
        };
        job.SetReviewRevision(new ReviewRevision(headSha, "base-sha", null, headSha, $"base-sha...{headSha}"));
        return job;
    }

    private static PullRequestLatestReview Latest(ReviewJob job, JobStatus status, string? hostBaseUrl) =>
        new(ClientId, ScmProvider.AzureDevOps, hostBaseUrl, "repo-1", 42, job.Id, status, job.SubmittedAt, job.RevisionHeadSha);

    private static PullRequestIndexSource Source(Guid sourceId) => new(
        sourceId,
        ClientId,
        Guid.NewGuid(),
        ScmProvider.AzureDevOps,
        "https://dev.azure.com",
        "https://dev.azure.com/org/",
        "PROJECT",
        "repo-1",
        "project",
        "project/repo",
        "repo",
        "project",
        "project/repo",
        null,
        null,
        Now,
        null);

    private static PullRequestIndexEntry Entry(Guid sourceId, string headSha, DateTimeOffset? headSeenAt = null) => new(
        sourceId,
        new PullRequestIndexItem(42, "42", "Title", CodeReviewState.Open, null, Now, Now, null, "feature", "main", headSha, null, null, null),
        PullRequestBuildStatus.None,
        [],
        null,
        null,
        HeadSeenAt: headSeenAt);

    private sealed class Fixture
    {
        private readonly ReviewJob[] _active;

        public Fixture(params ReviewJob[] active)
        {
            this._active = active;
            this.Jobs.GetActiveJobsForConfigAsync(ClientId, "https://dev.azure.com/org", "project", Arg.Any<CancellationToken>())
                .Returns(_ => this._active);
            foreach (var job in active)
            {
                this.Jobs.GetById(job.Id).Returns(job);
            }

            // The store stops a job while its stored status is active, which the jobs of these tests are unless written
            // otherwise.
            this.Jobs.SetStoppedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
            this.Lookup.GetJobsAsync(
                    Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<JobStatus>>(), Arg.Any<CancellationToken>())
                .Returns([]);
            this.Index.FindSourcesAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        }

        public IJobRepository Jobs { get; } = Substitute.For<IJobRepository>();

        public IReviewJobCancellationRegistry Cancellation { get; } = Substitute.For<IReviewJobCancellationRegistry>();

        public IPullRequestReviewSuppressionStore Suppressions { get; } = Substitute.For<IPullRequestReviewSuppressionStore>();

        public IPullRequestIndexStore Index { get; } = Substitute.For<IPullRequestIndexStore>();

        public IPullRequestReviewLookup Lookup { get; } = Substitute.For<IPullRequestReviewLookup>();

        public void IndexHead(string headSha, DateTimeOffset? headSeenAt)
        {
            var sourceId = Guid.NewGuid();
            this.Index.FindSourcesAsync(ClientId, "repo-1", Arg.Any<CancellationToken>()).Returns([Source(sourceId)]);
            this.Index.GetEntriesAsync(sourceId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, PullRequestIndexEntry> { [42] = Entry(sourceId, headSha, headSeenAt) });
        }

        public StopReviewsByCoordinatesHandler Handler() => new(
            this.Jobs,
            new StopReviewJobHandler(this.Jobs, this.Cancellation, NullLogger<StopReviewJobHandler>.Instance),
            this.Suppressions,
            NullLogger<StopReviewsByCoordinatesHandler>.Instance,
            this.Index,
            this.Lookup,
            new FakeTimeProvider(Now));
    }
}
