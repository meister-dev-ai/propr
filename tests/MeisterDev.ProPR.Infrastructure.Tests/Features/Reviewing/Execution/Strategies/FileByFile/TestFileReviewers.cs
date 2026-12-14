// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

/// <summary>
///     Builds a <see cref="FileReviewer" /> for a test. A collaborator the test leaves out is replaced by one that answers as
///     the switched-off function does: the per-file pipeline applies only the confidence floor, no thread memory is
///     consulted, no model runtime resolves, no comment relevance filter and no local verification runs, no pipeline
///     profile is configured, the complexity tier comes from the size of the diff, and no definition is attributed.
/// </summary>
internal static class TestFileReviewers
{
    public static FileReviewer Create(
        IScmProviderRegistry? providerRegistry,
        IAiReviewCore aiCore,
        IProtocolRecorder protocolRecorder,
        IReviewFileResultStore jobRepository,
        AiReviewOptions options,
        ILogger<FileByFileReviewOrchestrator> logger,
        IReviewPipeline<PerFileReviewContext>? perFilePipeline,
        IThreadMemoryService? memoryService,
        IAiRuntimeResolver? aiRuntimeResolver,
        CommentRelevanceFilterExecutor? commentRelevanceFilterExecutor,
        IEnumerable<IReviewInvariantFactProvider>? reviewInvariantFactProviders,
        LocalReviewVerificationExecutor? localReviewVerificationExecutor,
        IReviewPipelineProfileProvider? pipelineProfileProvider,
        IProRVPrefilter? proRvPrefilter = null,
        IReviewComplexityClassifier? complexityClassifier = null,
        ILogicalModelResolver? logicalModelResolver = null,
        IStructuralCodeAnalyzer? structuralAnalyzer = null,
        ICodeInsightReviewExposureCollector? exposureCollector = null)
    {
        return new FileReviewer(
            providerRegistry,
            aiCore,
            protocolRecorder,
            jobRepository,
            options,
            logger,
            perFilePipeline ?? ConfidenceFloorOnly(options),
            memoryService ?? NoThreadMemory(),
            aiRuntimeResolver ?? NoModelRuntimes(),
            commentRelevanceFilterExecutor ?? new CommentRelevanceFilterExecutor(null, protocolRecorder),
            reviewInvariantFactProviders ?? [],
            localReviewVerificationExecutor ?? new LocalReviewVerificationExecutor(null, null, protocolRecorder),
            pipelineProfileProvider ?? NoPipelineProfiles(),
            proRvPrefilter ?? Substitute.For<IProRVPrefilter>(),
            complexityClassifier ?? SizeHeuristicClassifier(),
            logicalModelResolver,
            structuralAnalyzer ?? NoStructuralAnalysis(),
            exposureCollector);
    }

    /// <summary>
    ///     A per-file pipeline that runs no dispatch stage and applies only the confidence floor to a review result,
    ///     whichever stages the pipeline profile names.
    /// </summary>
    public static IReviewPipeline<PerFileReviewContext> ConfidenceFloorOnly(AiReviewOptions options)
    {
        return new ConfidenceFloorPipeline(new FileByFileConfidenceFloorStage(options));
    }

    /// <summary>Thread memory that returns every draft unchanged.</summary>
    public static IThreadMemoryService NoThreadMemory()
    {
        var memory = Substitute.For<IThreadMemoryService>();
        memory.RetrieveAndReconsiderAsync(
                Arg.Any<Guid>(),
                Arg.Any<ReviewJob>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ReviewResult>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<float?>(),
                Arg.Any<ReviewSystemContext?>())
            .Returns(call => call.ArgAt<ReviewResult>(4));
        return memory;
    }

    /// <summary>A runtime resolver that resolves no model, so every tier and pass falls back or fails as without one.</summary>
    public static IAiRuntimeResolver NoModelRuntimes()
    {
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns<IResolvedAiChatRuntime>(_ => throw new InvalidOperationException("No model runtime is configured."));
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<IResolvedAiChatRuntime>(_ => throw new InvalidOperationException("No model runtime is configured."));
        return resolver;
    }

    /// <summary>A profile provider without profiles, so the reviewer uses its balanced fallback profile.</summary>
    public static IReviewPipelineProfileProvider NoPipelineProfiles()
    {
        var provider = Substitute.For<IReviewPipelineProfileProvider>();
        provider.GetProfiles().Returns([]);
        return provider;
    }

    /// <summary>A classifier that takes the tier from the number of changed lines and asks no model.</summary>
    public static IReviewComplexityClassifier SizeHeuristicClassifier()
    {
        var classifier = Substitute.For<IReviewComplexityClassifier>();
        classifier.ClassifyAsync(
                Arg.Any<Guid>(),
                Arg.Any<ChangedFile>(),
                Arg.Any<FanOutSignal>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => new TriageVerdict(
                ReviewDiffProcessor.ClassifyTier(call.ArgAt<ChangedFile>(1)),
                false,
                "size-heuristic (no classifier configured)"));
        return classifier;
    }

    /// <summary>A structural analyzer that analyzes no language.</summary>
    public static IStructuralCodeAnalyzer NoStructuralAnalysis()
    {
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(false);
        return analyzer;
    }

    private sealed class ConfidenceFloorPipeline(FileByFileConfidenceFloorStage stage) : IReviewPipeline<PerFileReviewContext>
    {
        public Task<PerFileReviewContext> ExecuteAsync(PerFileReviewContext context, CancellationToken cancellationToken)
        {
            return stage.ExecuteAsync(context, cancellationToken);
        }

        public Task<PerFileReviewContext> ExecuteAsync(
            PerFileReviewContext context,
            IEnumerable<string> stageIds,
            CancellationToken cancellationToken)
        {
            return stage.ExecuteAsync(context, cancellationToken);
        }
    }
}
