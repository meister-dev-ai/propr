// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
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
///     A stop stored on another instance while the comments of a review go out. The publication reads the stored status
///     before each write to the provider and ends at the first stop it finds, and the job is not completed. A stop stored
///     after the last of these reads makes the store refuse the completion, and the publication then records the posted
///     comments but does not treat the job as completed.
/// </summary>
public partial class ReviewOrchestrationServicePostConfigurationTests
{
    [Fact]
    public async Task Publication_JobStoppedAfterTheFirstProviderWrite_EndsBeforeTheNextWriteAndDoesNotComplete()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        var stopStored = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => stopStored ? JobStatus.Stopped : JobStatus.Processing);

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(SuggestionFile, 2, CommentSeverity.Suggestion, "Extract the repeated validation."),
            ]);

        // The adapter posts one comment per write and runs the check of the publication context before each write. As
        // the provider adapters do, it records a failed comment and posts the next one unless the publication token is
        // cancelled. The user stops the job on another instance after the first comment is posted.
        var writes = 0;
        var recordedFailures = 0;
        var publisher = Substitute.For<ICodeReviewPublicationService>();
        publisher.Provider.Returns(ScmProvider.AzureDevOps);
        publisher.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(async call =>
            {
                var published = call.Arg<ReviewResult>();
                var ct = call.Arg<CancellationToken>();
                foreach (var _ in published.Comments)
                {
                    try
                    {
                        await ReviewPublicationContext.BeforeProviderWriteAsync(call.Arg<ReviewPublicationContext?>(), ct);
                        writes++;
                        stopStored = true;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        recordedFailures++;
                    }
                }

                return ReviewCommentPostingDiagnosticsDto.Empty(published.Comments.Count) with { PostedCount = writes };
            });

        var postingProtocolId = Guid.NewGuid();
        var protocolRecorder = CreatePostingProtocolRecorder(job, postingProtocolId);

        var (service, _) = CreateService(jobs, clients, result, publisher, protocolRecorder: protocolRecorder);
        await service.ProcessAsync(job, CancellationToken.None);

        Assert.Equal(1, writes);
        Assert.Equal(0, recordedFailures);
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // The posting protocol is closed with the outcome that a stop writes, and not as a failed or completed posting.
        await protocolRecorder.Received(1).SetCompletedAsync(postingProtocolId, "Abandoned", 0, 0, 0, 0, null, Arg.Any<CancellationToken>());
        await protocolRecorder.DidNotReceive().SetCompletedAsync(
            postingProtocolId,
            Arg.Is<string>(outcome => outcome != "Abandoned"),
            Arg.Any<long>(),
            Arg.Any<long>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<long?>(),
            Arg.Any<CacheObservabilityStatus>(),
            Arg.Any<long?>(),
            Arg.Any<long?>());
    }

    [Fact]
    public async Task Publication_StoredStatusUnreadableBeforeAProviderWrite_PostsEveryCommentAndCompletes()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);
        var clients = CreateClientRegistry(out var job);

        // The status checkpoints before the publication read the status normally. The reads of the publication fail.
        var publishing = false;
        var failedReads = 0;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (!publishing)
                {
                    return Task.FromResult<JobStatus?>(JobStatus.Processing);
                }

                failedReads++;
                return Task.FromException<JobStatus?>(new InvalidOperationException("The database is unreachable."));
            });

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(SuggestionFile, 2, CommentSeverity.Suggestion, "Extract the repeated validation."),
            ]);
        var writes = 0;
        var publisher = Substitute.For<ICodeReviewPublicationService>();
        publisher.Provider.Returns(ScmProvider.AzureDevOps);
        publisher.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(async call =>
            {
                publishing = true;
                var published = call.Arg<ReviewResult>();
                foreach (var _ in published.Comments)
                {
                    await ReviewPublicationContext.BeforeProviderWriteAsync(
                        call.Arg<ReviewPublicationContext?>(),
                        call.Arg<CancellationToken>());
                    writes++;
                }

                return ReviewCommentPostingDiagnosticsDto.Empty(published.Comments.Count) with { PostedCount = writes };
            });

        var (service, _) = CreateService(jobs, clients, result, publisher);
        await service.ProcessAsync(job, CancellationToken.None);

        // The check before each write tried to read the stored status and could not.
        Assert.Equal(2, failedReads);
        Assert.Equal(2, writes);
        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // In the refused case, the user stops the job after the check before the last provider write and before the
    // completion. The comments that the publication posted exist on the pull request in both cases, so their origins and
    // the index of posted findings are recorded. The code-insight findings, the outcome of the posting protocol and the
    // log entry depend on whether the store completed the job.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publication_AfterTheCommentsWentOut_TreatsTheJobAsCompletedOnlyWhenTheStoreCompletedIt(bool completed)
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Processing);
        jobs.SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>()).Returns(completed);

        var result = new ReviewResult(
            "Review.",
            [new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request.")]);
        var publisher = CreatePublicationService(review => ReviewCommentPostingDiagnosticsDto.Empty(review.Comments.Count) with
        {
            PostedCount = 1,
            PostedComments = [new PostedReviewCommentRef("c1", "thread-first", WarningFile, 1)],
        });
        var originStore = CreateOriginStore();
        var postedFindingIndex = Substitute.For<IPostedFindingIndex>();
        var codeInsights = Substitute.For<ICodeInsightFindingIngestionService>();
        var postingProtocolId = Guid.NewGuid();
        var protocolRecorder = CreatePostingProtocolRecorder(job, postingProtocolId);
        var logger = new RecordingLogger();

        var (service, _) = CreateService(
            jobs,
            clients,
            result,
            publisher,
            postedCommentOriginStore: originStore,
            postedFindingIndex: postedFindingIndex,
            protocolRecorder: protocolRecorder,
            codeInsightFindingIngestionService: codeInsights,
            logger: logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await originStore.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 1 && entries[0].ProviderThreadId == "thread-first"),
            Arg.Any<CancellationToken>());
        await postedFindingIndex.Received(1).RecordPostedFindingsAsync(
            Arg.Is<IReadOnlyList<PostedFindingEntry>>(entries =>
                entries.Count == 1 && entries[0].ProviderThreadId == "thread-first"),
            Arg.Any<CancellationToken>());
        await codeInsights.Received(completed ? 1 : 0).HandleReviewFindingsProducedAsync(
            Arg.Any<ReviewFindingsProducedEvent>(),
            Arg.Any<CancellationToken>());

        var outcome = completed ? "Completed" : "Abandoned";
        await protocolRecorder.Received(1).SetCompletedAsync(postingProtocolId, outcome, 0, 0, 0, 0, null, Arg.Any<CancellationToken>());
        await protocolRecorder.DidNotReceive().SetCompletedAsync(
            postingProtocolId,
            Arg.Is<string>(recorded => recorded != outcome),
            Arg.Any<long>(),
            Arg.Any<long>(),
            Arg.Any<int>(),
            Arg.Any<int>(),
            Arg.Any<int?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<long?>(),
            Arg.Any<CacheObservabilityStatus>(),
            Arg.Any<long?>(),
            Arg.Any<long?>());

        var completionLogged = logger.Messages.Any(message => message == $"Completed review for job {job.Id}");
        var stopLogged = logger.Messages.Any(message =>
            message.Contains(job.Id.ToString(), StringComparison.Ordinal)
            && message.Contains("stopped before its completion", StringComparison.Ordinal));
        Assert.Equal(completed, completionLogged);
        Assert.Equal(!completed, stopLogged);
    }

    [Fact]
    public async Task AutoResolve_JobStoppedAfterTheFirstResolvedThread_LeavesTheRemainingThreadsAndDoesNotComplete()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        clients.GetAutoResolveSeveritiesAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CommentSeverity>>([CommentSeverity.Warning]));
        var stopStored = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => stopStored ? JobStatus.Stopped : JobStatus.Processing);

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(WarningFile, 5, CommentSeverity.Warning, "Close the reader."),
            ]);
        var publisher = CreatePublicationService(review => ReviewCommentPostingDiagnosticsDto.Empty(review.Comments.Count) with
        {
            PostedComments =
            [
                new PostedReviewCommentRef("c1", "thread-first", WarningFile, 1),
                new PostedReviewCommentRef("c2", "thread-second", WarningFile, 5),
            ],
        });
        var postedFindingIndex = Substitute.For<IPostedFindingIndex>();
        var (service, providers) = CreateService(jobs, clients, result, publisher, postedFindingIndex: postedFindingIndex);

        // The user stops the job on another instance after the first thread was resolved and received its note.
        var replyPublisher = providers.GetReviewThreadReplyPublisher(ScmProvider.AzureDevOps);
        replyPublisher
            .When(publisherCall => publisherCall.ReplyAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewThreadRef>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => stopStored = true);

        await service.ProcessAsync(job, CancellationToken.None);

        var statusWriter = providers.GetReviewThreadStatusWriter(ScmProvider.AzureDevOps);
        await statusWriter.Received(1).ResolveThreadAsync(
            job.ClientId,
            Arg.Is<ReviewThreadRef>(thread => thread.ExternalThreadId == "thread-first"),
            Arg.Any<CancellationToken>());
        await statusWriter.DidNotReceive().ResolveThreadAsync(
            Arg.Any<Guid>(),
            Arg.Is<ReviewThreadRef>(thread => thread.ExternalThreadId == "thread-second"),
            Arg.Any<CancellationToken>());
        await replyPublisher.Received(1).ReplyAsync(
            Arg.Any<Guid>(),
            Arg.Any<ReviewThreadRef>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());

        // Both posted findings are indexed, and the index records the thread that was resolved before the stop.
        await postedFindingIndex.Received(1).RecordPostedFindingsAsync(
            Arg.Is<IReadOnlyList<PostedFindingEntry>>(entries =>
                entries.Count == 2
                && entries.Single(entry => entry.ProviderThreadId == "thread-first").AutoResolvedByProPr
                && !entries.Single(entry => entry.ProviderThreadId == "thread-second").AutoResolvedByProPr),
            Arg.Any<CancellationToken>());
    }

    // The user stops the job on another instance while the first thread is being resolved. The check before the note
    // finds the stop, so the resolved thread receives no note, and the second thread is not resolved.
    [Fact]
    public async Task AutoResolve_JobStoppedDuringTheFirstResolution_PostsNoNote()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        clients.GetAutoResolveSeveritiesAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CommentSeverity>>([CommentSeverity.Warning]));
        var stopStored = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => stopStored ? JobStatus.Stopped : JobStatus.Processing);

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(WarningFile, 5, CommentSeverity.Warning, "Close the reader."),
            ]);
        var publisher = CreatePublicationService(review => ReviewCommentPostingDiagnosticsDto.Empty(review.Comments.Count) with
        {
            PostedComments =
            [
                new PostedReviewCommentRef("c1", "thread-first", WarningFile, 1),
                new PostedReviewCommentRef("c2", "thread-second", WarningFile, 5),
            ],
        });
        var (service, providers) = CreateService(jobs, clients, result, publisher);
        var statusWriter = providers.GetReviewThreadStatusWriter(ScmProvider.AzureDevOps);
        statusWriter
            .When(writer => writer.ResolveThreadAsync(Arg.Any<Guid>(), Arg.Any<ReviewThreadRef>(), Arg.Any<CancellationToken>()))
            .Do(_ => stopStored = true);

        await service.ProcessAsync(job, CancellationToken.None);

        await statusWriter.Received(1).ResolveThreadAsync(
            job.ClientId,
            Arg.Is<ReviewThreadRef>(thread => thread.ExternalThreadId == "thread-first"),
            Arg.Any<CancellationToken>());
        await statusWriter.DidNotReceive().ResolveThreadAsync(
            Arg.Any<Guid>(),
            Arg.Is<ReviewThreadRef>(thread => thread.ExternalThreadId == "thread-second"),
            Arg.Any<CancellationToken>());
        await providers.GetReviewThreadReplyPublisher(ScmProvider.AzureDevOps).DidNotReceive().ReplyAsync(
            Arg.Any<Guid>(),
            Arg.Any<ReviewThreadRef>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // The provider adapter posts the first comment, and the check before the second write finds the stop. The adapter
    // ends with the diagnostics of the first comment, and the publication records its origin and indexes its finding, so
    // a later review of the pull request does not post it again.
    [Fact]
    public async Task Publication_JobStoppedBetweenTwoProviderWrites_RecordsTheCommentPostedBeforeTheStop()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        var stopStored = false;
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(_ => stopStored ? JobStatus.Stopped : JobStatus.Processing);

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(SuggestionFile, 2, CommentSeverity.Suggestion, "Extract the repeated validation."),
            ]);
        var publisher = CreateInterruptiblePublicationService(() => stopStored = true);
        var originStore = CreateOriginStore();
        var postedFindingIndex = Substitute.For<IPostedFindingIndex>();
        var postingProtocolId = Guid.NewGuid();
        var protocolRecorder = CreatePostingProtocolRecorder(job, postingProtocolId);

        var (service, _) = CreateService(
            jobs,
            clients,
            result,
            publisher,
            postedCommentOriginStore: originStore,
            postedFindingIndex: postedFindingIndex,
            protocolRecorder: protocolRecorder);
        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertFirstCommentRecordedAsync(originStore, postedFindingIndex);
        await protocolRecorder.Received(1).RecordDedupEventAsync(
            postingProtocolId,
            "dedup_summary",
            Arg.Is<string?>(details => details != null && details.Contains("\"postedCount\":1", StringComparison.Ordinal)),
            Arg.Is<string?>(error => error == null),
            Arg.Any<CancellationToken>());
        await protocolRecorder.Received(1).SetCompletedAsync(postingProtocolId, "Abandoned", 0, 0, 0, 0, null, Arg.Any<CancellationToken>());
    }

    // The lease heartbeat cancels the token of the review after the first comment was posted, for example because the
    // lease was lost. The cancellation goes on to the worker, and the comment that the provider created is recorded
    // before it does.
    [Fact]
    public async Task Publication_CancelledByTheHeartbeatBetweenTwoProviderWrites_RecordsTheCommentPostedBeforeTheCancellation()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        var clients = CreateClientRegistry(out var job);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Processing);

        var result = new ReviewResult(
            "Review.",
            [
                new ReviewComment(WarningFile, 1, CommentSeverity.Warning, "Guard the request."),
                new ReviewComment(SuggestionFile, 2, CommentSeverity.Suggestion, "Extract the repeated validation."),
            ]);
        using var heartbeat = new CancellationTokenSource();
        var publisher = CreateInterruptiblePublicationService(heartbeat.Cancel);
        var originStore = CreateOriginStore();
        var postedFindingIndex = Substitute.For<IPostedFindingIndex>();

        var (service, _) = CreateService(
            jobs,
            clients,
            result,
            publisher,
            postedCommentOriginStore: originStore,
            postedFindingIndex: postedFindingIndex);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProcessAsync(job, heartbeat.Token));

        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await AssertFirstCommentRecordedAsync(originStore, postedFindingIndex);
    }

    // Posts one comment per write, as the Azure DevOps and GitLab adapters do, and runs the check of the publication
    // context before each write. The first comment is posted, then afterFirstWrite runs. A cancellation of the
    // publication token ends the adapter with the diagnostics of the comments it posted, as the adapters do.
    private static ICodeReviewPublicationService CreateInterruptiblePublicationService(Action afterFirstWrite)
    {
        var publisher = Substitute.For<ICodeReviewPublicationService>();
        publisher.Provider.Returns(ScmProvider.AzureDevOps);
        publisher.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(async call =>
            {
                var published = call.Arg<ReviewResult>();
                var ct = call.Arg<CancellationToken>();
                var posted = new List<PostedReviewCommentRef>();

                ReviewCommentPostingDiagnosticsDto Diagnostics() =>
                    ReviewCommentPostingDiagnosticsDto.Empty(published.Comments.Count) with
                    {
                        PostedCount = posted.Count,
                        PostedComments = posted.ToList(),
                    };

                try
                {
                    foreach (var comment in published.Comments)
                    {
                        await ReviewPublicationContext.BeforeProviderWriteAsync(call.Arg<ReviewPublicationContext?>(), ct);
                        ct.ThrowIfCancellationRequested();
                        posted.Add(new PostedReviewCommentRef($"c{posted.Count + 1}", $"thread-{posted.Count + 1}", comment.FilePath, comment.LineNumber));
                        if (posted.Count == 1)
                        {
                            afterFirstWrite();
                        }
                    }
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw new ReviewPublicationInterruptedException(Diagnostics(), ex, ct);
                }

                return Diagnostics();
            });
        return publisher;
    }

    private static async Task AssertFirstCommentRecordedAsync(IPostedCommentOriginStore originStore, IPostedFindingIndex postedFindingIndex)
    {
        await originStore.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 1 && entries[0].ProviderThreadId == "thread-1" && entries[0].ProviderCommentId == "c1"),
            Arg.Any<CancellationToken>());
        await postedFindingIndex.Received(1).RecordPostedFindingsAsync(
            Arg.Is<IReadOnlyList<PostedFindingEntry>>(entries =>
                entries.Count == 1 && entries[0].ProviderThreadId == "thread-1" && entries[0].FilePath == WarningFile),
            Arg.Any<CancellationToken>());
    }

    private static IProtocolRecorder CreatePostingProtocolRecorder(ReviewJob job, Guid postingProtocolId)
    {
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
        return protocolRecorder;
    }

    private sealed class RecordingLogger : ILogger<ReviewOrchestrationService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            this.Messages.Add(formatter(state, exception));
    }
}
