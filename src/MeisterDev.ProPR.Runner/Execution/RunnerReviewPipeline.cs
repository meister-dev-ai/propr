// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.ReviewFindingGate;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Runner.Execution;

/// <summary>
///     The review pipeline, composed for a host with no database and no credentials, from the same
///     collaborators and in the same shape as the control plane composes it.
///     <para>
///         This mirrors the in-process composition in <c>ReviewingModuleServiceCollectionExtensions</c> and
///         <c>AddReviewingExecution</c>, substituting only at the edges: completions go through the relay,
///         thread memory through the proxy, trace and results into the spool. Every deterministic part is
///         the same code on both sides: the finding gate, invariant facts, verification, relevance
///         filtering, triage, the lens prefilter, the profile catalogue and structural analysis. A
///         collaborator left out here would not produce a smaller review, it would produce a different one.
///     </para>
///     <para>
///         What cannot be supplied is declared, not dropped: every constructor parameter of the composed
///         types appears in <see cref="Report" /> as supplied, equivalent, or absent, a test holds the
///         report complete against those constructors, and the executor records a protocol event per
///         absence. When a collaborator is added to the in-process composition, the test fails here until
///         this composition names it too.
///     </para>
/// </summary>
internal sealed class RunnerReviewPipeline : IDisposable
{
    /// <summary>The filter the control plane's composition root selects; one constant on both sides.</summary>
    private const string SelectedCommentRelevanceFilterId = "hybrid-v1";

    private readonly ReviewTriageClassifier _classifier;

    private RunnerReviewPipeline(
        FileByFileReviewOrchestrator orchestrator,
        ReviewTriageClassifier classifier,
        IReadOnlyList<RunnerCompositionEntry> report)
    {
        this.Orchestrator = orchestrator;
        this._classifier = classifier;
        this.Report = report;
    }

    /// <summary>The orchestrator a leased job runs on.</summary>
    public FileByFileReviewOrchestrator Orchestrator { get; }

    /// <summary>Every constructor parameter of the composed pipeline, and how this side answers it.</summary>
    public IReadOnlyList<RunnerCompositionEntry> Report { get; }

    /// <summary>
    ///     Composes the pipeline for one leased job. The classifier this creates holds a semaphore, so the
    ///     pipeline is disposed with the job.
    /// </summary>
    public static RunnerReviewPipeline Compose(
        IOptions<AiReviewOptions> reviewOptions,
        IProtocolRecorder recorder,
        IReviewFileResultStore results,
        IChatClient defaultClient,
        IAiRuntimeResolver aiRuntimeResolver,
        ILogicalModelResolver logicalModelResolver,
        IThreadMemoryService memoryService,
        IProRVPrefilter proRvPrefilter,
        IStructuralCodeAnalyzer structuralAnalyzer,
        ILicensingCapabilityService licensing,
        Func<bool> budgetExhaustedSignal,
        ILoggerFactory loggerFactory)
    {
        var options = reviewOptions.Value;
        var logger = loggerFactory.CreateLogger<FileByFileReviewOrchestrator>();

        // The same stages the control plane registers, in the same construction.
        var perFilePipeline = new ReviewPipelineRunner<PerFileReviewContext>(
        [
            new FileByFileContextPrefetchStage(options, recorder, structuralAnalyzer),
            new FileByFileRiskMarkerStage(),
            new FileByFileConfidenceFloorStage(options, recorder),
            new FileByFileInfoCommentStripStage(recorder),
        ]);

        var claimExtractor = new DeterministicReviewClaimExtractor();
        var verifier = new CompositeReviewFindingVerifier(
            new DeterministicLocalReviewVerifier(),
            // The relay resolves every purpose to the manifest's default model, so the judge runs on that model here
            // and its tokens are recorded under the default category.
            new EvidenceBackedReviewVerifier(
                recorder,
                loggerFactory.CreateLogger<EvidenceBackedReviewVerifier>(),
                AiConnectionModelCategory.Default,
                reviewOptions: reviewOptions));
        var invariantFactProviders = new IReviewInvariantFactProvider[]
        {
            new DomainReviewInvariantFactProvider(),
            new PersistenceReviewInvariantFactProvider(),
        };

        var relevanceRegistry = new CommentRelevanceFilterRegistry(
            [
                new PassThroughCommentRelevanceFilter(),
                new HeuristicCommentRelevanceFilter(),
                new HybridCommentRelevanceFilter(new AiCommentRelevanceAmbiguityEvaluator(loggerFactory.CreateLogger<AiCommentRelevanceAmbiguityEvaluator>())),
            ],
            new CommentRelevanceFilterSelection(SelectedCommentRelevanceFilterId));

        var classifier = new ReviewTriageClassifier(
            aiRuntimeResolver,
            loggerFactory.CreateLogger<ReviewTriageClassifier>(),
            // The usage recorder writes to the database; the relay meters every completion centrally, so a
            // second record from here would double-count the call.
            usageRecorder: null);

        var fileReviewer = new FileReviewer(
            providerRegistry: null,
            new ToolAwareAiReviewCore(
                reviewOptions,
                loggerFactory.CreateLogger<ToolAwareAiReviewCore>(),
                new ManagedReviewSessionTransportFactory()),
            recorder,
            results,
            options,
            logger,
            perFilePipeline,
            memoryService,
            aiRuntimeResolver,
            new CommentRelevanceFilterExecutor(relevanceRegistry, recorder),
            invariantFactProviders,
            new LocalReviewVerificationExecutor(
                claimExtractor,
                verifier,
                recorder,
                loggerFactory.CreateLogger<LocalReviewVerificationExecutor>()),
            new ReviewPipelineProfileProvider(),
            proRvPrefilter,
            classifier,
            logicalModelResolver,
            structuralAnalyzer,
            exposureCollector: null);

        var planner = new FileReviewDispatchPlanner(
            results,
            recorder,
            fileReviewer,
            options,
            logger,
            budgetScopeAccessor: null,
            licensing,
            budgetExhaustedSignal);

        var qualityFilter = new QualityFilterExecutor(options, logger);
        var synthesis = ReviewSynthesisExecutor.Compose(
            results,
            recorder,
            logger,
            options,
            qualityFilter,
            claimExtractor,
            new PrLevelReviewVerificationExecutor(claimExtractor, new ReviewContextEvidenceCollector(), recorder, options, verifier, invariantFactProviders),
            new DeterministicReviewFindingGate(),
            invariantFactProviders,
            new SummaryReconciliationService(),
            aiRuntimeResolver,
            defaultClient);

        var orchestrator = new FileByFileReviewOrchestrator(
            results,
            defaultClient,
            logger,
            fileReviewer,
            planner,
            synthesis,
            qualityFilter,
            aiRuntimeResolver,
            // pr_wide-scope pass entries do not run on a runner, so the orchestrator skips them with a log line.
            prWideCandidateGeneratorFactory: () => null,
            logicalModelResolver);

        return new RunnerReviewPipeline(orchestrator, classifier, BuildReport());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this._classifier.Dispose();
    }

