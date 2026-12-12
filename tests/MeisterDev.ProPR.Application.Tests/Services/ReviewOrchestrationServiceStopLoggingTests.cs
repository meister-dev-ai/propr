// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>
///     The log entries of a review that ends with a cancellation. A stop is logged at Information without a stack, and a
///     real failure of the review is still logged as an error.
/// </summary>
public partial class ReviewOrchestrationServiceTests
{
    [Fact]
    public async Task ProcessAsync_ReviewCancelledByTheStopToken_LogsTheStopWithoutAnErrorAndLeavesTheJobToItsWorker()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, _) =
            CreateDeps();
        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        // The stop cancels the token of the review while the review waits on the provider, which then raises the
        // cancellation.
        using var stop = new CancellationTokenSource();
        SetupFetchThrows(
            prFetcher, () =>
            {
                stop.Cancel();
                return new TaskCanceledException("A task was canceled.");
            });

        var log = new RecordingLogger();
        var sut = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ProcessAsync(job, stop.Token));

        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.Contains(log.Entries, entry => IsStopEntry(entry, job));
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_StoppedJobEndsWithACancellationBeforeItsTokenFired_LogsTheStopWithoutAnError()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, _) =
            CreateDeps();
        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        // Another scope stored the stop; the tracked job of this scope still shows its earlier status.
        jobs.GetById(job.Id).Returns(job);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Stopped);
        SetupFetchThrows(prFetcher, () => new TaskCanceledException("A task was canceled."));

        var log = new RecordingLogger();
        var sut = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, log);

        await sut.ProcessAsync(job, CancellationToken.None);

        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.Contains(log.Entries, entry => IsStopEntry(entry, job));
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_ReviewFailsWithoutACancellation_LogsTheErrorAndFailsTheJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, _) =
            CreateDeps();
        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        SetupFetchThrows(prFetcher, () => new InvalidOperationException("provider refused the request"));

        var log = new RecordingLogger();
        var sut = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, log);

        await sut.ProcessAsync(job, CancellationToken.None);

        var failure = Assert.Single(log.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(failure.Exception);
        await jobs.Received(1).SetFailedAsync(job.Id, "provider refused the request", Arg.Any<CancellationToken>());
    }

    // A runner submits its result through the publication of the control plane. When the user stops the job after the
    // last check before a provider write, the store refuses the completion, and the publication logs the stop and no
    // completion.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishAsync_RunnerResult_LogsACompletionOnlyWhenTheStoreCompletedTheJob(bool completed)
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, _) =
            CreateDeps();
        var job = CreateJob();
        jobs.GetById(job.Id).Returns(job);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Processing);
        jobs.SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>()).Returns(completed);
        prFetcher.FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(CreatePullRequest());

        var postingProtocolId = Guid.NewGuid();
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.BeginAsync(
                job.Id,
                Arg.Any<int>(),
                "posting",
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPassKind?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>())
            .Returns(postingProtocolId);
        var codeInsights = Substitute.For<ICodeInsightFindingIngestionService>();

        var log = new RecordingLogger();
        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            log,
            protocolRecorder: protocolRecorder,
            codeInsightFindingIngestionService: codeInsights);

        await sut.PublishAsync(
            job.Id,
            new ReviewResult("Review.", [new ReviewComment("src/A.cs", 1, CommentSeverity.Warning, "Guard the request.")]));

        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await codeInsights.Received(completed ? 1 : 0).HandleReviewFindingsProducedAsync(
            Arg.Any<ReviewFindingsProducedEvent>(),
            Arg.Any<CancellationToken>());
        await protocolRecorder.Received(1).SetCompletedAsync(
            postingProtocolId,
            completed ? "Completed" : "Abandoned",
            0,
            0,
            0,
            0,
            null,
            Arg.Any<CancellationToken>());
        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.Equal(completed, log.Entries.Any(entry => entry.Message == $"Completed review for job {job.Id}"));
        Assert.Equal(!completed, log.Entries.Any(entry => IsStopEntry(entry, job)));
    }

    private static bool IsStopEntry(RecordedLogEntry entry, ReviewJob job) =>
        entry.Level == LogLevel.Information
        && entry.Exception is null
        && entry.Message.Contains(job.Id.ToString(), StringComparison.Ordinal)
        && entry.Message.Contains("stopped", StringComparison.Ordinal);

    private static void SetupFetchThrows(IPullRequestFetcher prFetcher, Func<Exception> exception)
    {
        prFetcher.FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns<PullRequest>(_ => throw exception());
    }

    private sealed record RecordedLogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class RecordingLogger : ILogger<ReviewOrchestrationService>
    {
        public List<RecordedLogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            this.Entries.Add(new RecordedLogEntry(logLevel, formatter(state, exception), exception));
    }
}
