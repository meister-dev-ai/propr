// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

/// <summary>
///     Builds a <see cref="FileByFileReviewOrchestrator" /> and its <see cref="FileReviewer" /> from the collaborators a test
///     names. The synthesis receives the collaborators of the test unchanged,
///     and <see cref="TestFileReviewers" /> supplies the reviewer's collaborators the test leaves out.
/// </summary>
internal static class TestFileByFileReviewOrchestrators
{
    public static FileByFileReviewOrchestrator Create(
        IAiReviewCore aiCore,
        IProtocolRecorder protocolRecorder,
        IReviewFileResultStore jobRepository,
        IChatClient? chatClient,
        IOptions<AiReviewOptions> options,
        ILogger<FileByFileReviewOrchestrator> logger,
        IThreadMemoryService? memoryService = null,
        IAiRuntimeResolver? aiRuntimeResolver = null,
        CommentRelevanceFilterRegistry? commentRelevanceFilterRegistry = null,
        IDeterministicReviewFindingGate? deterministicReviewFindingGate = null,
        IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders = null,
        IReviewClaimExtractor? reviewClaimExtractor = null,
        IReviewFindingVerifier? reviewFindingVerifier = null,
        IReviewEvidenceCollector? reviewEvidenceCollector = null,
        ISummaryReconciliationService? summaryReconciliationService = null,
        IReviewPipeline<PerFileReviewContext>? perFilePipeline = null,
        IReviewPipelineProfileProvider? pipelineProfileProvider = null,
        IProRVPrefilter? proRvPrefilter = null,
        IPrWideCandidateGenerator? prWideCandidateGenerator = null,
        ILogicalModelResolver? logicalModelResolver = null,
        IStructuralCodeAnalyzer? structuralAnalyzer = null)
    {
        var fileReviewer = TestFileReviewers.Create(
            null,
            aiCore,
            protocolRecorder,
            jobRepository,
            options.Value,
            logger,
            perFilePipeline ?? DefaultPerFilePipeline(options.Value, protocolRecorder),
            memoryService,
            aiRuntimeResolver,
            new CommentRelevanceFilterExecutor(commentRelevanceFilterRegistry, protocolRecorder),
            reviewInvariantFactProviders,
            new LocalReviewVerificationExecutor(reviewClaimExtractor, reviewFindingVerifier, protocolRecorder),
            pipelineProfileProvider,
            proRvPrefilter,
            logicalModelResolver: logicalModelResolver,
            structuralAnalyzer: structuralAnalyzer);

        var qualityFilter = new QualityFilterExecutor(options.Value, logger);
        var synthesis = new ReviewSynthesisExecutor(
            jobRepository,
            protocolRecorder,
            logger,
            options.Value,
            new CandidateFindingFactory(reviewClaimExtractor),
            qualityFilter,
            new PrLevelReviewVerificationExecutor(
                reviewClaimExtractor,
                reviewEvidenceCollector,
                protocolRecorder,
                options.Value,
                reviewFindingVerifier,
                reviewInvariantFactProviders),
            deterministicReviewFindingGate,
            reviewInvariantFactProviders,
            summaryReconciliationService,
            aiRuntimeResolver,
            chatClient,
            new SemanticFindingDeduplicator(new AiFindingMergeJudge(aiRuntimeResolver)),
            new ReviewFindingFinalizationPipeline([new RereadFinalizationCheck()], protocolRecorder),
            findingRootCauseGrouper: new AiFindingRootCauseGrouper(aiRuntimeResolver));

        return new FileByFileReviewOrchestrator(
            jobRepository,
            chatClient,
            logger,
            fileReviewer,
            new FileReviewDispatchPlanner(jobRepository, protocolRecorder, fileReviewer, options.Value, logger),
            synthesis,
            qualityFilter,
            aiRuntimeResolver ?? TestFileReviewers.NoModelRuntimes(),
            prWideCandidateGenerator,
            logicalModelResolver);
    }

    /// <summary>The per-file stages that run when a test names no pipeline.</summary>
    public static IReviewPipeline<PerFileReviewContext> DefaultPerFilePipeline(AiReviewOptions options, IProtocolRecorder protocolRecorder)
    {
        return new ReviewPipelineRunner<PerFileReviewContext>(
        [
            new FileByFileContextPrefetchStage(options, protocolRecorder),
            new FileByFileRiskMarkerStage(),
            new FileByFileConfidenceFloorStage(options, protocolRecorder),
            new FileByFileInfoCommentStripStage(protocolRecorder),
        ]);
    }
}