    /// <summary>
    ///     Names every constructor parameter of the composed types. The dispositions carry the meaning: an
    ///     absent collaborator is a decided and recorded divergence, and a parameter missing from this list
    ///     fails the drift test until it is given a disposition.
    /// </summary>
    private static List<RunnerCompositionEntry> BuildReport()
    {
        const RunnerCompositionDisposition supplied = RunnerCompositionDisposition.Supplied;
        const RunnerCompositionDisposition equivalent = RunnerCompositionDisposition.Equivalent;
        const RunnerCompositionDisposition absent = RunnerCompositionDisposition.Absent;

        return
        [
            new("aiCore", supplied, "the same core, calling through the relay"),
            new("protocolRecorder", supplied, "the spooling recorder"),
            new("jobRepository", supplied, "the spooling file-result store"),
            new("options", supplied, "bound by the shared binder from the same variables"),
            new("logger", supplied, "this host's logger"),
            new(
                "perFilePipeline", supplied,
                "the same per-file stages the control plane registers"),
            new("memoryService", supplied, "proxied to the control plane, the fourth proxied lookup"),
            new("aiRuntimeResolver", supplied, "the relay resolver; every purpose resolves to the manifest's model bindings"),
            new("commentRelevanceFilterExecutor", supplied, "the same three filters and the same selected id"),
            new("reviewInvariantFactProviders", supplied, "both providers; their facts are literals"),
            new("localReviewVerificationExecutor", supplied, "deterministic rules plus the evidence-backed verifier over the relay"),
            new("pipelineProfileProvider", supplied, "the static catalogue"),
            new("proRvPrefilter", supplied, "the embedded knowledge catalog"),
            new("complexityClassifier", supplied, "model-judged triage over the relay"),
            new("logicalModelResolver", supplied, "the relay resolver over the manifest's pass bindings"),
            new("structuralAnalyzer", supplied, "tree-sitter and Roslyn over the local worktrees"),
            new(
                "exposureCollector", absent,
                "per-file analytics exposure collection is available only in-process; compatible human-miss model attribution remains unavailable"),
            new("providerRegistry", absent, "native namespace projection is used only by the absent exposure collector"),
            new("chatClient", supplied, "the relayed default model"),
            new("fileReviewer", supplied, "composed above"),
            new("fileReviewDispatchPlanner", supplied, "composed above; two of its dependencies are absent, named below"),
            new(
                "reviewSynthesisExecutor", supplied,
                "composed as in-process from the same collaborators; the observe-only acceptance forecast does not run"),
            new("qualityFilterExecutor", supplied, "the same quality filter"),
            new(
                "budgetScopeAccessor",
                equivalent,
                "the relay's budget signal gates new files instead; the figures stay where completions are priced"),
            new("budgetExhaustedSignal", supplied, "latched by the relay client on soft-cap or refusal"),
            new(
                "licensingCapabilityService",
                supplied,
                "answers from the manifest; the parallel-file capability was resolved at dispatch"),
            new(
                "prWideCandidateGeneratorFactory",
                absent,
                "pr_wide-scope pass entries do not run remotely; such entries are skipped with a log line"),
        ];
    }
}

/// <summary>How the runner composition answers one constructor parameter of the review pipeline.</summary>
/// <param name="Parameter">The constructor parameter's name.</param>
/// <param name="Disposition">Supplied outright, equivalent by construction, or absent by decision.</param>
/// <param name="Note">What answers it, or what its absence costs.</param>
internal sealed record RunnerCompositionEntry(
    string Parameter,
    RunnerCompositionDisposition Disposition,
    string Note);

/// <summary>The three honest answers a composition can give for a collaborator.</summary>
internal enum RunnerCompositionDisposition
{
    /// <summary>Constructed and passed; the same code runs on both sides.</summary>
    Supplied,

    /// <summary>Passed as null, but the path that answers instead is the same one in-process prefers.</summary>
    Equivalent,

    /// <summary>Deliberately not available on this side; recorded on every review's trace.</summary>
    Absent,
}
