// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.CodeAnalysis.Roslyn;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;
using MeisterDev.ProPR.ReviewCore;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

public sealed class GroupedFileReviewDispatchTests
{
    private static readonly ChangedFile[] CoupledFiles =
    [
        new("a.cs", ChangeType.Edit, "class A { void Run() => B.Execute(); }", "@@ -1 +1 @@\n-old\n+class A { void Run() => B.Execute(); }"),
        new("b.cs", ChangeType.Edit, "class B { public static void Execute() { } }", "@@ -1 +1 @@\n-old\n+class B { public static void Execute() { } }"),
    ];

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task ReviewsCoupledFilesInOneBaselineWhenEnabled(bool enabled, int expectedCalls)
    {
        var fixture = Build(enabled);
        var a = new ReviewComment("a.cs", 1, CommentSeverity.Warning, "A finding");
        var b = new ReviewComment("/b.cs", 1, CommentSeverity.Warning, "B finding");
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var files = call.Arg<PullRequest>().ChangedFiles;
                var context = call.Arg<ReviewSystemContext>();
                Assert.Equal(files.Count > 1, context.ReviewGroupLabel is not null);
                context.LoopMetrics = new ReviewLoopMetrics(0, null, null, 90, 260, 40, 1);
                return enabled
                    ? new ReviewResult("Group summary", [a, b])
                    : new ReviewResult("File summary", [files[0].Path == "a.cs" ? a : b]);
            });

        var result = await fixture.Dispatch();

        Assert.Empty(result.Exceptions);
        await fixture.Core.Received(expectedCalls).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, fixture.Job.FileReviewResults.Count);
        Assert.All(fixture.Job.FileReviewResults, file => Assert.True(file.IsComplete));
        if (enabled)
        {
            var aResult = Assert.Single(fixture.Job.FileReviewResults, file => file.FilePath == "a.cs");
            var bResult = Assert.Single(fixture.Job.FileReviewResults, file => file.FilePath == "b.cs");
            Assert.Equal(["a.cs"], aResult.Comments!.Select(finding => finding.FilePath));
            Assert.Equal(["b.cs"], bResult.Comments!.Select(finding => finding.FilePath));
            Assert.Equal(1, fixture.Job.FileReviewResults.Count(file => file.PerFileSummary == "Group summary"));
            await fixture.Recorder.Received(1).SetCompletedAsync(
                fixture.GroupProtocolId, "Completed", 260, 40, 1, 0, 90, Arg.Any<CancellationToken>(),
                0, CacheObservabilityStatus.Unobservable, 0, 0);
        }
    }

    [Fact]
    public async Task DoesNotReopenACompletedMemberOnRetry()
    {
        var fixture = Build(enabled: true);
        var finished = new ReviewFileResult(fixture.Job.Id, "a.cs");
        finished.MarkCompleted("Already reviewed", []);
        fixture.Job.FileReviewResults.Add(finished);

        var result = await fixture.Dispatch();

        Assert.Empty(result.Exceptions);
        var persisted = Assert.Single(fixture.Job.FileReviewResults, file => file.FilePath == "a.cs");
        Assert.Same(finished, persisted);
        await fixture.Core.Received(1).ReviewAsync(
            Arg.Is<PullRequest>(pr => pr.ChangedFiles.Count == 1 && pr.ChangedFiles[0].Path == "b.cs"),
            Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetriesAGroupWithoutAddingDuplicateFileResults()
    {
        var fixture = Build(enabled: true);
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Reviewer failed"));

        var failed = await fixture.Dispatch();

        Assert.Equal(["a.cs", "b.cs"], failed.FailedReviewFilePaths);
        Assert.All(fixture.Job.FileReviewResults, file => Assert.True(file.IsFailed));
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewResult("Recovered", []));

        var retried = await fixture.Dispatch();

        Assert.Empty(retried.Exceptions);
        Assert.Equal(2, fixture.Job.FileReviewResults.Count);
        Assert.All(fixture.Job.FileReviewResults, file => Assert.True(file.IsComplete));
    }

    [Fact]
    public async Task PartialGroupRetainsItsSummaryOnTheFirstCompletedMember()
    {
        var pipeline = Substitute.For<IReviewPipeline<PerFileReviewContext>>();
        pipeline.ExecuteAsync(Arg.Any<PerFileReviewContext>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<PerFileReviewContext>());
        pipeline.ExecuteAsync(
                Arg.Is<PerFileReviewContext>(context => context.ChangedFile.Path == "a.cs" && context.ReviewResult != null),
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The first member failed verification"));
        var fixture = Build(true, pipeline: pipeline);
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewResult("Group summary", []));

        var result = await fixture.Dispatch();

        await fixture.Core.Received(1).ReviewAsync(
            Arg.Is<PullRequest>(pr => pr.ChangedFiles.Count == 2),
            Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>());
        Assert.Equal(["a.cs"], result.FailedReviewFilePaths);
        var completed = Assert.Single(fixture.Job.FileReviewResults, file => file.IsComplete);
        Assert.Equal("b.cs", completed.FilePath);
        Assert.Equal("Group summary", completed.PerFileSummary);
    }

    [Theory]
    [InlineData(ModelGenerationDisposition.Skipped)]
    [InlineData(ModelGenerationDisposition.InvalidOutput)]
    public async Task FallsBackToFileReviewsWhenTheGroupCannotReturnAUsableAnswer(ModelGenerationDisposition disposition)
    {
        var classifier = Substitute.For<IReviewComplexityClassifier>();
        classifier.ClassifyAsync(
                Arg.Any<Guid>(), Arg.Any<ChangedFile>(), Arg.Any<FanOutSignal>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new TriageVerdict(FileComplexityTier.Low, false, "Focused diff", new TriageSpend("triage", null, 99, 8, 0, 0, 0)));
        var fixture = Build(enabled: true, classifier);
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var context = call.Arg<ReviewSystemContext>();
                if (context.ReviewGroupLabel is null)
                {
                    return new ReviewResult("Reviewed individually", []);
                }

                if (disposition == ModelGenerationDisposition.Skipped)
                {
                    context.ContextBudgetOutcome = ReviewContextBudgetOutcome.Skipped;
                }

                return new ReviewResult("", []) { GenerationDisposition = disposition };
            });

        var result = await fixture.Dispatch();

        Assert.Empty(result.Exceptions);
        Assert.Equal(2, fixture.Job.FileReviewResults.Count);
        Assert.All(
            fixture.Job.FileReviewResults, file =>
            {
                Assert.True(file.IsComplete);
                Assert.Equal("Reviewed individually", file.PerFileSummary);
            });
        await fixture.Core.Received(1).ReviewAsync(
            Arg.Is<PullRequest>(pr => pr.ChangedFiles.Count == 2),
            Arg.Is<ReviewSystemContext>(context => context.ReviewGroupLabel == "Group 1"),
            Arg.Any<CancellationToken>());
        await fixture.Core.Received(2).ReviewAsync(
            Arg.Is<PullRequest>(pr => pr.ChangedFiles.Count == 1),
            Arg.Is<ReviewSystemContext>(context => context.ReviewGroupLabel == null),
            Arg.Any<CancellationToken>());
        await fixture.Recorder.Received(2).AddTokensAsync(Arg.Any<Guid>(), 99, 8, AiConnectionModelCategory.Default, "triage", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DoesNotAnalyzeGroupsWhenTheScanCannotStart(bool budgetReached)
    {
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer.GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>()).Returns(FileCallStructure.Empty);
        var context = new ReviewSystemContext(null, [], null)
        {
            GroupFileReviews = true,
            TimeLimit = budgetReached ? null : new ReviewTimeLimit(1, TimeSpan.Zero),
        };
        var fixture = Build(true, context: context, analyzer: analyzer, budgetExhaustedSignal: () => budgetReached);

        await fixture.Dispatch();

        await analyzer.DidNotReceive().GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>());
        Assert.Empty(fixture.Core.ReceivedCalls());
        Assert.Equal(budgetReached ? 0 : 2, context.TimeLimit?.SkippedFilePaths.Count ?? 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AHostThatAllowsNoFileAtOnce_IsRefused(int concurrency)
    {
        var fixture = Build(false, fileReviewConcurrency: _ => Task.FromResult(concurrency));

        // Without the check, a dispatch with no file allowed at once waits until it is cancelled.
        var dispatch = fixture.Dispatch();
        Assert.Same(dispatch, await Task.WhenAny(dispatch, Task.Delay(TimeSpan.FromSeconds(30))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch);
        Assert.Empty(fixture.Core.ReceivedCalls());
    }

    // A limit that the last file reaches left no file out. Whether the result reports the review as stopped at the limit
    // is up to the host, which the planner asks once after the last file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALimitThatTheLastFileReaches_StopsTheReviewOnlyAsTheHostReportsIt(bool hostReportsTheStop)
    {
        var limit = new LimitReachedByTheReview(hostReportsTheStop ? new ReviewSpending(1m, 5m) : null);
        var fixture = Build(false, spendingLimit: limit);
        fixture.Core.When(core => core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>()))
            .Do(_ => limit.ReviewedFiles++);

        var result = await fixture.Dispatch();

        Assert.Equal(2, limit.ReviewedFiles);
        Assert.True(limit.IsReached);
        Assert.Equal(hostReportsTheStop, result.BudgetSoftCap.SoftCapped);
        Assert.Equal(hostReportsTheStop ? 1m : null, result.BudgetSoftCap.ThresholdUsd);
        Assert.Equal(hostReportsTheStop ? 5m : null, result.BudgetSoftCap.SpentUsd);
        Assert.Empty(result.BudgetSoftCap.SkippedFilePaths);
    }

    // The configured number allows two files at once. The host decides, for example from its license.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheNumberOfFilesThatTheHostAllows_LimitsTheFilesReviewedAtOnce(int allowed)
    {
        var fixture = Build(
            false,
            options: new AiReviewOptions { MaxFileReviewConcurrency = 2, StructuralParseTimeoutMs = 5_000 },
            fileReviewConcurrency: _ => Task.FromResult(allowed));
        var running = 0;
        var mostAtOnce = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref mostAtOnce, now);
                if (now == 2)
                {
                    bothStarted.TrySetResult();
                }

                // A file waits until the other one has started too, or long enough that it would have started.
                await Task.WhenAny(bothStarted.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                Interlocked.Decrement(ref running);
                return new ReviewResult("Completed", []);
            });

        await fixture.Dispatch();

        Assert.Equal(allowed, mostAtOnce);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    [Fact]
    public async Task GroupsThatSplitAtTheSelectedTierUseAvailableConcurrency()
    {
        var classifier = Substitute.For<IReviewComplexityClassifier>();
        classifier.ClassifyAsync(
                Arg.Any<Guid>(), Arg.Any<ChangedFile>(), Arg.Any<FanOutSignal>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new TriageVerdict(FileComplexityTier.High, false, "Large model reply"));
        var context = new ReviewSystemContext(null, [], null)
        {
            GroupFileReviews = true,
            MaxContextTokens = 16_000,
            PerFileHint = new PerFileReviewHint("baseline", 1, 2, []) { ComplexityTier = FileComplexityTier.Low },
        };
        var pr = CreatePullRequest(CoupledFiles);
        var baseTokens = ReviewGroupPrompt.EstimateInputTokens(pr with { ChangedFiles = [], AllChangedFileSummaries = [] }, context);
        var options = new AiReviewOptions
        {
            MaxFileReviewConcurrency = 2,
            MaxOutputTokensHigh = 16_000 - ReviewContextBudget.SafetyMarginTokens - baseTokens - 1,
        };
        var roslyn = new RoslynSyntaxStructuralAnalyzer(
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<RoslynSyntaxStructuralAnalyzer>.Instance);
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer.GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => roslyn.GetFileCallStructureAsync(call.Arg<StructuralParseRequest>(), call.Arg<CancellationToken>()));
        var fixture = Build(true, classifier, context, options, pr, analyzer);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                Assert.Single(call.Arg<PullRequest>().ChangedFiles);
                Assert.Null(call.Arg<ReviewSystemContext>().ReviewGroupLabel);
                if (Interlocked.Increment(ref entered) == 2)
                {
                    bothStarted.TrySetResult();
                }

                await finish.Task;
                return new ReviewResult("Reviewed individually", []);
            });

        var dispatch = fixture.Dispatch();
        try
        {
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            finish.TrySetResult();
            await dispatch;
        }

        Assert.Empty((await dispatch).Exceptions);
        Assert.All(fixture.Job.FileReviewResults, file => Assert.True(file.IsComplete));
        await analyzer.Received(4).GetFileCallStructureAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AGroupThatCannotFitSecurityGuidanceFallsBackToIndividualReviews()
    {
        var files = new[] { CoupledFiles[0] with { Path = "auth/access.cs" }, CoupledFiles[1] };
        var pr = CreatePullRequest(files);
        var overrides = new Dictionary<string, string> { ["PerFileContextPrompt"] = "Review changed code." };
        var leanContext = new ReviewSystemContext(null, [], null) { PromptOverrides = overrides };
        var context = new ReviewSystemContext(null, [], null)
        {
            GroupFileReviews = true,
            PromptOverrides = overrides,
            GroupFileReviewMaxInputTokens = ReviewGroupPrompt.EstimateInputTokens(pr, leanContext) + 32,
        };
        var fixture = Build(true, context: context, pullRequest: pr);

        var result = await fixture.Dispatch();

        Assert.Empty(result.Exceptions);
        await fixture.Core.DidNotReceive().ReviewAsync(
            Arg.Is<PullRequest>(request => request.ChangedFiles.Count > 1),
            Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>());
        await fixture.Core.Received(2).ReviewAsync(
            Arg.Is<PullRequest>(request => request.ChangedFiles.Count == 1),
            Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnroutableFindingTriggersFileReviewsInsteadOfACompleteEmptyGroup()
    {
        var fixture = Build(enabled: true);
        fixture.Core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.Arg<ReviewSystemContext>().ReviewGroupLabel is null)
                {
                    return new ReviewResult("Reviewed individually", []);
                }

                var outside = new ReviewComment("outside.cs", 1, CommentSeverity.Warning, "Out of scope");
                return new ReviewResult("Group summary", [outside]) { GenerationDisposition = ModelGenerationDisposition.Completed };
            });

        var result = await fixture.Dispatch();

        Assert.Empty(result.Exceptions);
        await fixture.Core.Received(3).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
        Assert.All(fixture.Job.FileReviewResults, file => Assert.Equal("Reviewed individually", file.PerFileSummary));
    }

    private static PullRequest CreatePullRequest(IReadOnlyList<ChangedFile> files) =>
        new("https://git.example", "project", "repo", "repo", 1, 1, "Grouped test", null, "feature", "main", files);

    private static DispatchFixture Build(
        bool enabled,
        IReviewComplexityClassifier? classifier = null,
        ReviewSystemContext? context = null,
        AiReviewOptions? options = null,
        PullRequest? pullRequest = null,
        IStructuralCodeAnalyzer? analyzer = null,
        Func<bool>? budgetExhaustedSignal = null,
        IReviewPipeline<PerFileReviewContext>? pipeline = null,
        IReviewSpendingLimit? spendingLimit = null,
        Func<CancellationToken, Task<int>>? fileReviewConcurrency = null)
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://git.example", "project", "repo", 1, 1);
        var pr = pullRequest ?? CreatePullRequest(CoupledFiles);
        options ??= new AiReviewOptions { MaxFileReviewConcurrency = 1, StructuralParseTimeoutMs = 5_000 };
        var repo = Substitute.For<IJobRepository>();
        repo.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(job);
        repo.AddFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (job.FileReviewResults)
            {
                job.FileReviewResults.Add(call.Arg<ReviewFileResult>());
            }

            return Task.CompletedTask;
        });
        var core = Substitute.For<IAiReviewCore>();
        core.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewResult("Completed", []));
        var recorder = Substitute.For<IProtocolRecorder>();
        var groupProtocolId = Guid.NewGuid();
        recorder.BeginAsync(
            job.Id, 1, "Group 1", null, Arg.Any<AiConnectionModelCategory?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), ReviewPassKind.Baseline, logicalModelName: Arg.Any<string?>()).Returns(groupProtocolId);
        var reviewer = TestFileReviewers.Create(
            null, core, recorder, repo, options, NullLogger<FileByFileReviewOrchestrator>.Instance, pipeline, null, null, null, null, null, null,
            complexityClassifier: classifier,
            structuralAnalyzer: analyzer ?? new RoslynSyntaxStructuralAnalyzer(
                Microsoft.Extensions.Options.Options.Create(options), NullLogger<RoslynSyntaxStructuralAnalyzer>.Instance));
        var planner = new FileReviewDispatchPlanner(
            repo, recorder, reviewer, options, NullLogger<FileByFileReviewOrchestrator>.Instance,
            spendingLimit: spendingLimit ?? (budgetExhaustedSignal is null ? null : new SignalSpendingLimit(budgetExhaustedSignal)),
            fileReviewConcurrency: fileReviewConcurrency);
        context ??= new ReviewSystemContext(null, [], null) { GroupFileReviews = enabled };
        var chat = Substitute.For<IChatClient>();
        return new DispatchFixture(job, core, recorder, groupProtocolId, () => planner.ExecuteAsync(job, pr, context, chat, CancellationToken.None));
    }

    // Reached once both files are reviewed. The host decides what the result reports.
    private sealed class LimitReachedByTheReview(ReviewSpending? reported) : IReviewSpendingLimit
    {
        public int ReviewedFiles { get; set; }

        public bool IsReached => this.ReviewedFiles >= 2;

        public ReviewSpending? Spending => reported;
    }

    private sealed record DispatchFixture(
        ReviewJob Job,
        IAiReviewCore Core,
        IProtocolRecorder Recorder,
        Guid GroupProtocolId,
        Func<Task<FileReviewDispatchPlanner.FileReviewDispatchResult>> Dispatch);
}
