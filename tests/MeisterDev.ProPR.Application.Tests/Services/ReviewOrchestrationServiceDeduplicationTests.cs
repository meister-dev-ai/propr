// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>
///     Tests asserting that <see cref="ReviewOrchestrationService" /> passes through
///     the orchestrator result without applying additional deduplication (US2 is now
///     handled inside <see cref="IFileByFileReviewOrchestrator" />, T024).
/// </summary>
public class ReviewOrchestrationServiceDeduplicationTests
{
    private static ICodeReviewPublicationService CreatePublicationService()
    {
        var publicationService = Substitute.For<ICodeReviewPublicationService>();
        publicationService.Provider.Returns(ScmProvider.AzureDevOps);
        publicationService.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(call =>
            {
                var result = call.Arg<ReviewResult>();
                return Task.FromResult(
                    ReviewCommentPostingDiagnosticsDto.Empty(
                        result.Comments.Count + result.CarriedForwardCandidatesSkipped,
                        result.CarriedForwardCandidatesSkipped));
            });
        return publicationService;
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

    private static IScmProviderRegistry CreateProviderRegistry(ICodeReviewPublicationService commentPoster)
    {
        var reviewerManager = CreateReviewerManager();
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.GetCodeReviewPublicationService(Arg.Any<ScmProvider>()).Returns(commentPoster);
        registry.GetReviewAssignmentService(Arg.Any<ScmProvider>()).Returns(reviewerManager);

        var threadStatusWriter = Substitute.For<IReviewThreadStatusWriter>();
        threadStatusWriter.Provider.Returns(ScmProvider.AzureDevOps);
        threadStatusWriter.UpdateThreadStatusAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewThreadRef>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var threadReplyPublisher = Substitute.For<IReviewThreadReplyPublisher>();
        threadReplyPublisher.Provider.Returns(ScmProvider.AzureDevOps);
        threadReplyPublisher.ReplyAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewThreadRef>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        registry.GetReviewThreadStatusWriter(Arg.Any<ScmProvider>()).Returns(threadStatusWriter);
        registry.GetReviewThreadReplyPublisher(Arg.Any<ScmProvider>()).Returns(threadReplyPublisher);
        registry.GetRegisteredCapabilities(Arg.Any<ScmProvider>())
            .Returns(
            [
                "reviewAssignment",
                "reviewThreadStatus",
                "reviewThreadReply",
            ]);
        return registry;
    }

    private static ReviewOrchestrationService CreateService(
        IReviewJobExecutionStore jobs,
        IPullRequestFetcher prFetcher,
        IFileByFileReviewOrchestrator orchestrator,
        ICodeReviewPublicationService commentPoster,
        IClientRegistry clientRegistry,
        IReviewPrScanRepository prScanRepository,
        ISkippedReviewJobStore? skippedJobs = null)
    {
        var reviewerManager = CreateReviewerManager();
        var reviewContextToolsFactory = Substitute.For<IReviewContextToolsFactory>();
        reviewContextToolsFactory
            .Create(Arg.Any<ReviewContextToolsRequest>())
            .Returns(Substitute.For<IReviewContextTools>());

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

        var providerRegistry = CreateProviderRegistry(commentPoster);

        return new ReviewOrchestrationServiceBuilder
        {
            Jobs = jobs,
            PrFetcher = prFetcher,
            ProviderRegistry = providerRegistry,
            ClientRegistry = clientRegistry,
            PrScanRepository = prScanRepository,
            ProtocolRecorder = Substitute.For<IProtocolRecorder>(),
            ReviewContextToolsFactory = reviewContextToolsFactory,
            InstructionFetcher = instructionFetcher,
            ExclusionFetcher = exclusionFetcher,
            InstructionEvaluator = instructionEvaluator,
            Options = Substitute.For<IOptions<AiReviewOptions>>(),
            Logger = Substitute.For<ILogger<ReviewOrchestrationService>>(),
            AiRuntimeResolver = AiConnectionTestFactory.CreateChatRuntimeResolver(),
            FileByFileReviewOrchestrator = orchestrator,
            SkippedJobs = skippedJobs,
        }.Build();
    }

    // ReviewOrchestrationService passes the orchestrator result to the comment poster
    //         without additional deduplication (dedup was moved to FileByFileReviewOrchestrator)
    [Fact]
    public async Task ProcessAsync_PassesOrchestratorResultToCommentPosterUnmodified()
    {
        // Arrange
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);
        var prFetcher = Substitute.For<IPullRequestFetcher>();
        prFetcher.FetchRefAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PullRequestRef("feature/test", "main", PrStatus.Active)));
        var orchestrator = Substitute.For<IFileByFileReviewOrchestrator>();
        var commentPoster = CreatePublicationService();
        var clientRegistry = Substitute.For<IClientRegistry>().ServeReviewSettingsFromSingleReads();
        var prScanRepository = Substitute.For<IReviewPrScanRepository>();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var reviewerId = Guid.NewGuid();
        var reviewerIdentity = new ReviewerIdentity(
            job.ProviderHost,
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            false);

        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));
        clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetCommentResolutionBehaviorAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CommentResolutionBehavior.Silent));
        clientRegistry.GetCustomSystemMessageAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        clientRegistry.GetScmCommentPostingEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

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

        // The orchestrator returns two comments on different files
        var twoComments = new List<ReviewComment>
        {
            new("src/A.cs", 1, CommentSeverity.Warning, "Use IDisposable pattern here"),
            new("src/B.cs", 2, CommentSeverity.Warning, "Use IDisposable pattern here"),
        }.AsReadOnly();

        var orchestratorResult = new ReviewResult("Summary with two comments.", twoComments);
        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(orchestratorResult);
        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty(twoComments.Count)));

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, clientRegistry, prScanRepository);

        // Act
        await service.ProcessAsync(job, CancellationToken.None);

        // Assert: commentPoster receives the result exactly as returned by the orchestrator
        // (no additional deduplication happens in the service layer — it was moved to the orchestrator)
        await commentPoster.Received(1)
            .PublishReviewAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Any<ReviewRevision>(),
                Arg.Is<ReviewResult>(r => r.Comments.Count == 2),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Is<ReviewPublicationContext?>(context =>
                    context != null
                    && context.Review == job.CodeReviewReference
                    && context.ExistingThreads.Count == 0));
    }

    [Fact]
    public async Task ProcessAsync_CarriedForwardCandidatesRemainSuppressedDuringPublication()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);
        var prFetcher = Substitute.For<IPullRequestFetcher>();
        prFetcher.FetchRefAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PullRequestRef("feature/test", "main", PrStatus.Active)));
        var orchestrator = Substitute.For<IFileByFileReviewOrchestrator>();
        var commentPoster = CreatePublicationService();
        var clientRegistry = Substitute.For<IClientRegistry>().ServeReviewSettingsFromSingleReads();
        var prScanRepository = Substitute.For<IReviewPrScanRepository>();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, null, null));
        var reviewerId = Guid.NewGuid();
        var reviewerIdentity = new ReviewerIdentity(
            job.ProviderHost,
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            false);

        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));
        clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetCommentResolutionBehaviorAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CommentResolutionBehavior.Silent));
        clientRegistry.GetCustomSystemMessageAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        clientRegistry.GetScmCommentPostingEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Incremental PR",
            null,
            "feature/x",
            "main",
            [new ChangedFile("src/Fresh.cs", ChangeType.Edit, "content", "diff")]);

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

        var orchestratorResult = new ReviewResult("Incremental summary", [])
        {
            CarriedForwardCandidatesSkipped = 2,
            CarriedForwardFilePaths = ["src/Legacy.cs"],
        };

        orchestrator.ReviewAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<PullRequest>(),
                Arg.Any<ReviewSystemContext>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IChatClient?>())
            .Returns(orchestratorResult);

        commentPoster.PublishReviewAsync(
                Arg.Any<Guid>(),
                Arg.Any<CodeReviewRef>(),
                Arg.Any<ReviewRevision>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>())
            .Returns(Task.FromResult(ReviewCommentPostingDiagnosticsDto.Empty(2, 2)));

        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, clientRegistry, prScanRepository);
        var expectedCarriedForwardPaths = new[] { "src/Legacy.cs" };

        await service.ProcessAsync(job, CancellationToken.None);

        await commentPoster.Received(1)
            .PublishReviewAsync(
                job.ClientId,
                job.CodeReviewReference,
                Arg.Any<ReviewRevision>(),
                Arg.Is<ReviewResult>(result =>
                    result.Comments.Count == 0 &&
                    result.CarriedForwardCandidatesSkipped == 2 &&
                    result.CarriedForwardFilePaths.SequenceEqual(expectedCarriedForwardPaths)),
                Arg.Any<ReviewerIdentity>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ReviewPublicationContext?>());
    }

    [Fact]
    public async Task ProcessAsync_SameRevisionWithoutReplies_RemainsNoOp()
    {
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetResultAsync(default, default!, default).ReturnsForAnyArgs(true);
        var prFetcher = Substitute.For<IPullRequestFetcher>();
        prFetcher.FetchRefAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PullRequestRef("feature/test", "main", PrStatus.Active)));
        var orchestrator = Substitute.For<IFileByFileReviewOrchestrator>();
        var commentPoster = CreatePublicationService();
        var clientRegistry = Substitute.For<IClientRegistry>().ServeReviewSettingsFromSingleReads();
        var prScanRepository = Substitute.For<IReviewPrScanRepository>();

        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "1", null));
        var reviewerId = Guid.NewGuid();
        var reviewerIdentity = new ReviewerIdentity(
            job.ProviderHost,
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            reviewerId.ToString("D"),
            false);

        clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetEffectiveReviewerIdentityAsync(job.ClientId, job.ProviderHost, Arg.Any<CancellationToken>())
            .Returns(reviewerIdentity);
        clientRegistry.GetCommentResolutionBehaviorAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CommentResolutionBehavior.Silent));
        clientRegistry.GetCustomSystemMessageAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        clientRegistry.GetScmCommentPostingEnabledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var pr = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            "Same revision PR",
            null,
            "feature/x",
            "main",
            []);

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

        prScanRepository.GetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(Guid.NewGuid(), job.ClientId, "https://provider.example", "project", job.RepositoryId, job.PullRequestId, "1")));

        var skippedJobs = ReviewOrchestrationServiceBuilder.DeletingSkippedJobs();
        var service = CreateService(jobs, prFetcher, orchestrator, commentPoster, clientRegistry, prScanRepository, skippedJobs: skippedJobs);

        await service.ProcessAsync(job, CancellationToken.None);

        await orchestrator.DidNotReceiveWithAnyArgs()
            .ReviewAsync(null!, null!, null!, Arg.Any<CancellationToken>());
        await commentPoster.DidNotReceiveWithAnyArgs()
            .PublishReviewAsync(Guid.Empty, null!, null!, null!, null!, Arg.Any<CancellationToken>());
        await skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(job, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
