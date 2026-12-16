// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Services;

public partial class ReviewOrchestrationServiceTests
{
    private static (
        IReviewJobExecutionStore jobs,
        IPullRequestFetcher prFetcher,
        IFileByFileReviewOrchestrator orchestrator,
        ICodeReviewPublicationService commentPoster,
        IReviewAssignmentService reviewerManager,
        IClientRegistry clientRegistry,
        IReviewPrScanRepository prScanRepository,
        IRepositoryInstructionFetcher instructionFetcher,
        IRepositoryInstructionEvaluator instructionEvaluator,
        ILogger<ReviewOrchestrationService> logger) CreateDeps()
    {
        var prScanRepository = Substitute.For<IReviewPrScanRepository>();
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));
        var clientRegistry = new ClientRegistryBuilder().Build();
        clientRegistry.ReviewSettings().WithBehaviour(behaviour => behaviour with { CommentResolutionBehavior = CommentResolutionBehavior.Silent });
        clientRegistry.ReviewSettings().WithBehaviour(behaviour => behaviour with { CustomSystemMessage = null });
        clientRegistry.ReviewSettings().WithPublication(publication => publication with { ScmCommentPostingEnabled = true });
        var instructionFetcher = Substitute.For<IRepositoryInstructionFetcher>();
        instructionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]));
        var instructionEvaluator = Substitute.For<IRepositoryInstructionEvaluator>();
        instructionEvaluator
            .EvaluateRelevanceAsync(
                Arg.Any<IReadOnlyList<RepositoryInstruction>>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]));
        var prFetcher = Substitute.For<IPullRequestFetcher>();
        prFetcher.FetchRefAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PullRequestRef("feature/test", "main", PrStatus.Active)));

        // The store deletes a skipped job and completes a published one unless its stored status records a stop, and
        // these jobs record none.
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);
        return (
            jobs,
            prFetcher,
            Substitute.For<IFileByFileReviewOrchestrator>(),
            CreateCommentPoster(),
            CreateReviewerManager(),
            clientRegistry,
            prScanRepository,
            instructionFetcher,
            instructionEvaluator,
            Substitute.For<ILogger<ReviewOrchestrationService>>());
    }

    private static ICodeReviewPublicationService CreateCommentPoster()
    {
        var commentPoster = Substitute.For<ICodeReviewPublicationService>();
        commentPoster.Provider.Returns(ScmProvider.AzureDevOps);
        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(callInfo =>
            {
                var result = callInfo.Arg<ReviewResult>();
                return Task.FromResult(
                    ReviewCommentPostingDiagnosticsDto.Empty(
                            result.Comments.Count + result.CarriedForwardCandidatesSkipped,
                            result.CarriedForwardCandidatesSkipped) with
                        {
                            PostedCount = result.Comments.Count,
                        });
            });

        return commentPoster;
    }

    private static IReviewAssignmentService CreateReviewerManager()
    {
        var reviewerManager = Substitute.For<IReviewAssignmentService>();
        reviewerManager.Provider.Returns(ScmProvider.AzureDevOps);
        reviewerManager.AddOptionalReviewerAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        return reviewerManager;
    }

    private static IReviewThreadStatusWriter CreateThreadStatusWriter()
    {
        var threadStatusWriter = Substitute.For<IReviewThreadStatusWriter>();
        threadStatusWriter.Provider.Returns(ScmProvider.AzureDevOps);
        threadStatusWriter.UpdateThreadStatusAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewThreadRef>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        return threadStatusWriter;
    }

    private static IReviewThreadReplyPublisher CreateThreadReplyPublisher()
    {
        var threadReplyPublisher = Substitute.For<IReviewThreadReplyPublisher>();
        threadReplyPublisher.Provider.Returns(ScmProvider.AzureDevOps);
        threadReplyPublisher.ReplyAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewThreadRef>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        return threadReplyPublisher;
    }

    private static ICodeReviewQueryService CreateCodeReviewQueryService()
    {
        var queryService = Substitute.For<ICodeReviewQueryService>();
        queryService.Provider.Returns(ScmProvider.AzureDevOps);
        queryService.GetLatestRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewRevision?>(null));

        return queryService;
    }

    private static IScmProviderRegistry CreateProviderRegistry(
        ICodeReviewPublicationService commentPoster,
        IReviewAssignmentService reviewerManager,
        ICodeReviewQueryService? queryService = null,
        IReviewThreadStatusWriter? threadStatusWriter = null,
        IReviewThreadReplyPublisher? threadReplyPublisher = null)
    {
        var statusWriter = threadStatusWriter ?? CreateThreadStatusWriter();
        var replyPublisher = threadReplyPublisher ?? CreateThreadReplyPublisher();
        var reviewQueryService = queryService ?? CreateCodeReviewQueryService();
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.GetCodeReviewQueryService(Arg.Any<ScmProvider>()).Returns(reviewQueryService);
        registry.GetCodeReviewPublicationService(Arg.Any<ScmProvider>()).Returns(commentPoster);
        registry.GetReviewAssignmentService(Arg.Any<ScmProvider>()).Returns(reviewerManager);
        registry.GetReviewThreadStatusWriter(Arg.Any<ScmProvider>()).Returns(statusWriter);
        registry.GetReviewThreadReplyPublisher(Arg.Any<ScmProvider>()).Returns(replyPublisher);
        registry.GetRegisteredCapabilities(Arg.Any<ScmProvider>())
            .Returns(
            [
                "reviewAssignment",
                "reviewThreadStatus",
                "reviewThreadReply",
            ]);

        return registry;
    }

    private static IReviewContextToolsFactory CreateDefaultReviewContextToolsFactory()
    {
        var reviewContextToolsFactory = Substitute.For<IReviewContextToolsFactory>();
        reviewContextToolsFactory
            .Create(Arg.Any<ReviewContextToolsRequest>())
            .Returns(Substitute.For<IReviewContextTools>());
        return reviewContextToolsFactory;
    }

    private static ReviewJob CreateJob()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "1", null));
        return job;
    }

    private static PullRequest CreatePullRequest(
        IReadOnlyList<PrCommentThread>? threads = null,
        Guid? authorizedIdentityId = null,
        string? authorizedIdentityName = null)
    {
        return new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile>().AsReadOnly(),
            PrStatus.Active,
            threads,
            AuthorizedIdentityId: authorizedIdentityId,
            AuthorizedIdentityName: authorizedIdentityName);
    }

    private static ReviewResult CreateReviewResult()
    {
        return new ReviewResult("Summary", new List<ReviewComment>().AsReadOnly());
    }

    private static ReviewOrchestrationService CreateService(
        IReviewJobExecutionStore jobs,
        IPullRequestFetcher prFetcher,
        IFileByFileReviewOrchestrator orchestrator,
        ICodeReviewPublicationService commentPoster,
        IReviewAssignmentService reviewerManager,
        IClientRegistry clientRegistry,
        IReviewPrScanRepository prScanRepository,
        ILogger<ReviewOrchestrationService> logger,
        IRepositoryInstructionFetcher? instructionFetcher = null,
        IRepositoryInstructionEvaluator? instructionEvaluator = null,
        IRepositoryExclusionFetcher? exclusionFetcher = null,
        IProtocolRecorder? protocolRecorder = null,
        IReviewContextToolsFactory? reviewContextToolsFactory = null,
        ICodeReviewQueryService? queryService = null,
        IReviewThreadStatusWriter? threadStatusWriter = null,
        IReviewThreadReplyPublisher? threadReplyPublisher = null,
        IProviderActivationService? providerActivationService = null,
        IAiRuntimeResolver? aiRuntimeResolver = null,
        IClientScmConnectionRepository? scmConnectionRepository = null,
        IPostedCommentOriginStore? postedCommentOriginStore = null,
        IReviewRepositoryWorkspaceManager? workspaceManager = null,
        IReviewAdmissionNotice? admissionNotice = null,
        ICodeInsightFindingIngestionService? codeInsightFindingIngestionService = null,
        ISkippedReviewJobStore? skippedJobs = null,
        IBudgetCapsProvider? budgetCapsProvider = null,
        IReviewSpendAccumulator? spendAccumulator = null,
        IBudgetScopeAccessor? budgetScopeAccessor = null,
        IExecutionAdmission? executionAdmission = null,
        IExecutionScopeAccessor? executionScopeAccessor = null)
    {
        var fetcher = instructionFetcher ?? CreateDefaultInstructionFetcher();
        var evaluator = instructionEvaluator ?? CreateDefaultInstructionEvaluator();
        var exclusionFetcherResolved = exclusionFetcher ?? CreateDefaultExclusionFetcher();
        var reviewContextToolsFactoryResolved = reviewContextToolsFactory ?? CreateDefaultReviewContextToolsFactory();
        var providerRegistry = CreateProviderRegistry(
            commentPoster,
            reviewerManager,
            queryService,
            threadStatusWriter,
            threadReplyPublisher);

        return new ReviewOrchestrationServiceBuilder
        {
            Jobs = jobs,
            PrFetcher = prFetcher,
            ProviderRegistry = providerRegistry,
            ClientRegistry = clientRegistry,
            PrScanRepository = prScanRepository,
            ProtocolRecorder = protocolRecorder ?? Substitute.For<IProtocolRecorder>(),
            ReviewContextToolsFactory = reviewContextToolsFactoryResolved,
            InstructionFetcher = fetcher,
            ExclusionFetcher = exclusionFetcherResolved,
            InstructionEvaluator = evaluator,
            Options = Substitute.For<IOptions<AiReviewOptions>>(),
            Logger = logger,
            AiRuntimeResolver = aiRuntimeResolver ?? AiConnectionTestFactory.CreateChatRuntimeResolver(),
            FileByFileReviewOrchestrator = orchestrator,
            ProviderActivationService = providerActivationService,
            WorkspaceManager = workspaceManager,
            ScmConnectionRepository = scmConnectionRepository,
            PostedCommentOriginStore = postedCommentOriginStore,
            AdmissionNotice = admissionNotice,
            CodeInsightFindingIngestionService = codeInsightFindingIngestionService,
            SkippedJobs = skippedJobs,
            BudgetCapsProvider = budgetCapsProvider,
            SpendAccumulator = spendAccumulator,
            BudgetScopeAccessor = budgetScopeAccessor,
            ExecutionAdmission = executionAdmission,
            ExecutionScopeAccessor = executionScopeAccessor,
        }.Build();
    }

    private static Task AssertReviewPublishedAsync(
        ICodeReviewPublicationService commentPoster,
        ReviewJob job,
        Func<ReviewResult, bool>? resultMatch = null)
    {
        var publishCalls = commentPoster.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ICodeReviewPublicationService.PublishReviewAsync))
            .Where(call =>
            {
                var arguments = call.GetArguments();
                return arguments.Length == 7 &&
                       arguments[0] is Guid clientId &&
                       clientId == job.ClientId &&
                       Equals(arguments[1], job.CodeReviewReference) &&
                       arguments[3] is ReviewResult result &&
                       (resultMatch is null || resultMatch(result));
            })
            .ToList();

        Assert.Single(publishCalls);
        return Task.CompletedTask;
    }

    private static Task AssertReviewNotPublishedAsync(ICodeReviewPublicationService commentPoster)
    {
        Assert.DoesNotContain(
            commentPoster.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(ICodeReviewPublicationService.PublishReviewAsync));
        return Task.CompletedTask;
    }

    private static Task AssertReviewerAssignedAsync(
        IReviewAssignmentService reviewerManager,
        ReviewJob job,
        Guid reviewerId)
    {
        return reviewerManager.Received(1)
            .AddOptionalReviewerAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Is<ReviewerIdentity>(reviewer => reviewer.ExternalUserId == reviewerId.ToString("D")),
                Arg.Any<CancellationToken>());
    }

    private static Task AssertReviewerNotAssignedAsync(IReviewAssignmentService reviewerManager)
    {
        return reviewerManager.DidNotReceiveWithAnyArgs()
            .AddOptionalReviewerAsync(default, default!, default!);
    }

    private static IRepositoryInstructionFetcher CreateDefaultInstructionFetcher()
    {
        var fetcher = Substitute.For<IRepositoryInstructionFetcher>();
        fetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]));
        return fetcher;
    }

    private static IRepositoryInstructionEvaluator CreateDefaultInstructionEvaluator()
    {
        var evaluator = Substitute.For<IRepositoryInstructionEvaluator>();
        evaluator
            .EvaluateRelevanceAsync(
                Arg.Any<IReadOnlyList<RepositoryInstruction>>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]));
        return evaluator;
    }

    private static IRepositoryExclusionFetcher CreateDefaultExclusionFetcher()
    {
        var fetcher = Substitute.For<IRepositoryExclusionFetcher>();
        fetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));
        return fetcher;
    }

    /// <summary>Set up the clientRegistry to return a configured provider reviewer identity for the given job.</summary>
    private static void SetupReviewerIdReturns(IClientRegistry clientRegistry, ReviewJob job, Guid reviewerId)
    {
        var reviewerIdentity = new ReviewerIdentity(
            job.ProviderHost,
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            false);

        clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewerIdentity));
        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(reviewerIdentity));
    }

    private static bool HasReviewPostingFailureDiagnostics(string? details, ReviewJob job)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return false;
        }

        using var document = JsonDocument.Parse(details);
        var root = document.RootElement;

        return root.GetProperty("operation").GetString() == "publish_review_result" &&
               root.GetProperty("jobId").GetGuid() == job.Id &&
               root.GetProperty("pullRequestId").GetInt32() == job.PullRequestId &&
               root.GetProperty("iterationId").GetInt32() == job.IterationId &&
               root.GetProperty("repositoryId").GetString() == job.RepositoryId &&
               root.GetProperty("clientId").GetGuid() == job.ClientId;
    }

    private static bool HasDedupSummaryDiagnostics(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return false;
        }

        using var document = JsonDocument.Parse(details);
        var root = document.RootElement;

        return root.GetProperty("candidateCount").GetInt32() == 2 &&
               root.GetProperty("carriedForwardCandidatesSkipped").GetInt32() == 1 &&
               root.GetProperty("usedFallbackChecks").GetBoolean();
    }

    private static bool HasDedupDegradedDiagnostics(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return false;
        }

        using var document = JsonDocument.Parse(details);
        var root = document.RootElement;

        return root.GetProperty("cause").GetString() ==
               "Historical duplicate protection ran without thread-memory embeddings." &&
               root.GetProperty("degradedComponents")
                   .EnumerateArray()
                   .Any(item => item.GetString() == "thread_memory_embedding") &&
               root.GetProperty("fallbackChecks")
                   .EnumerateArray()
                   .Any(item => item.GetString() == "deterministic_text_similarity") &&
               root.GetProperty("affectedCandidateCount").GetInt32() == 1 &&
               root.GetProperty("reviewContinued").GetBoolean();
    }

    [Fact]
    public async Task ProcessAsync_PullRequestOverTheChangedFileBound_RefusesBeforeAnyModelCallAndPostsTheReason()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest() with
        {
            ChangedFiles = new List<ChangedFile>
            {
                new("a.cs", ChangeType.Edit, "a", "+a"),
                new("b.cs", ChangeType.Edit, "b", "+b"),
                new("c.cs", ChangeType.Edit, "c", "+c"),
            }.AsReadOnly(),
        };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxChangedFiles: 1));
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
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
            .Returns(pr);

        var notice = Substitute.For<IReviewAdmissionNotice>();
        var service = CreateService(
            jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger,
            admissionNotice: notice);

        await service.ProcessAsync(job, CancellationToken.None);

        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(default!, default!, default!, default, default);
        await jobs.Received(1).SetAdmissionRefusedAsync(
            job.Id,
            Arg.Is<string>(reason => reason.Contains("3 changed files", StringComparison.Ordinal)
                                     && reason.Contains("limit of 1", StringComparison.Ordinal)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await notice.Received(1).PostAsync(
            Arg.Is<ReviewJob>(refused => refused.Id == job.Id),
            Arg.Is<string>(reason => reason.Contains("3 changed files", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyList<PrCommentThread>?>(),
            Arg.Any<CancellationToken>());
    }

    // Each file stays under the bound of three changed lines, but the pull request as a whole has six. The bound
    // applies to the sum over all files.
    [Fact]
    public async Task ProcessAsync_ChangedLinesOverTheBoundOnlyInSum_RefusesTheReview()
    {
        var (jobs, orchestrator) = await ProcessWithAdmissionPolicyAsync(
            new ReviewAdmissionPolicy(MaxChangedLines: 3),
            new ChangedFile("a.cs", ChangeType.Edit, "a", "+a1\n+a2"),
            new ChangedFile("b.cs", ChangeType.Edit, "b", "+b1\n+b2"),
            new ChangedFile("c.cs", ChangeType.Edit, "c", "+c1\n-c2"));

        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(default!, default!, default!, default, default);
        await jobs.Received(1).SetAdmissionRefusedAsync(
            Arg.Any<Guid>(),
            Arg.Is<string>(reason => reason.Contains("6 changed lines", StringComparison.Ordinal)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    // Each diff has ten bytes and stays under the bound of 25 bytes, but the three diffs together have 30.
    [Fact]
    public async Task ProcessAsync_DiffBytesOverTheBoundOnlyInSum_RefusesTheReview()
    {
        var (jobs, orchestrator) = await ProcessWithAdmissionPolicyAsync(
            new ReviewAdmissionPolicy(MaxDiffBytes: 25),
            new ChangedFile("a.cs", ChangeType.Edit, "a", "+aaaaaaaaa"),
            new ChangedFile("b.cs", ChangeType.Edit, "b", "+bbbbbbbbb"),
            new ChangedFile("c.cs", ChangeType.Edit, "c", "+ccccccccc"));

        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(default!, default!, default!, default, default);
        await jobs.Received(1).SetAdmissionRefusedAsync(
            Arg.Any<Guid>(),
            Arg.Is<string>(reason => reason.Contains("the diff is 30 bytes", StringComparison.Ordinal)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    // The repository uses the built-in exclusion rules, which exclude a migration designer file from review. The
    // excluded file does not count against the bound of one changed file.
    [Fact]
    public async Task ProcessAsync_ExcludedFileDoesNotCountAgainstTheChangedFileBound()
    {
        var (jobs, orchestrator) = await ProcessWithAdmissionPolicyAsync(
            new ReviewAdmissionPolicy(MaxChangedFiles: 1),
            ReviewExclusionRules.Default,
            new ChangedFile("src/a.cs", ChangeType.Edit, "a", "+a"),
            new ChangedFile("src/Migrations/20260101_Init.Designer.cs", ChangeType.Edit, "m", "+m"));

        await jobs.DidNotReceiveWithAnyArgs().SetAdmissionRefusedAsync(default, default!, default, default);
        await orchestrator.Received(1).ReviewAsync(
            Arg.Any<ReviewJob>(), Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>(), Arg.Any<IChatClient?>());
    }

    private static async Task<(IReviewJobExecutionStore Jobs, IFileByFileReviewOrchestrator Orchestrator)>
        ProcessWithAdmissionPolicyAsync(ReviewAdmissionPolicy policy, params ChangedFile[] changedFiles)
    {
        return await ProcessWithAdmissionPolicyAsync(policy, ReviewExclusionRules.Empty, changedFiles);
    }

    private static async Task<(IReviewJobExecutionStore Jobs, IFileByFileReviewOrchestrator Orchestrator)>
        ProcessWithAdmissionPolicyAsync(
            ReviewAdmissionPolicy policy,
            ReviewExclusionRules exclusionRules,
            params ChangedFile[] changedFiles)
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest() with { ChangedFiles = changedFiles.ToList().AsReadOnly() };
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithAdmission(policy);
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        prFetcher.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(), Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(), Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());
        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(exclusionRules);

        var service = CreateService(
            jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger,
            exclusionFetcher: exclusionFetcher,
            admissionNotice: Substitute.For<IReviewAdmissionNotice>());

        await service.ProcessAsync(job, CancellationToken.None);
        return (jobs, orchestrator);
    }

    // The bound rides on the preparation request, because the transfer it stops happens there. Nothing on this
    // path can weigh a repository before it is fetched.
    [Fact]
    public async Task ProcessAsync_CarriesTheClientsRepositorySizeBoundOnTheWorkspaceRequest()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest() with
        {
            ChangedFiles = new List<ChangedFile> { new("a.cs", ChangeType.Edit, "a", "+a") }.AsReadOnly(),
        };
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 2_048));
        prFetcher.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(), Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(), Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var workspaceManager = ReviewOrchestrationServiceBuilder.PreparedWorkspaces();
        var service = CreateService(
            jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger,
            workspaceManager: workspaceManager);

        await service.ProcessAsync(job, CancellationToken.None);

        await workspaceManager.Received(1).PrepareAsync(
            Arg.Is<ReviewRepositoryWorkspaceRequest>(request => request.MaxRepositoryMegabytes == 2_048),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_RepositoryPassedTheBoundWhileItWasFetched_RefusesItAndPostsTheReason()
    {
        const string privateFailureDetail = "fetch failed in /private/workspace using credential=private-token";
        const string expectedReason = "Review not started: the repository reached 4,096 MB while it was fetched and "
                                      + "exceeds the limit of 2,048 MB. Raise the limit to review this repository.";
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 2_048));
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var workspaceManager = Substitute.For<IReviewRepositoryWorkspaceManager>();
        workspaceManager.PrepareAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewRepositoryWorkspacePreparationResult(
                    null,
                    new ReviewWorkspaceFailure(
                        "fetch",
                        "repository_over_size_limit",
                        privateFailureDetail,
                        Retryable: false,
                        FallbackApplied: false,
                        new ReviewRepositorySizeBreach(4_096, 2_048))));
        var notice = Substitute.For<IReviewAdmissionNotice>();

        var service = CreateService(
            jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger,
            workspaceManager: workspaceManager,
            admissionNotice: notice);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetAdmissionRefusedAsync(
            job.Id,
            expectedReason,
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await notice.Received(1).PostAsync(
            Arg.Is<ReviewJob>(refused => refused.Id == job.Id),
            expectedReason,
            Arg.Any<IReadOnlyList<PrCommentThread>?>(),
            Arg.Any<CancellationToken>());

        // Preparation is where the review ended, so nothing fetched the pull request's content and no model
        // call was made.
        await prFetcher.DidNotReceiveWithAnyArgs().FetchAsync(default!, default!, default!, default, default, default, default, default, default, default);
        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task ProcessAsync_DiffCarryingNonAsciiText_IsMeasuredInUtf8Bytes()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        // 100 accented characters are 100 UTF-16 code units and 200 UTF-8 bytes. A bound of 150 binds only
        // when the measurement counts the bytes the diff is sent as.
        var unifiedDiff = new string('\u00e9', 100);
        var pr = CreatePullRequest() with
        {
            ChangedFiles = new List<ChangedFile> { new("a.cs", ChangeType.Edit, "a", unifiedDiff) }.AsReadOnly(),
        };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxDiffBytes: 150));
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        prFetcher.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>())
            .Returns(pr);

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetAdmissionRefusedAsync(
            job.Id,
            Arg.Is<string>(reason => reason.Contains("200 bytes", StringComparison.Ordinal)
                                     && reason.Contains("limit of 150 bytes", StringComparison.Ordinal)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task ProcessAsync_PullRequestUnderEveryBound_ReviewsAsUsual()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest() with
        {
            ChangedFiles = new List<ChangedFile> { new("a.cs", ChangeType.Edit, "a", "+a") }.AsReadOnly(),
        };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        // Every bound the in-process path measures, each one comfortably above what this pull request is.
        clientRegistry.ReviewSettings().WithAdmission(
            new ReviewAdmissionPolicy(
                MaxChangedFiles: 150,
                MaxChangedLines: 20_000,
                MaxDiffBytes: 4_000_000,
                MaxReviewsPerPullRequestPerHour: 4,
                MaxRepositoryMegabytes: 2_048));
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.DidNotReceive().SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await orchestrator.Received(1).ReviewAsync(
            Arg.Any<ReviewJob>(), Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(),
            Arg.Any<CancellationToken>(), Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_AiException_TransitionsJobToFailed()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Throws(new Exception("AI error"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await jobs.Received(1).SetFailedAsync(job.Id, Arg.Is<string>(s => s.Contains("AI error")));
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>());
    }

    // The budget scope and the execution scope are ambient values of the call context. A model call made by the file
    // reviews enforces the caps and the stop only when it runs in both scopes.
    [Fact]
    public async Task ProcessAsync_TheFileReviewsRunInTheBudgetScopeAndTheExecutionScopeOfTheJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var tenant = Guid.NewGuid();
        clientRegistry.GetTenantIdAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns(tenant);
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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

        var budgetScopes = new CountingBudgetScopeAccessor();
        var executionScopes = new CountingExecutionScopeAccessor();
        var closedDuringReview = -1;
        BudgetScope? budgetDuringReview = null;
        ExecutionScope? executionDuringReview = null;
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(_ =>
            {
                budgetDuringReview = budgetScopes.Current;
                executionDuringReview = executionScopes.Current;
                closedDuringReview = budgetScopes.Handles.Closed + executionScopes.Handles.Closed;
                return CreateReviewResult();
            });

        var caps = Substitute.For<IBudgetCapsProvider>();
        caps.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        var spend = Substitute.For<IReviewSpendAccumulator>();
        spend.GetBaselineAsync(default!, default, default)
            .ReturnsForAnyArgs(new ReviewSpendBaseline(ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None));
        var admission = Substitute.For<IExecutionAdmission>();
        admission.IsActive.Returns(true);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            budgetCapsProvider: caps,
            spendAccumulator: spend,
            budgetScopeAccessor: budgetScopes,
            executionAdmission: admission,
            executionScopeAccessor: executionScopes);

        await service.ProcessAsync(job, CancellationToken.None);

        Assert.NotNull(budgetDuringReview);
        Assert.Equal(5m, budgetDuringReview.Caps.IncrementHardCapUsd);
        Assert.NotNull(executionDuringReview);
        Assert.Equal(job.Id, executionDuringReview.Identity.Id);
        Assert.Equal(tenant, executionDuringReview.TenantId);
        Assert.Equal(0, closedDuringReview);

        // The scopes are AsyncLocal values, so the test method cannot see from Current whether ProcessAsync closed
        // them. The counted handles show that ProcessAsync opened and closed each scope once.
        Assert.Equal((1, 1), (budgetScopes.Handles.Opened, budgetScopes.Handles.Closed));
        Assert.Equal((1, 1), (executionScopes.Handles.Opened, executionScopes.Handles.Closed));
    }

    // A hard-cap refusal relayed from the control plane names the condition without carrying the cap, and
    // this replica holds no scope to name it either. The job is still finalised as budget-exceeded, because a
    // retry of a failed job meets the same cap and spends another attempt reaching it. The cap detail stays
    // empty: a threshold and a spend written here would report a cap the client never configured.
    [Fact]
    public async Task ProcessAsync_HardCapRefusedWithoutNamingTheCap_FinalisesTheJobAsBudgetExceededWithNoCapDetail()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Throws(new BudgetHardCapReachedException(null));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetBudgetExceededAsync(
            job.Id,
            null,
            BudgetCapKind.Hard,
            null,
            null,
            Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // A budget-exceeded job that also records a result would read as a review that finished, and the
        // partial findings would be published as a complete answer.
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_DisabledProvider_FailsJobWithoutFetchingPullRequest()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var providerActivationService = Substitute.For<IProviderActivationService>();
        providerActivationService.IsEnabledAsync(job.Provider, Arg.Any<CancellationToken>())
            .Returns(false);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            providerActivationService: providerActivationService);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .SetFailedAsync(
                job.Id,
                Arg.Is<string>(message => message.Contains("disabled", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<CancellationToken>());
        await prFetcher.DidNotReceiveWithAnyArgs()
            .FetchAsync(null!, null!, null!, 0, 0);
        await AssertReviewNotPublishedAsync(commentPoster);
        await AssertReviewerNotAssignedAsync(reviewerManager);
    }

    [Fact]
    public async Task ProcessAsync_ResolvesTheReviewRuntime_AndRecordsItsConnectionAndModel()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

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
            .Returns(pr);

        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var chatClient = Substitute.For<IChatClient>();
        var model = AiConnectionTestFactory.CreateChatModel("gpt-4.1");
        var binding = AiConnectionTestFactory.CreateBinding(AiPurpose.ReviewDefault, model);
        var connection = AiConnectionTestFactory.CreateConnection(job.ClientId, [model], [binding]);
        var resolvedRuntime = Substitute.For<IResolvedAiChatRuntime>();
        resolvedRuntime.Connection.Returns(connection);
        resolvedRuntime.Model.Returns(model);
        resolvedRuntime.Binding.Returns(binding);
        resolvedRuntime.ChatClient.Returns(chatClient);

        var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
        aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .Returns(resolvedRuntime);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            aiRuntimeResolver: aiRuntimeResolver);

        await service.ProcessAsync(job, CancellationToken.None);

        await aiRuntimeResolver.Received(1)
            .ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>());
        await jobs.Received(1)
            .UpdateAiConfigAsync(job.Id, connection.Id, model.RemoteModelId, Arg.Any<CancellationToken>(), Arg.Any<float?>());
    }

    // A review whose model sits on a profile this host cannot serve stops at resolution: the refusal becomes the
    // job's failure reason so an operator reads what to install, and the job is never dispatched, so nothing
    // repeats the attempt on a configuration that has not changed.
    [Fact]
    public async Task ProcessAsync_RuntimeResolverRefusesAnUnavailableConnection_FailsTheJobWithTheRefusal()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var connection = AiConnectionTestFactory.CreateConnection(job.ClientId, [], [], "Quarantined Connection");
        var refusal = new AiConnectionUnavailableException(
            connection,
            new AiConnectionAvailabilityDto(
                AiConnectionAvailabilityState.Unavailable,
                AiConnectionUnavailableReason.ProviderFamilyAbsent,
                "ContosoLlm",
                []));

        var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
        aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .ThrowsAsync(refusal);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            aiRuntimeResolver: aiRuntimeResolver);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .SetFailedAsync(
                job.Id,
                Arg.Is<string>(message => message.Contains("Quarantined Connection", StringComparison.Ordinal)
                                          && message.Contains("ContosoLlm", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await jobs.DidNotReceive().UpdateRetryCountAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_RuntimeResolverReportsNoBinding_FailsJobBeforeReviewDispatch()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
        aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .ThrowsAsync(new AiPurposeBindingNotConfiguredException(AiPurpose.ReviewDefault));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            aiRuntimeResolver: aiRuntimeResolver);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await jobs.Received(1)
            .SetFailedAsync(
                job.Id,
                Arg.Is<string>(message => message.Contains(
                    "No active AI binding is configured",
                    StringComparison.OrdinalIgnoreCase)),
                Arg.Any<CancellationToken>());
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    // A stop, a host shutdown and a lost lease all arrive as a cancelled token, and the worker that owns the job
    // tells them apart and finalizes each one differently. Failing the job here would overwrite what it recorded
    // and would report a cancelled review as a broken connection.
    [Fact]
    public async Task ProcessAsync_RuntimeResolutionCancelled_LeavesFinalizingTheJobToItsWorker()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
        aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            aiRuntimeResolver: aiRuntimeResolver);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProcessAsync(job, cancellation.Token));

        await jobs.DidNotReceive()
            .SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // A provider that times out raises a cancellation with nothing cancelled. That is a failure of the review,
    // not a stop, so the job still has to be failed with what went wrong.
    [Fact]
    public async Task ProcessAsync_RuntimeResolutionTimesOutWithNothingCancelled_FailsTheJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
        aiRuntimeResolver.ResolveChatRuntimeAsync(job.ClientId, AiPurpose.ReviewDefault, Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            aiRuntimeResolver: aiRuntimeResolver);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .SetFailedAsync(
                job.Id,
                Arg.Is<string>(message => message.Contains("HttpClient.Timeout", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
    }

    // T025 — AddOptionalReviewerAsync is called with client's ReviewerId before PostAsync

    // T007 (US1) — reviewContextToolsFactory.Create is called with pr.SourceBranch as the 4th argument
    [Fact]
    public async Task ProcessAsync_PassesPrSourceBranchToReviewContextToolsFactory()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        const string expectedSourceBranch = "refs/heads/feature/my-pr";
        var pr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            expectedSourceBranch,
            "main",
            new List<ChangedFile>().AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(new ReviewResult("Summary", new List<ReviewComment>().AsReadOnly()));

        var reviewContextToolsFactory = CreateDefaultReviewContextToolsFactory();

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            CreateDefaultExclusionFetcher(),
            reviewContextToolsFactory: reviewContextToolsFactory);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert — 4th arg (sourceBranch) must be the PR's source branch
        reviewContextToolsFactory.Received(1)
            .Create(Arg.Is<ReviewContextToolsRequest>(request => request.SourceBranch == expectedSourceBranch));
    }

    [Fact]
    public async Task ProcessAsync_CallsAddOptionalReviewerBeforePostAsync()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();
        var reviewerId = Guid.NewGuid();

        SetupReviewerIdReturns(clientRegistry, job, reviewerId);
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var callOrder = new List<string>();
        reviewerManager.AddOptionalReviewerAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(_ => callOrder.Add("reviewer"));

        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty(result.Comments.Count)))
            .AndDoes(_ => callOrder.Add("post"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);
        await service.ProcessAsync(job, CancellationToken.None);

        Assert.Equal(["reviewer", "post"], callOrder);
    }

    [Fact]
    public async Task ProcessAsync_CommentPostException_TransitionsJobToFailed()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();
        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        var protocolId = Guid.NewGuid();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(protocolId);

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);
        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Throws(new Exception("Comment post error"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            protocolRecorder: protocolRecorder);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await jobs.Received(1).SetFailedAsync(job.Id, Arg.Is<string>(s => s.Contains("Comment post error")));
        await protocolRecorder.Received(1)
            .RecordMemoryEventAsync(
                protocolId,
                "memory_operation_failed",
                Arg.Is<string?>(details => HasReviewPostingFailureDiagnostics(details, job)),
                Arg.Is<string?>(error => error != null
                                         && error.Contains(
                                             "Failed while posting the review result",
                                             StringComparison.OrdinalIgnoreCase)
                                         && error.Contains("Comment post error", StringComparison.OrdinalIgnoreCase)),
                Arg.Any<CancellationToken>());
        await protocolRecorder.Received(1)
            .SetCompletedAsync(protocolId, "Failed", 0, 0, 0, 0, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_ScmCommentPostingDisabled_DoesNotPublishReviewButStillPersistsResult()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(Guid.NewGuid());

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = new ReviewResult("Summary", [new ReviewComment("src/Foo.cs", 42, CommentSeverity.Warning, "Issue")]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithPublication(publication => publication with { ScmCommentPostingEnabled = false });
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            protocolRecorder: protocolRecorder);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewNotPublishedAsync(commentPoster);
        await jobs.Received(1).SetResultAsync(job.Id, Arg.Is<ReviewResult>(posted => posted.Summary == result.Summary));
        await protocolRecorder.Received()
            .SetCompletedAsync(Arg.Any<Guid>(), "Completed", 0, 0, 0, 0, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_ScmCommentPostingReEnabled_PublishesReview()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = new ReviewResult("Summary", [new ReviewComment("src/Foo.cs", 42, CommentSeverity.Warning, "Issue")]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithPublication(publication => publication with { ScmCommentPostingEnabled = true });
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(commentPoster, job);
    }

    [Fact]
    public async Task ProcessAsync_FetchException_TransitionsJobToFailed()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Throws(new Exception("ADO fetch error"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await jobs.Received(1).SetFailedAsync(job.Id, Arg.Is<string>(s => s.Contains("ADO fetch error")));
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>());
    }

    // T032 — missing configured reviewer identity still allows review using authenticated connection identity

    [Fact]
    public async Task ProcessAsync_NullReviewerId_SkipsAssignmentAndPublishesUsingAuthorizedIdentity()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var clientId = Guid.NewGuid();
        var job = new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var reviewResult = CreateReviewResult();
        var pr = CreatePullRequest(authorizedIdentityName: "propr-review[bot]");

        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(null));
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(reviewResult);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewerNotAssignedAsync(reviewerManager);
        await jobs.Received(1).SetResultAsync(job.Id, reviewResult, Arg.Any<CancellationToken>());
        await commentPoster.Received(1)
            .PublishReviewAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Any<ReviewRevision>(),
                reviewResult,
                Arg.Is<ReviewerIdentity>(identity =>
                    identity.ExternalUserId == "propr-review[bot]" &&
                    identity.Login == "propr-review[bot]" &&
                    identity.DisplayName == "propr-review[bot]"),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>());
    }

    [Fact]
    public async Task ProcessAsync_PassesExistingThreadsToCommentPoster()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var threads = new List<PrCommentThread>
        {
            new(
                "1",
                "/src/Foo.cs",
                5,
                new List<PrThreadComment>
                {
                    new("Bot", "ERROR: Null ref."),
                }.AsReadOnly()),
        }.AsReadOnly();
        var pr = CreatePullRequest(threads);
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(commentPoster, job);
    }

    [Fact]
    public async Task ProcessAsync_PassesResolvedThreadHistoryToCommentPoster()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = CreateJob();
        var resolvedThreads = new List<PrCommentThread>
        {
            new(
                "8",
                "/src/Foo.cs",
                14,
                new List<PrThreadComment>
                {
                    new("Bot", "WARNING: Previous concern.", Guid.NewGuid()),
                }.AsReadOnly(),
                "Fixed"),
        }.AsReadOnly();

        var pr = CreatePullRequest(resolvedThreads);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(commentPoster, job);
    }

    [Fact]
    public async Task ProcessAsync_IncrementalReviewWithExistingSummary_StillPublishesFreshFindingsWithPublicationContext()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = CreateJob();
        var botSummaryThreads = new List<PrCommentThread>
        {
            new(
                "18",
                null,
                null,
                new List<PrThreadComment>
                {
                    new("Meister Bot", "**AI Review Summary**\n\nEarlier summary."),
                }.AsReadOnly()),
        }.AsReadOnly();

        var pr = CreatePullRequest(botSummaryThreads, authorizedIdentityName: "Meister Bot");
        var reviewResult = new ReviewResult(
            "Incremental summary should be suppressed.",
            [new ReviewComment("/src/Fresh.cs", 21, CommentSeverity.Warning, "Fresh finding.")]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(reviewResult);
        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(
                Task.FromResult(
                    new ReviewCommentPostingDiagnosticsDto
                    {
                        CandidateCount = 1,
                        PostedCount = 1,
                        SuppressedCount = 0,
                    }));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await commentPoster.Received(1)
            .PublishReviewAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Any<ReviewRevision>(),
                Arg.Is<ReviewResult>(published =>
                    published.Comments.Count == 1 &&
                    published.Comments[0].Message == "Fresh finding."),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Is<ReviewPublicationContext?>(context =>
                    context != null &&
                    context.ExistingThreads.Count == 1 &&
                    context.AuthorizedPublicationIdentity.DisplayName == "Meister Bot"));
    }

    [Fact]
    public async Task ProcessAsync_PostingDiagnostics_RecordDedupSummaryAndDegradedMode()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(Guid.NewGuid());

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var pr = CreatePullRequest();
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(
                new ReviewResult("Summary", [new ReviewComment("src/Foo.cs", 12, CommentSeverity.Warning, "Issue")])
                {
                    CarriedForwardCandidatesSkipped = 1,
                });

        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(
                Task.FromResult(
                    new ReviewCommentPostingDiagnosticsDto
                    {
                        CandidateCount = 2,
                        PostedCount = 1,
                        SuppressedCount = 1,
                        CarriedForwardCandidatesSkipped = 1,
                        SuppressionReasons = new Dictionary<string, int>
                        {
                            ["carried_forward_source"] = 1,
                        },
                        ConsideredOpenThreads = true,
                        ConsideredResolvedThreads = true,
                        FallbackChecks = ["deterministic_text_similarity"],
                        DegradedComponents = ["thread_memory_embedding"],
                        DegradedCause = "Historical duplicate protection ran without thread-memory embeddings.",
                        AffectedCandidateCount = 1,
                    }));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            protocolRecorder: protocolRecorder);

        await service.ProcessAsync(job, CancellationToken.None);

        await protocolRecorder.Received(1)
            .RecordDedupEventAsync(
                Arg.Any<Guid>(),
                "dedup_summary",
                Arg.Is<string?>(details => HasDedupSummaryDiagnostics(details)),
                Arg.Is<string?>(error => error == null),
                Arg.Any<CancellationToken>());

        await protocolRecorder.Received(1)
            .RecordDedupEventAsync(
                Arg.Any<Guid>(),
                "dedup_degraded_mode",
                Arg.Is<string?>(details => HasDedupDegradedDiagnostics(details)),
                Arg.Is<string?>(error => error == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_PostingDiagnostics_RecordsEachPublicationFailureWithProviderError()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(Guid.NewGuid());

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var pr = CreatePullRequest();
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(new ReviewResult("Summary", [new ReviewComment("src/Foo.cs", 12, CommentSeverity.Warning, "Issue")]));

        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(
                Task.FromResult(
                    new ReviewCommentPostingDiagnosticsDto
                    {
                        CandidateCount = 2,
                        PostedCount = 1,
                        FailedCount = 1,
                        PostingFailures =
                        [
                            new ReviewCommentPostingFailure("inline", "/src/Foo.cs", 12, "TF401027: rejected by provider"),
                        ],
                    }));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            protocolRecorder: protocolRecorder);

        await service.ProcessAsync(job, CancellationToken.None);

        await protocolRecorder.Received(1)
            .RecordPublicationEventAsync(
                Arg.Any<Guid>(),
                "publication_thread_post_failed",
                Arg.Is<string?>(details => details != null
                                           && details.Contains("/src/Foo.cs", StringComparison.Ordinal)
                                           && details.Contains("inline", StringComparison.Ordinal)),
                Arg.Is<string?>(error => error != null && error.Contains("TF401027", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_PublicationFullyFails_RecordsEachFailureFromThrowPath()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var protocolRecorder = Substitute.For<IProtocolRecorder>();
        protocolRecorder.BeginAsync(
                Arg.Any<Guid>(),
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<Guid?>(),
                Arg.Any<AiConnectionModelCategory?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(Guid.NewGuid());

        var job = CreateJob();
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var pr = CreatePullRequest();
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(new ReviewResult("Summary", [new ReviewComment("src/Foo.cs", 12, CommentSeverity.Warning, "Issue")]));

        // The real poster throws when every thread is rejected — the diagnostics are carried on the exception.
        var publicationFailure = new ReviewCommentPublicationFailedException(
            new ReviewCommentPostingDiagnosticsDto
            {
                CandidateCount = 1,
                PostedCount = 0,
                FailedCount = 1,
                PostingFailures =
                [
                    new ReviewCommentPostingFailure("inline", "/src/Foo.cs", 12, "TF401027: rejected by provider"),
                ],
            },
            [new InvalidOperationException("TF401027: rejected by provider")]);

        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(Task.FromException<ReviewCommentPostingDiagnosticsDto>(publicationFailure));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            protocolRecorder: protocolRecorder);

        await service.ProcessAsync(job, CancellationToken.None);

        // Even on the all-fail throw path, each failure is recorded with its provider error.
        await protocolRecorder.Received(1)
            .RecordPublicationEventAsync(
                Arg.Any<Guid>(),
                "publication_thread_post_failed",
                Arg.Is<string?>(details => details != null && details.Contains("/src/Foo.cs", StringComparison.Ordinal)),
                Arg.Is<string?>(error => error != null && error.Contains("TF401027", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>());

        // The failure is surfaced, not silently completed as a success.
        await protocolRecorder.Received()
            .RecordMemoryEventAsync(
                Arg.Any<Guid>(),
                "memory_operation_failed",
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_SummaryOnlyReviewWithNoComments_PublishesSummaryWithoutThreads()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(
                new ReviewResult(
                    "Summary-only findings:\n- ReviewComment.Message nullability concern was blocked by a known invariant.",
                    []));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 0
                      && result.Summary.Contains("blocked by a known invariant", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessAsync_VerificationAlignedSummary_PublishesOnlyThreadCommentsWhilePreservingSummaryText()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(
                new ReviewResult(
                    "Verification retained 1 publishable finding. Summary-only findings:\n- Potential architecture concern noted.",
                    [new ReviewComment("src/Foo.cs", 12, CommentSeverity.Warning, "Confirmed null dereference in ExecuteAsync.")]));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 1
                      && result.Comments[0].Message == "Confirmed null dereference in ExecuteAsync."
                      && result.Summary.Contains("Potential architecture concern noted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessAsync_CompletedPrAtFetchTime_CallsSetFailedWithoutCallingAi()
    {
        // T019 renames: Completed PR still calls SetFailedAsync (only Abandoned triggers SetCancelledAsync)
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var closedPr = CreatePullRequest() with { Status = PrStatus.Completed };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(closedPr);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: job is marked failed with the EC-002 message; AI is never called
        await jobs.Received(1).SetFailedAsync(job.Id, Arg.Is<string>(m => m.Contains("closed or abandoned")));
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>());
    }

    // T034 — AddOptionalReviewerAsync throws → PostAsync NOT called, job fails

    [Fact]
    public async Task ProcessAsync_ReviewerAddThrows_PostAsyncNotCalledAndJobFails()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        reviewerManager.AddOptionalReviewerAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>())
            .Throws(new Exception("Permission denied"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1).SetFailedAsync(job.Id, Arg.Any<string>());
        await AssertReviewNotPublishedAsync(commentPoster);
    }

    [Fact]
    public async Task ProcessAsync_SuccessfulFlow_CallsCommentPosterWithCorrectParameters()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await commentPoster.Received(1)
            .PublishReviewAsync(
                Arg.Is<Guid>(clientId => clientId == job.ClientId),
                Arg.Is<CodeReviewRef>(review => review == job.CodeReviewReference),
                Arg.Any<ReviewRevision>(),
                result,
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>());
    }

    [Fact]
    public async Task ProcessAsync_SuccessfulFlow_TransitionsJobToCompleted()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert
        await jobs.Received(1).SetResultAsync(job.Id, result);
        await AssertReviewPublishedAsync(commentPoster, job, published => ReferenceEquals(published, result));
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    // T027 / T005 — Skip logic: same iteration ID + no new thread replies → AI not called, job deleted (no DB row persisted)

    [Fact]
    public async Task ProcessAsync_SameIterationNoNewReplies_SkipsAiReviewAndDeletesJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var reviewerId = Guid.NewGuid();
        var job = CreateJob(); // IterationId = 1
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, reviewerId);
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
            .Returns(pr);

        // Scan exists with same iteration ID as job.IterationId (1 → "1")
        var existingScan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(existingScan));

        var skippedJobs = ReviewOrchestrationServiceBuilder.DeletingSkippedJobs();
        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger, skippedJobs: skippedJobs);

        await service.ProcessAsync(job, CancellationToken.None);

        // AI review must NOT be called (no new commits or replies)
        await orchestrator.DidNotReceiveWithAnyArgs().ReviewAsync(null!, null!, null!, Arg.Any<CancellationToken>());
        // Job must be deleted — no DB row should remain for an idle cycle
        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    // T005 — Empty AI review response -> no comment posted, job deleted (not persisted)

    [Fact]
    public async Task ProcessAsync_EmptyAiReviewResult_DeletesJobWithoutPosting()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var emptyResult = new ReviewResult("   ", new List<ReviewComment>().AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(emptyResult);

        var skippedJobs = ReviewOrchestrationServiceBuilder.DeletingSkippedJobs();
        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger, skippedJobs: skippedJobs);

        await service.ProcessAsync(job, CancellationToken.None);

        // No comment should be posted for an empty review
        await AssertReviewNotPublishedAsync(commentPoster);
        // Job must be deleted — empty review is treated as no-op
        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ProcessAsync_SuccessfulFlow_SavesScanWithCurrentIteration()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob(); // IterationId = 1
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        // The watermark must be advanced to the current iteration ID
        await prScanRepository.Received(1)
            .SetReviewWatermarkAsync(
                job.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                job.RepositoryId,
                job.PullRequestId,
                job.IterationId.ToString(),
                Arg.Any<CancellationToken>());
    }

    // T019 — ReviewOrchestrationService passes ReviewSystemContext with non-null ReviewTools

    [Fact]
    public async Task ProcessAsync_PassesReviewContextToolsToAiCore()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        ReviewSystemContext? capturedContext = null;
        orchestrator
            .When(x => x.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>()))
            .Do(ci => capturedContext = ci.ArgAt<ReviewSystemContext>(2));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await service.ProcessAsync(job, CancellationToken.None);

        // ReviewTools must be non-null (factory always creates tools)
        Assert.NotNull(capturedContext);
        Assert.NotNull(capturedContext!.ReviewTools);
    }

    // T019 — Target branch (not source branch) is what gets passed for repository instruction fetch

    [Fact]
    public async Task ProcessAsync_PassesTargetBranchInSystemContext()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/my-branch",
            "main",
            new List<ChangedFile>().AsReadOnly());
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher);

        await service.ProcessAsync(job, CancellationToken.None);

        // Target branch ("main") must be passed to instructionFetcher, not the source branch
        await instructionFetcher.Received(1)
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                "main",
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>());

        await instructionFetcher.DidNotReceive()
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                "feature/my-branch",
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>());
    }

    // T026 — configured reviewer identity resolves to a GUID → AddOptionalReviewerAsync called with that GUID

    [Fact]
    public async Task ProcessAsync_WithConfiguredReviewerId_CallsAddOptionalReviewerWithThatGuid()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();
        var reviewerId = Guid.NewGuid();

        SetupReviewerIdReturns(clientRegistry, job, reviewerId);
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);
        await service.ProcessAsync(job, CancellationToken.None);

        await AssertReviewerAssignedAsync(reviewerManager, job, reviewerId);
    }

    // T029 — Prompt injection prevention: IRepositoryInstructionFetcher is always called with TargetBranch, not SourceBranch

    [Fact]
    public async Task ProcessAsync_InstructionFetcherCalledWithTargetBranch_NotSourceBranch()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        // PR with distinct source and target branches
        var pr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/potentially-malicious-branch",
            "main",
            new List<ChangedFile>().AsReadOnly());
        var result = CreateReviewResult();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator);

        await service.ProcessAsync(job, CancellationToken.None);

        // Assert: fetcher was called with the TARGET branch ("main"), NOT the source branch
        await instructionFetcher.Received(1)
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                "main", // target branch — not "feature/potentially-malicious-branch"
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>());

        // Confirm source branch was never passed to the fetcher
        await instructionFetcher.DidNotReceive()
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                "feature/potentially-malicious-branch",
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>());
    }

    // T038 — ReviewOrchestrationService populates ReviewSystemContext.ClientSystemMessage

    [Fact]
    public async Task ProcessAsync_ClientSystemMessage_ReachesAiReviewCore()
    {
        // Arrange
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();
        var expectedMessage = "Always flag security changes for senior review.";

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        clientRegistry.ReviewSettings().WithBehaviour(behaviour => behaviour with { CustomSystemMessage = expectedMessage });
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert — IAiReviewCore received a ReviewSystemContext with the expected ClientSystemMessage
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Is<ReviewSystemContext>(ctx => ctx.ClientSystemMessage == expectedMessage),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_AbandonedPr_CallsSetCancelledAsyncNotSetFailedAsync()
    {
        // T012 (a): pr.Status == Abandoned → SetCancelledAsync called, no AI calls
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var abandonedPr = CreatePullRequest() with { Status = PrStatus.Abandoned };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(abandonedPr);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: SetCancelledAsync called; SetFailedAsync NOT called; AI not invoked
        await jobs.Received(1).SetCancelledAsync(job.Id, Arg.Any<CancellationToken>());
        await jobs.DidNotReceive().SetFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_JobCancelledBetweenPrFetchAndFileReview_ExitsWithoutAiCalls()
    {
        // T012 (b): job status flips to Cancelled after PR fetch → no AI calls
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);

        // GetById returns a Cancelled job (CAS by another worker)
        var cancelledJob = new ReviewJob(
            job.Id,
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        cancelledJob.Status = JobStatus.Cancelled;
        jobs.GetById(job.Id).Returns(cancelledJob);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Cancelled);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: orchestrator never called; no comment posted
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>());
        await AssertReviewNotPublishedAsync(commentPoster);
    }

    [Fact]
    public async Task ProcessAsync_JobCancelledAfterFileReview_DiscardsResultNoCommentPost()
    {
        // T012 (c): job status flips to Cancelled between file-review and synthesis → no comment posted
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest(new List<PrCommentThread>());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);

        var reviewResult = new ReviewResult("A thorough review summary.", new List<ReviewComment>().AsReadOnly());
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var normalJob = new ReviewJob(
            job.Id,
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        // The pre-review checkpoint reads a running job from the store and the post-review checkpoint reads Cancelled.
        // The tracked job keeps the status of its load, so the stored status decides.
        jobs.GetById(job.Id).Returns(normalJob);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Processing, JobStatus.Cancelled);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: comment NEVER posted; result not committed
        await AssertReviewNotPublishedAsync(commentPoster);
        await jobs.DidNotReceive()
            .SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_JobStoppedBetweenPrFetchAndFileReview_ExitsWithoutAiCalls()
    {
        // A manual stop persisted by another instance flips the status to Stopped after PR fetch → no AI calls.
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);

        var stoppedJob = new ReviewJob(
            job.Id,
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        stoppedJob.Status = JobStatus.Stopped;
        jobs.GetById(job.Id).Returns(stoppedJob);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Stopped);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>());
        await AssertReviewNotPublishedAsync(commentPoster);
    }

    [Fact]
    public async Task ProcessAsync_JobStoppedBeforePublish_DiscardsResultNoCommentPost()
    {
        // Both file-review checkpoints pass, but a manual stop lands right before publication → the review is
        // neither posted to the provider nor committed as Completed (the final line of defence for a stop that
        // reaches this instance only via the persisted status).
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest(new List<PrCommentThread>());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);

        var reviewResult = new ReviewResult("A thorough review summary.", new List<ReviewComment>().AsReadOnly());
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var normalJob = new ReviewJob(
            job.Id,
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        // Two file-review checkpoints read a running job from the store; the pre-publish checkpoint reads Stopped. The
        // tracked job keeps the status of its load, so the stored status decides.
        jobs.GetById(job.Id).Returns(normalJob);
        jobs.GetStatusAsync(job.Id, Arg.Any<CancellationToken>()).Returns(JobStatus.Processing, JobStatus.Processing, JobStatus.Stopped);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await AssertReviewNotPublishedAsync(commentPoster);
        await jobs.DidNotReceive()
            .SetResultAsync(Arg.Any<Guid>(), Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_CompletedPr_DoesNotCallSetCancelledAsync()
    {
        // T012 (d): pr.Status == Completed → SetCancelledAsync NOT called (only Abandoned triggers cancellation)
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
                instructionFetcher, instructionEvaluator, logger) =
            CreateDeps();

        var job = CreateJob();
        var completedPr = CreatePullRequest() with { Status = PrStatus.Completed };

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(completedPr);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: SetCancelledAsync never called (completed PRs use SetFailedAsync or are silently skipped)
        await jobs.DidNotReceive().SetCancelledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // --- T022: US2 Incremental Review tests (failing until T024 is implemented) ---

    /// <summary>
    ///     Helper: sets up a prior completed ReviewJob for iteration <paramref name="iteration" />
    ///     with completed file results for each path in <paramref name="priorFilePaths" />.
    /// </summary>
    private static ReviewJob BuildPriorJob(ReviewJob currentJob, int iteration, params string[] priorFilePaths)
    {
        var priorJobId = Guid.NewGuid();
        var priorJob = new ReviewJob(
            priorJobId,
            currentJob.ClientId,
            currentJob.OrganizationUrl,
            currentJob.ProjectId,
            currentJob.RepositoryId,
            currentJob.PullRequestId,
            iteration);
        foreach (var path in priorFilePaths)
        {
            var result = new ReviewFileResult(priorJobId, path);
            result.MarkCompleted($"summary for {path}", new List<ReviewComment>().AsReadOnly());
            priorJob.FileReviewResults.Add(result);
        }

        // Default a prior job to a completed (full-coverage) baseline; resume/partial tests override the
        // status afterward. Full coverage keeps the delta-scoped carry-forward path exercised here.
        priorJob.Status = JobStatus.Completed;
        priorJob.CompletedAt = DateTimeOffset.UtcNow;
        return priorJob;
    }

    private static void SetupReusableBaselineReturns(IReviewJobExecutionStore jobs, ReviewJob? baseline)
    {
        jobs.GetLatestReusableTerminalJobAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(baseline));
    }

    [Fact]
    public async Task ProcessAsync_PriorCompletedJobExists_CarriesForwardUnchangedFiles()
    {
        // T022 (a): prior Completed job exists → GetCompletedJobWithFileResultsAsync called,
        // carried-forward results persisted for unchanged files, AI calls for delta only
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        // Job is for iteration 2; prior iteration was 1
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var changedFile = new ChangedFile("src/Changed.cs", ChangeType.Edit, "new content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile> { changedFile }.AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        // Scan shows prior iteration was 1
        var scan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(scan));

        // Prior job (iteration 1) has both Changed.cs and Unchanged.cs
        var priorJob = BuildPriorJob(job, 1, "src/Changed.cs", "src/Unchanged.cs");
        SetupReusableBaselineReturns(jobs, priorJob);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert 1: carry-forward result persisted for the unchanged file only
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Unchanged.cs"),
                Arg.Any<CancellationToken>());

        // Assert 2: carry-forward was NOT created for the changed file
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Changed.cs"),
                Arg.Any<CancellationToken>());

        // Assert 3: AI orchestrator was still called (for the delta file Changed.cs)
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_NonAdoNewRevision_SelectsReusableBaselineFromJobHistory()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "GitHub PR",
            null,
            "feature/x",
            "main",
            [new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff")]);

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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(
                        Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "base-sha...old-head")));

        var priorJob = BuildPriorJob(job, 1, "src/Changed.cs", "src/Unchanged.cs");
        priorJob.SetReviewRevision(new ReviewRevision("old-head", "base-sha", null, "old-head", "base-sha...old-head"));

        SetupReusableBaselineReturns(jobs, priorJob);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        // Baseline is selected from job history, excluding the current job and its own revision key.
        await jobs.Received(1)
            .GetLatestReusableTerminalJobAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                job.Id,
                "new-head",
                Arg.Any<CancellationToken>());
        // Same-revision resume lookup still runs against the current revision key.
        await jobs.Received(1)
            .GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                "new-head",
                Arg.Any<CancellationToken>());
        // The full-coverage baseline is delta-scoped, so its unchanged file carries forward.
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Unchanged.cs"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_NonAdoFailedSameRevision_ResumesFromBestTerminalJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        var changedFile = new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "GitHub PR",
            null,
            "feature/x",
            "main",
            [changedFile]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(
                        Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "base-sha...old-head")));

        var failedPriorJob = BuildPriorJob(job, 1, "src/Changed.cs");
        failedPriorJob.Status = JobStatus.Failed;
        failedPriorJob.CompletedAt = DateTimeOffset.UtcNow;
        failedPriorJob.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        jobs.GetCompletedJobWithFileResultsByStoredRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                "base-sha...old-head",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(null));
        jobs.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                "new-head",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(failedPriorJob));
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => !r.IsCarriedForward && r.IsComplete && r.FilePath == "src/Changed.cs"),
                Arg.Any<CancellationToken>());
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.FilePath == "src/Unchanged.cs"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_NonAdoFailedSameRevisionWithoutScan_ResumesFromBestTerminalJob()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        var changedFile = new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "GitHub PR",
            null,
            "feature/x",
            "main",
            [changedFile]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));

        var failedPriorJob = BuildPriorJob(job, 1, "src/Changed.cs");
        failedPriorJob.Status = JobStatus.Failed;
        failedPriorJob.CompletedAt = DateTimeOffset.UtcNow;
        failedPriorJob.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        jobs.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                "new-head",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(failedPriorJob));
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                job.ClientId,
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                "new-head",
                Arg.Any<CancellationToken>());
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => !r.IsCarriedForward && r.IsComplete && r.FilePath == "src/Changed.cs"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_AdoFailedCurrentRevision_ResumesCompletedChangedFiles()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 2);
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "ado-revision-2", null));
        var changedFile = new ChangedFile("src/Changed.cs", ChangeType.Edit, "new content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Test PR",
            null,
            "feature/x",
            "main",
            [changedFile]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var scan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(scan));

        var priorBaseline = BuildPriorJob(job, 1, "src/Changed.cs", "src/Unchanged.cs");
        SetupReusableBaselineReturns(jobs, priorBaseline);

        var failedCurrentJob = BuildPriorJob(job, job.IterationId, "src/Changed.cs");
        failedCurrentJob.Status = JobStatus.Failed;
        failedCurrentJob.CompletedAt = DateTimeOffset.UtcNow;
        failedCurrentJob.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "ado-revision-2", null));
        jobs.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                "ado-revision-2",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(failedCurrentJob));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => !r.IsCarriedForward && r.IsComplete && r.FilePath == "src/Changed.cs"),
                Arg.Any<CancellationToken>());
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Unchanged.cs"),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_NoPriorCompletedJob_ReviewsAllFilesNormally()
    {
        // T022 (b): no prior job → no carry-forward, all files reviewed in full
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var changedFile = new ChangedFile("src/AFile.cs", ChangeType.Edit, "content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile> { changedFile }.AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        // Scan shows prior iteration 1 (so compareToIterationId will be 1)
        var scan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(scan));

        // No prior completed job
        jobs.GetCompletedJobWithFileResultsAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(null));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: no carry-forward files added
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward),
                Arg.Any<CancellationToken>());

        // Assert: AI orchestrator was called normally
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_NonAdoMissingBaseline_FallsBackToFullReviewWithoutCompareRevision()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "GitHub PR",
            null,
            "feature/x",
            "main",
            [new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff")]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(
                        Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "base-sha...old-head")));
        jobs.GetCompletedJobWithFileResultsByStoredRevisionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                "base-sha...old-head",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewJob?>(null));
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await prFetcher.Received(1)
            .FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                job.IterationId,
                null,
                job.ClientId,
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>());
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_SupersededFullCoverageBaseline_CarriesForwardUnchangedAndDeltaReviews()
    {
        // A prior push's review that finished all its in-scope files before being superseded by this push
        // is a full-coverage baseline: its unchanged files carry forward and only the delta is re-reviewed.
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Forgejo PR",
            null,
            "feature/x",
            "main",
            [new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff")]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(
                        Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "base-sha...old-head")));

        // Superseded prior at the old revision that reviewed all its in-scope files (full coverage).
        var supersededBaseline = BuildPriorJob(job, 1, "src/Changed.cs", "src/Unchanged.cs");
        supersededBaseline.Status = JobStatus.Superseded;
        supersededBaseline.SetInScopeChangedFileCount(2);
        supersededBaseline.SetReviewRevision(new ReviewRevision("old-head", "base-sha", null, "old-head", "base-sha...old-head"));
        SetupReusableBaselineReturns(jobs, supersededBaseline);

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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        // Delta-scoped against the superseded baseline's revision (not a full re-fetch).
        await prFetcher.Received(1)
            .FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                job.PullRequestId,
                job.IterationId,
                Arg.Any<int?>(),
                job.ClientId,
                Arg.Any<CancellationToken>(),
                Arg.Is<ReviewRevision?>(r => r != null && r.ProviderRevisionId == "old-head"),
                Arg.Any<IReviewRepositoryWorkspace?>());
        // Unchanged file carries forward; the changed file is left for the fresh delta review.
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Unchanged.cs"),
                Arg.Any<CancellationToken>());
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/Changed.cs"),
                Arg.Any<CancellationToken>());
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_PartialBaseline_FullFetchesAndCarriesForwardOnlyReviewedFiles()
    {
        // A prior review cancelled/superseded BEFORE it reviewed every in-scope file is a partial baseline.
        // The current review must fetch the FULL pull request (no delta compare) so a file that is unchanged
        // since the baseline but was never reviewed by it is still reviewed; only the baseline's reviewed
        // files carry forward as an AI-skip set.
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                job.PullRequestId));
        job.SetReviewRevision(new ReviewRevision("new-head", "base-sha", null, "new-head", "base-sha...new-head"));

        // Full PR manifest — the baseline reviewed AlreadyReviewed.cs but never reached NeverReviewed.cs.
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "GitHub PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile("src/AlreadyReviewed.cs", ChangeType.Edit, "content", "diff"),
                new ChangedFile("src/NeverReviewed.cs", ChangeType.Edit, "content", "diff"),
            ]);

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        // Partial baseline: only 1 of 3 in-scope files reviewed before it was superseded.
        var partialBaseline = BuildPriorJob(job, 1, "src/AlreadyReviewed.cs");
        partialBaseline.Status = JobStatus.Superseded;
        partialBaseline.SetInScopeChangedFileCount(3);
        partialBaseline.SetReviewRevision(new ReviewRevision("old-head", "base-sha", null, "old-head", "base-sha...old-head"));
        SetupReusableBaselineReturns(jobs, partialBaseline);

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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            // The mirror reports no change between the head of the baseline and the reviewed head.
            workspaceManager: CreateWorkspaceManager(new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        await sut.ProcessAsync(job, CancellationToken.None);

        // Full fetch: no delta compare revision is passed for a partial baseline.
        await prFetcher.Received(1)
            .FetchAsync(
                Arg.Is(job.OrganizationUrl),
                Arg.Is(job.ProjectId),
                Arg.Is(job.RepositoryId),
                Arg.Is(job.PullRequestId),
                Arg.Is(job.IterationId),
                Arg.Any<int?>(),
                Arg.Is<Guid?>(job.ClientId),
                Arg.Any<CancellationToken>(),
                Arg.Is<ReviewRevision?>(r => r == null),
                Arg.Any<IReviewRepositoryWorkspace?>());
        // The baseline's reviewed file, unchanged since the baseline, carries forward (AI-skip)…
        await jobs.Received(1)
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/AlreadyReviewed.cs"),
                Arg.Any<CancellationToken>());
        // …but the never-reviewed file must NOT be inherited — it has to be reviewed fresh.
        await jobs.DidNotReceive()
            .AddFileResultAsync(
                Arg.Is<ReviewFileResult>(r => r.IsCarriedForward && r.FilePath == "src/NeverReviewed.cs"),
                Arg.Any<CancellationToken>());
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
    }

    [Fact]
    public async Task ProcessAsync_EmptyDeltaWithPriorJob_DeletesJobWithoutAiCalls()
    {
        // T022 (c): delta is empty (no changed files) but prior job exists →
        //           job deleted, no AI calls, all prior results carried forward
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        // PR has NO changed files
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile>().AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);

        // Scan shows prior iteration 1
        var scan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(scan));

        // Prior job has files (all will be carried forward since delta is empty)
        var priorJob = BuildPriorJob(job, 1, "src/Alpha.cs", "src/Beta.cs");
        SetupReusableBaselineReturns(jobs, priorJob);

        var skippedJobs = ReviewOrchestrationServiceBuilder.DeletingSkippedJobs();
        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger, skippedJobs: skippedJobs);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: AI orchestrator was NOT called (nothing new to review)
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>());

        // Assert: job was deleted (no new comments to post)
        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_PriorJobExists_CarriedForwardPathsPopulatedInResult()
    {
        // T022 (d)/(e): synthesis receives carried-forward entries;
        //               ReviewResult.CarriedForwardFilePaths populated correctly
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
                logger) =
            CreateDeps();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var changedFile = new ChangedFile("src/Changed.cs", ChangeType.Edit, "content", "diff");
        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile> { changedFile }.AsReadOnly());

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(CreateReviewResult());

        var scan = new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1");
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(scan));

        // Prior job: Changed.cs and Unchanged.cs; only Unchanged.cs will be carried forward
        var priorJob = BuildPriorJob(job, 1, "src/Changed.cs", "src/Unchanged.cs");
        SetupReusableBaselineReturns(jobs, priorJob);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        // Act
        await sut.ProcessAsync(job, CancellationToken.None);

        // Assert: SetResultAsync was called with CarriedForwardFilePaths containing the unchanged file
        await jobs.Received(1)
            .SetResultAsync(
                job.Id,
                Arg.Is<ReviewResult>(r => r.CarriedForwardFilePaths.Contains("src/Unchanged.cs")),
                Arg.Any<CancellationToken>());

        // Assert: the carried-forward path is NOT in the delta list (Changed.cs is the delta)
        await jobs.Received(1)
            .SetResultAsync(
                job.Id,
                Arg.Is<ReviewResult>(r => !r.CarriedForwardFilePaths.Contains("src/Changed.cs")),
                Arg.Any<CancellationToken>());
    }

    // ─── T068: Characterization tests act as a safety net for Phase 8 refactoring ───

    /// <summary>
    ///     T068 (a): When the PR is no longer active (completed state), ProcessAsync sets the job to
    ///     Failed without dispatching a file review or posting a comment.
    /// </summary>
    [Fact]
    public async Task T068_CharacterizationA_InactivePr_JobSetFailed_NoReviewDispatched()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
            logger) = CreateDeps();
        var job = CreateJob();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var completedPr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Completed PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile>().AsReadOnly(),
            PrStatus.Completed);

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
            .Returns(completedPr);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await jobs.Received().SetFailedAsync(job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await AssertReviewNotPublishedAsync(commentPoster);
    }

    /// <summary>
    ///     T068 (b): When the PR's iteration has already been reviewed (no new commit, no new replies),
    ///     ProcessAsync deletes the job without dispatching a file review.
    /// </summary>
    [Fact]
    public async Task T068_CharacterizationB_NoNewIteration_NoNewReplies_JobDeletedWithoutReview()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
            logger) = CreateDeps();
        var job = CreateJob();
        var reviewerId = Guid.NewGuid();

        SetupReviewerIdReturns(clientRegistry, job, reviewerId);

        // Existing scan with same iteration key → no new iteration
        var existingScan = new ReviewPrScan(
            Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, job.IterationId.ToString());

        prScanRepository.GetAsync(job.ClientId, Arg.Any<string>(), Arg.Any<string>(), job.RepositoryId, job.PullRequestId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(existingScan));

        // PR thread authored by reviewer with no user replies → no new replies
        var reviewerThread = new PrCommentThread(
            "1001",
            null,
            null,
            new List<PrThreadComment>
            {
                new("Bot", "LGTM.", reviewerId),
            }.AsReadOnly());

        var activePr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/x",
            "main",
            new List<ChangedFile>().AsReadOnly(),
            PrStatus.Active,
            [reviewerThread]);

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
            .Returns(activePr);

        var skippedJobs = ReviewOrchestrationServiceBuilder.DeletingSkippedJobs();
        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger, skippedJobs: skippedJobs);

        await sut.ProcessAsync(job, CancellationToken.None);

        await orchestrator.DidNotReceive()
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertReviewNotPublishedAsync(commentPoster);
    }

    /// <summary>
    ///     T068 (c): Full review path — new scan, active PR, non-empty review result →
    ///     ProcessAsync dispatches file review, posts comment, sets job result, and saves scan.
    /// </summary>
    [Fact]
    public async Task T068_CharacterizationC_FullReviewPath_ReviewDispatchedAndResultPersisted()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
            logger) = CreateDeps();
        var job = CreateJob();

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        // No existing scan → new iteration
        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));

        var changedFile = new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff");
        var activePr = new PullRequest(
            "https://dev.azure.com/org",
            "proj",
            "repo",
            "repo",
            1,
            1,
            "Test PR",
            null,
            "feature/x",
            "main",
            [changedFile]);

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
            .Returns(activePr);

        var reviewResult = new ReviewResult("Summary of review.", new List<ReviewComment>().AsReadOnly());
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await AssertReviewPublishedAsync(commentPoster, job);
        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     T068 (d): When reviewer identity is not configured for the client,
    ///     ProcessAsync still fetches the PR and completes review without optional reviewer assignment.
    /// </summary>
    [Fact]
    public async Task T068_CharacterizationD_NoReviewerIdentity_FetchesPrAndCompletesReview()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository, _, _,
            logger) = CreateDeps();
        var job = CreateJob();
        var activePr = CreatePullRequest();
        var reviewResult = CreateReviewResult();

        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewerIdentity?>(null));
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
            .Returns(activePr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(reviewResult);

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger);

        await sut.ProcessAsync(job, CancellationToken.None);

        await prFetcher.Received(1)
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<int?>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewRevision?>(),
                Arg.Any<IReviewRepositoryWorkspace?>());
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await jobs.Received(1).SetResultAsync(job.Id, reviewResult, Arg.Any<CancellationToken>());
        await AssertReviewerNotAssignedAsync(reviewerManager);
    }

    [Fact]
    public async Task ProcessAsync_GitLabJob_UsesProviderAwareReviewContextServices()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.MergeRequest,
                "4201",
                job.PullRequestId));

        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "4201", null));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var gitLabPr = new PullRequest(
            "https://gitlab.example.com",
            "acme",
            "repo",
            "repo",
            job.PullRequestId,
            job.IterationId,
            "GitLab PR",
            null,
            "feature/x",
            "main",
            [new ChangedFile("src/Foo.cs", ChangeType.Edit, "content", "diff")]);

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
            .Returns(gitLabPr);

        var reviewResult = new ReviewResult("Summary of review.", []);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        instructionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var reviewContextToolsFactory = Substitute.For<IReviewContextToolsFactory>();
        reviewContextToolsFactory
            .Create(Arg.Any<ReviewContextToolsRequest>())
            .Returns(Substitute.For<IReviewContextTools>());

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher,
            reviewContextToolsFactory: reviewContextToolsFactory);

        await sut.ProcessAsync(job, CancellationToken.None);

        await instructionFetcher.Received(1)
            .FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                "main",
                job.ClientId,
                Arg.Any<CancellationToken>());
        await instructionEvaluator.DidNotReceive()
            .EvaluateRelevanceAsync(
                Arg.Any<IReadOnlyList<RepositoryInstruction>>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>());
        await exclusionFetcher.Received(1)
            .FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                "main",
                job.ClientId,
                Arg.Any<CancellationToken>());
        reviewContextToolsFactory.Received(1)
            .Create(
                Arg.Is<ReviewContextToolsRequest>(request =>
                    request.CodeReview.Repository.Host.Provider == ScmProvider.GitLab));
        await orchestrator.Received(1)
            .ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>());
        await AssertReviewPublishedAsync(commentPoster, job);
    }

    [Fact]
    public async Task ProcessAsync_GitLabJob_DowngradesNonInsertedInlineCommentsBeforePublication()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.MergeRequest,
                "4201",
                job.PullRequestId));

        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "4201", null));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var gitLabPr = new PullRequest(
            "https://gitlab.example.com",
            "acme",
            "repo",
            "repo",
            job.PullRequestId,
            job.IterationId,
            "GitLab PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile(
                    "src/Foo.cs",
                    ChangeType.Edit,
                    "public class Foo\n{\n    private readonly int _bar;\n}\n",
                    "@@ -1,3 +1,4 @@\n public class Foo\n {\n+    private readonly int _bar;\n }\n"),
            ]);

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
            .Returns(gitLabPr);

        var reviewResult = new ReviewResult(
            "Summary of review.",
            [
                new ReviewComment("src/Foo.cs", 1, CommentSeverity.Warning, "This line is outside the changed hunk.")
                {
                    ScopeRelation = ReviewCommentScopeRelation.OutsideChange,
                    OriginPassKind = "Baseline",
                },
            ]);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher);

        await sut.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 1
                      && result.Comments[0].FilePath is null
                      && result.Comments[0].LineNumber is null
                      && result.Comments[0].Message.Contains("src/Foo.cs:L1", StringComparison.Ordinal)

                      // The rewrite must not cost the comment its provenance. The scope classification is what
                      // the publication policy decides on, and a finding in pre-existing code is never anchored
                      // to an inserted line, so losing it here leaves every one of them unjudged on GitLab and
                      // Forgejo while the pull request still gets the comment.
                      && result.Comments[0].ScopeRelation == ReviewCommentScopeRelation.OutsideChange
                      && result.Comments[0].OriginPassKind == "Baseline");
    }

    [Fact]
    public async Task ProcessAsync_GitLabJob_PreservesInsertedInlineCommentsBeforePublication()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.MergeRequest,
                "4201",
                job.PullRequestId));

        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "4201", null));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var gitLabPr = new PullRequest(
            "https://gitlab.example.com",
            "acme",
            "repo",
            "repo",
            job.PullRequestId,
            job.IterationId,
            "GitLab PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile(
                    "src/Foo.cs",
                    ChangeType.Edit,
                    "public class Foo\n{\n    private readonly int _bar;\n}\n",
                    "@@ -1,3 +1,4 @@\n public class Foo\n {\n+    private readonly int _bar;\n }\n"),
            ]);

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
            .Returns(gitLabPr);

        var reviewResult = new ReviewResult(
            "Summary of review.",
            [new ReviewComment("src/Foo.cs", 3, CommentSeverity.Warning, "This line is inserted in the diff.")]);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher);

        await sut.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 1
                      && result.Comments[0].FilePath == "src/Foo.cs"
                      && result.Comments[0].LineNumber == 3
                      && result.Comments[0].Message.Contains("inserted in the diff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessAsync_GitLabJob_PreservesInlineCommentAfterPlusPlusPayloadLine()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com"),
                    "repo",
                    "acme",
                    "acme/repo"),
                CodeReviewPlatformKind.MergeRequest,
                "4201",
                job.PullRequestId));

        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "4201", null));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        // The added statement "++count;" renders in the diff as "+++count;". If that line is
        // misread as a "+++" file header the inserted-line set shifts by one, and the finding on
        // the following inserted line (new-file line 3) is wrongly downgraded to an overview comment.
        var gitLabPr = new PullRequest(
            "https://gitlab.example.com",
            "acme",
            "repo",
            "repo",
            job.PullRequestId,
            job.IterationId,
            "GitLab PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile(
                    "src/Foo.cs",
                    ChangeType.Edit,
                    "int total = count;\n++count;\ntotal = Recompute(count);\nreturn total;\n",
                    "@@ -1,2 +1,4 @@\n int total = count;\n+++count;\n+total = Recompute(count);\n return total;\n"),
            ]);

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
            .Returns(gitLabPr);

        var reviewResult = new ReviewResult(
            "Summary of review.",
            [new ReviewComment("src/Foo.cs", 3, CommentSeverity.Warning, "Recompute reads the mutated count.")]);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher);

        await sut.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 1
                      && result.Comments[0].FilePath == "src/Foo.cs"
                      && result.Comments[0].LineNumber == 3
                      && result.Comments[0].Message.Contains("Recompute reads the mutated count", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessAsync_ForgejoJob_DowngradesNonInsertedInlineCommentsBeforePublication()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com"),
                    "repo",
                    "local_admin",
                    "local_admin/propr"),
                CodeReviewPlatformKind.PullRequest,
                "4201",
                job.PullRequestId));

        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "4201", null));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var forgejoPr = new PullRequest(
            "https://codeberg.example.com",
            "local_admin",
            "local_admin/propr",
            "propr",
            job.PullRequestId,
            job.IterationId,
            "Forgejo PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile(
                    "src/Foo.cs",
                    ChangeType.Edit,
                    "public class Foo\n{\n    private readonly int _bar;\n}\n",
                    "@@ -1,3 +1,4 @@\n public class Foo\n {\n+    private readonly int _bar;\n }\n"),
            ]);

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
            .Returns(forgejoPr);

        var reviewResult = new ReviewResult(
            "Summary of review.",
            [
                new ReviewComment("src/Foo.cs", 1, CommentSeverity.Warning, "This line is outside the changed hunk.")
                {
                    ScopeRelation = ReviewCommentScopeRelation.OutsideChange,
                    OriginPassKind = "Baseline",
                },
            ]);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher);

        await sut.ProcessAsync(job, CancellationToken.None);

        await AssertReviewPublishedAsync(
            commentPoster,
            job,
            result => result.Comments.Count == 1
                      && result.Comments[0].FilePath is null
                      && result.Comments[0].LineNumber is null
                      && result.Comments[0].Message.Contains("src/Foo.cs:L1", StringComparison.Ordinal)

                      // Same guard as the GitLab path: the rewrite keeps the scope classification the
                      // publication policy reads.
                      && result.Comments[0].ScopeRelation == ReviewCommentScopeRelation.OutsideChange
                      && result.Comments[0].OriginPassKind == "Baseline");
    }

    [Fact]
    public async Task ProcessAsync_ForgejoJob_WithInvalidStoredRevision_RefreshesLiveRevisionBeforePublication()
    {
        var (jobs, prFetcher, orchestrator, commentPoster, reviewerManager, clientRegistry, prScanRepository,
            instructionFetcher, instructionEvaluator, logger) = CreateDeps();
        var queryService = Substitute.For<ICodeReviewQueryService>();
        var job = CreateJob();
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.Forgejo, "https://codeberg.example.com"),
                    "repo",
                    "local_admin",
                    "local_admin/propr"),
                CodeReviewPlatformKind.PullRequest,
                "4201",
                job.PullRequestId));
        job.SetReviewRevision(
            new ReviewRevision(
                "review_requested-head-sha",
                "base-sha",
                "base-sha",
                "review_requested-head-sha",
                "base-sha...review_requested-head-sha"));

        var refreshedRevision = new ReviewRevision(
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233",
            "00112233445566778899aabbccddeeff00112233",
            "aabbccddeeff00112233445566778899aabbccdd",
            "00112233445566778899aabbccddeeff00112233...aabbccddeeff00112233445566778899aabbccdd");
        queryService.Provider.Returns(ScmProvider.Forgejo);
        queryService.GetLatestRevisionAsync(job.ClientId, job.CodeReviewReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewRevision?>(refreshedRevision));

        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());

        var forgejoPr = new PullRequest(
            "https://codeberg.example.com",
            "local_admin",
            "repo",
            "propr",
            job.PullRequestId,
            job.IterationId,
            "Forgejo PR",
            null,
            "feature/x",
            "main",
            [
                new ChangedFile(
                    "src/Foo.cs",
                    ChangeType.Edit,
                    "public class Foo\n{\n    private readonly int _bar;\n}\n",
                    "@@ -1,3 +1,4 @@\n public class Foo\n {\n+    private readonly int _bar;\n }\n"),
            ]);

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
            .Returns(forgejoPr);

        var reviewResult = new ReviewResult(
            "Summary of review.",
            [new ReviewComment("src/Foo.cs", 3, CommentSeverity.Warning, "This line is inserted in the diff.")]);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(Task.FromResult(reviewResult));

        var exclusionFetcher = Substitute.For<IRepositoryExclusionFetcher>();
        exclusionFetcher
            .FetchAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ReviewExclusionRules.Empty));

        var sut = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            instructionFetcher,
            instructionEvaluator,
            exclusionFetcher,
            queryService: queryService);

        await sut.ProcessAsync(job, CancellationToken.None);

        await commentPoster.Received(1)
            .PublishReviewAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Is<ReviewRevision>(revision => revision == refreshedRevision),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>());
    }

    [Fact]
    public async Task ProcessAsync_RetentionThreadsOn_RecordsPostedCommentOriginsForJob()
    {
        var (jobs, prFetcher, orchestrator, _, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupPostingPipeline(prFetcher, orchestrator, clientRegistry, job, pr, result);

        var commentPoster = CreatePublishingPoster(
        [
            new PostedReviewCommentRef("comment-1", "thread-1", "src/A.cs", 10),
            new PostedReviewCommentRef("comment-2", null, null, null),
        ]);
        var connectionRepository = CreateConnectionRepository(job, true);
        var originStore = Substitute.For<IPostedCommentOriginStore>();

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            scmConnectionRepository: connectionRepository,
            postedCommentOriginStore: originStore);

        await service.ProcessAsync(job, CancellationToken.None);

        await originStore.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 2
                && entries.All(entry => entry.JobId == job.Id && entry.ClientId == job.ClientId)
                && entries.Any(entry => entry.ProviderCommentId == "comment-1" && entry.ProviderThreadId == "thread-1")
                && entries.Any(entry => entry.ProviderCommentId == "comment-2" && entry.ProviderThreadId == null)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_RetentionThreadsOff_StillRecordsPostedCommentOrigins()
    {
        // Provenance is what lets the crawl recognise ProPR's own comments later, and the pull-request summary
        // is the one thread ProPR posts that carries no finding, so nothing else identifies it. Skipping the
        // recording when thread retention is off left the summary looking like a human thread ProPR failed to
        // raise, which charged the reviewer's own summary against its recall. Ids and timestamps are recorded,
        // never comment content, so the retention opt-in still governs everything it did before.
        var (jobs, prFetcher, orchestrator, _, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupPostingPipeline(prFetcher, orchestrator, clientRegistry, job, pr, result);

        var commentPoster = CreatePublishingPoster([new PostedReviewCommentRef("comment-1", "thread-1", "src/A.cs", 10)]);
        var connectionRepository = CreateConnectionRepository(job, false);
        var originStore = Substitute.For<IPostedCommentOriginStore>();

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            scmConnectionRepository: connectionRepository,
            postedCommentOriginStore: originStore);

        await service.ProcessAsync(job, CancellationToken.None);

        await originStore.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 1
                && entries[0].ProviderCommentId == "comment-1"
                && entries[0].ProviderThreadId == "thread-1"
                && entries[0].JobId == job.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessAsync_OriginRecordingThrows_DoesNotFailPublish()
    {
        var (jobs, prFetcher, orchestrator, _, reviewerManager, clientRegistry, prScanRepository, _, _, logger) =
            CreateDeps();

        var job = CreateJob();
        var pr = CreatePullRequest();
        var result = CreateReviewResult();

        SetupPostingPipeline(prFetcher, orchestrator, clientRegistry, job, pr, result);

        var commentPoster = CreatePublishingPoster([new PostedReviewCommentRef("comment-1", "thread-1", "src/A.cs", 10)]);
        var connectionRepository = CreateConnectionRepository(job, true);
        var originStore = Substitute.For<IPostedCommentOriginStore>();
        originStore.RecordAsync(Arg.Any<IReadOnlyList<PostedCommentOriginEntry>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("origin store unavailable"));

        var service = CreateService(
            jobs,
            prFetcher,
            orchestrator,
            commentPoster,
            reviewerManager,
            clientRegistry,
            prScanRepository,
            logger,
            scmConnectionRepository: connectionRepository,
            postedCommentOriginStore: originStore);

        await service.ProcessAsync(job, CancellationToken.None);

        // The publish itself must still complete and the result must still be set despite the recording failure.
        await jobs.Received(1).SetResultAsync(job.Id, Arg.Any<ReviewResult>(), Arg.Any<CancellationToken>());
        await AssertReviewPublishedAsync(commentPoster, job);
    }

    private static void SetupPostingPipeline(
        IPullRequestFetcher prFetcher,
        IFileByFileReviewOrchestrator orchestrator,
        IClientRegistry clientRegistry,
        ReviewJob job,
        PullRequest pr,
        ReviewResult result)
    {
        SetupReviewerIdReturns(clientRegistry, job, Guid.NewGuid());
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
            .Returns(pr);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(result);
    }

    private static ICodeReviewPublicationService CreatePublishingPoster(IReadOnlyList<PostedReviewCommentRef> postedComments)
    {
        var commentPoster = Substitute.For<ICodeReviewPublicationService>();
        commentPoster.Provider.Returns(ScmProvider.AzureDevOps);
        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(
                Task.FromResult(
                    ReviewCommentPostingDiagnosticsDto.Empty(postedComments.Count) with
                    {
                        PostedCount = postedComments.Count,
                        PostedComments = postedComments,
                    }));

        return commentPoster;
    }

    private static IClientScmConnectionRepository CreateConnectionRepository(ReviewJob job, bool storeThreads)
    {
        var connection = new ClientScmConnectionDto(
            Guid.NewGuid(),
            job.ClientId,
            ScmProvider.AzureDevOps,
            job.ProviderHost.HostBaseUrl,
            ScmAuthenticationKind.PersonalAccessToken,
            null,
            null,
            "Test connection",
            true,
            "verified",
            DateTimeOffset.UtcNow,
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            StoreThreads: storeThreads,
            StoreDiffs: false);

        var repository = Substitute.For<IClientScmConnectionRepository>();
        repository.GetByClientIdAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ClientScmConnectionDto>>([connection]));

        return repository;
    }

    // Counts the scope handles that a real accessor hands out and the handles that were disposed.
    private sealed class ScopeHandleCount
    {
        public int Opened { get; private set; }

        public int Closed { get; private set; }

        public IDisposable Track(IDisposable handle)
        {
            this.Opened++;
            return new CountedHandle(handle, this);
        }

        private sealed class CountedHandle(IDisposable inner, ScopeHandleCount count) : IDisposable
        {
            public void Dispose()
            {
                count.Closed++;
                inner.Dispose();
            }
        }
    }

    private sealed class CountingBudgetScopeAccessor : IBudgetScopeAccessor
    {
        private readonly BudgetScopeAccessor inner = new();

        public ScopeHandleCount Handles { get; } = new();

        public BudgetScope? Current => this.inner.Current;

        public IDisposable BeginScope(BudgetScope scope)
        {
            return this.Handles.Track(this.inner.BeginScope(scope));
        }
    }

    private sealed class CountingExecutionScopeAccessor : IExecutionScopeAccessor
    {
        private readonly ExecutionScopeAccessor inner = new();

        public ScopeHandleCount Handles { get; } = new();

        public ExecutionScope? Current => this.inner.Current;

        public IDisposable BeginScope(ExecutionScope scope)
        {
            return this.Handles.Track(this.inner.BeginScope(scope));
        }
    }
}
