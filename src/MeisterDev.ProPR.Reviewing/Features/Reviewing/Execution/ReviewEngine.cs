// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.PrWideAgentic;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

/// <summary>
///     Reviews a pull request. The engine builds every stage of the review itself, from the services in
///     <see cref="ReviewEngineServices" />, so the server and a runner review with the same stages. An engine belongs to one
///     review job, because it keeps the triage model and the file groups of that job.
/// </summary>
public sealed class ReviewEngine : IFileByFileReviewOrchestrator, IDisposable
{
    private readonly FileByFileReviewOrchestrator _orchestrator;
    private readonly ReviewTriageClassifier _triage;

    private ReviewEngine(FileByFileReviewOrchestrator orchestrator, FileReviewer fileReviewer, ReviewTriageClassifier triage)
    {
        this._orchestrator = orchestrator;
        this._triage = triage;
        this.FileReviewer = fileReviewer;
    }

    /// <summary>Reviews a single file.</summary>
    internal FileReviewer FileReviewer { get; }

    /// <summary>Builds the stages of the review.</summary>
    /// <param name="services">The services of the host.</param>
    public static ReviewEngine Compose(ReviewEngineServices services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = services.Options.Value;
        var recorder = services.ProtocolRecorder;
        var logger = services.LoggerFactory.CreateLogger<FileByFileReviewOrchestrator>();

        var claims = new DeterministicReviewClaimExtractor();
        IReviewInvariantFactProvider[] facts = [new DomainReviewInvariantFactProvider(), new PersistenceReviewInvariantFactProvider()];
        var evidence = new ReviewContextEvidenceCollector();
        var gate = new DeterministicReviewFindingGate();
        var summaries = new SummaryReconciliationService();

        // The deterministic rules run first. The judge then decides every claim that the rules withhold for lack of evidence.
        var verifier = new CompositeReviewFindingVerifier(
            new DeterministicLocalReviewVerifier(),
            new EvidenceBackedReviewVerifier(
                recorder,
                services.LoggerFactory.CreateLogger<EvidenceBackedReviewVerifier>(),
                services.EvidenceJudgeTokenCategory,
                reviewOptions: services.Options));

        var triage = new ReviewTriageClassifier(services.ModelRuntimes, services.LoggerFactory.CreateLogger<ReviewTriageClassifier>(), services.UsageRecorder);
        var fileReviewer = new FileReviewer(
            services.ProviderRegistry,
            new ToolAwareAiReviewCore(
                services.Options, services.LoggerFactory.CreateLogger<ToolAwareAiReviewCore>(), new ManagedReviewSessionTransportFactory()),
            recorder,
            services.FileResults,
            options,
            logger,
            new ReviewPipelineRunner<PerFileReviewContext>(FileStages(options, recorder, services.StructuralAnalyzer)),
            services.ThreadMemory,
            services.ModelRuntimes,
            new CommentRelevanceFilterExecutor(RelevanceFilters(services), recorder),
            facts,
            new LocalReviewVerificationExecutor(claims, verifier, recorder, services.LoggerFactory.CreateLogger<LocalReviewVerificationExecutor>()),
            new ReviewPipelineProfileProvider(),
            services.KnowledgePrefilter,
            triage,
            services.LogicalModels,
            services.StructuralAnalyzer,
            services.ExposureCollector);

        var qualityFilter = new QualityFilterExecutor(options, logger);
        var synthesis = new ReviewSynthesisExecutor(
            services.FileResults,
            recorder,
            logger,
            options,
            new CandidateFindingFactory(claims),
            qualityFilter,
            new PrLevelReviewVerificationExecutor(claims, evidence, recorder, options, verifier, facts),
            gate,
            facts,
            summaries,
            services.ModelRuntimes,
            services.DefaultChatClient,
            // Two findings become one only when the judge confirms the same defect. Without a model for the judge, both stay.
            new SemanticFindingDeduplicator(new AiFindingMergeJudge(services.ModelRuntimes)),
            // The forecast check only adds observations to the trace. It changes no decision and no comment.
            new ReviewFindingFinalizationPipeline([new RereadFinalizationCheck(), new AcceptanceForecastCheck()], recorder),
            new AcceptanceForecastExecutor(recorder),
            new AiFindingRootCauseGrouper(services.ModelRuntimes));

        var orchestrator = new FileByFileReviewOrchestrator(
            services.FileResults,
            services.DefaultChatClient,
            logger,
            fileReviewer,
            new FileReviewDispatchPlanner(
                services.FileResults, recorder, fileReviewer, options, logger, services.BudgetScope, services.Licensing, services.BudgetExhausted),
            synthesis,
            qualityFilter,
            services.ModelRuntimes,
            services.PullRequestWidePasses
                ? new PrWideAgenticReviewOrchestrator(
                    services.Options,
                    services.LoggerFactory.CreateLogger<PrWideAgenticReviewOrchestrator>(),
                    gate,
                    facts,
                    claims,
                    evidence,
                    summaries,
                    verifier,
                    services.ModelRuntimes,
                    services.FileResults)
                : null,
            services.LogicalModels);

        return new ReviewEngine(orchestrator, fileReviewer, triage);
    }

    /// <inheritdoc />
    public Task<ReviewResult> ReviewAsync(
        ReviewJob job, PullRequest pr, ReviewSystemContext baseContext, CancellationToken ct, IChatClient? overrideClient = null) =>
        this._orchestrator.ReviewAsync(job, pr, baseContext, ct, overrideClient);

    /// <inheritdoc />
    public void Dispose() => this._triage.Dispose();

    /// <summary>The stages that prepare the context of a file and treat its findings.</summary>
    internal static IReadOnlyList<IReviewPipelineStage<PerFileReviewContext>> FileStages(
        AiReviewOptions options, IProtocolRecorder recorder, IStructuralCodeAnalyzer structuralAnalyzer) =>
    [
        new FileByFileContextPrefetchStage(options, recorder, structuralAnalyzer),
        new FileByFileRiskMarkerStage(structuralAnalyzer),
        new FileByFileConfidenceFloorStage(options, recorder),
        new FileByFileInfoCommentStripStage(recorder),
    ];

    private static CommentRelevanceFilterRegistry RelevanceFilters(ReviewEngineServices services) => new(
        [
            new PassThroughCommentRelevanceFilter(),
            new HeuristicCommentRelevanceFilter(),
            new HybridCommentRelevanceFilter(
                new AiCommentRelevanceAmbiguityEvaluator(services.LoggerFactory.CreateLogger<AiCommentRelevanceAmbiguityEvaluator>())),
        ],
        new CommentRelevanceFilterSelection(services.CommentRelevanceFilterId));
}
