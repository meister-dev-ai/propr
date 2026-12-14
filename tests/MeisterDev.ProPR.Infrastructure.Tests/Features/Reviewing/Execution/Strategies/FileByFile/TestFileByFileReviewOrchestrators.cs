// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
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
///     names. The synthesis is composed as the runner composes it and receives the collaborators of the test unchanged,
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
        Func<IPrWideCandidateGenerator?>? prWideCandidateGeneratorFactory = null,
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
        var synthesis = ReviewSynthesisExecutor.Compose(
            jobRepository,
            protocolRecorder,
            logger,
            options.Value,
            qualityFilter,
            reviewClaimExtractor,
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
            chatClient);

        return new FileByFileReviewOrchestrator(
            jobRepository,
            chatClient,
            logger,
            fileReviewer,
            new FileReviewDispatchPlanner(jobRepository, protocolRecorder, fileReviewer, options.Value, logger),
            synthesis,
            qualityFilter,
            aiRuntimeResolver ?? TestFileReviewers.NoModelRuntimes(),
            prWideCandidateGeneratorFactory ?? (() => null),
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
