// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using System.Text.Json;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;

/// <summary>
///     Tests for multi-pass union generation in <see cref="FileReviewer" />: it runs additional independent
///     passes only for in-scope tiers, unions every distinct finding before the single persistence write, records
///     per-pass provenance, and — when the client has not opted in — behaves identically to a single-pass review.
/// </summary>
public sealed class FileReviewerMultiPassUnionTests
{
    [Fact]
    public async Task SoftCapAnalyticsFailurePreservesTheSkipWithoutCreatingAnOrdinaryCheckpoint()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        this._jobRepository.AddFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("retention unavailable"));
        this._jobRepository.RecordModelManifestAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<ModelReviewManifest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("retention unavailable"));
        var planner = new FileReviewDispatchPlanner(
            this._jobRepository, this._recorder, reviewer, new AiReviewOptions(),
            NullLogger<FileByFileReviewOrchestrator>.Instance, spendingLimit: new SignalSpendingLimit(() => true));
        var result = await planner.ExecuteAsync(job, pr, MultiPassContext(1), Substitute.For<IChatClient>(), CancellationToken.None);
        Assert.Empty(result.Exceptions);
        await this._jobRepository.DidNotReceive().AddFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>());
        await this._aiCore.DidNotReceive().ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
    }

    // Each AI call returns a distinct concrete finding so the union across passes is observable and nothing
    // is dropped by the per-file filters (Warning severity, no hedge/vague/info phrasing).
    private static readonly IReadOnlyList<ReviewComment> PassComments =
    [
        new("Program.cs", 10, CommentSeverity.Warning, "Null reference risk when config is missing."),
        new("Program.cs", 40, CommentSeverity.Warning, "Resource leak: the stream is never disposed."),
        new("Program.cs", 70, CommentSeverity.Warning, "Off-by-one error in the loop bound."),
        new("Program.cs", 90, CommentSeverity.Warning, "Unchecked cast can throw at runtime."),
    ];

    private static readonly string[] NullRefLeakOffByOneMessages =
    [
        "Null reference risk when config is missing.",
        "Resource leak: the stream is never disposed.",
        "Off-by-one error in the loop bound.",
    ];

    private static readonly string?[] TierThenGpt54ThenGpt54Mini =
        ["gpt-5.3-codex", "gpt-5.4", "gpt-5.4-mini"];

    private static readonly string?[] Gpt54ThenCodexTwice =
        ["gpt-5.4", "gpt-5.3-codex", "gpt-5.3-codex"];

    private static readonly string?[] CodexThenGpt54Twice =
        ["gpt-5.3-codex", "gpt-5.4", "gpt-5.4"];

    private readonly IAiReviewCore _aiCore = Substitute.For<IAiReviewCore>();

    // Reason string recorded for each opened protocol pass, in call order.
    private readonly List<string?> _beginReasons = [];
    private readonly IJobRepository _jobRepository = Substitute.For<IJobRepository>();

    // Active lens observed on each AI call's context, in call order (null for the baseline and ordinary passes,
    // the lens value for a lens pass) — lets tests assert which passes ran under a specialist lens.
    private readonly List<string?> _observedLenses = [];

    // Model id observed on each AI call's context, in call order (baseline pass first, then resample passes).
    private readonly List<string?> _observedModelIds = [];

    // Reasoning level observed on each AI call's context, in call order (baseline pass first).
    private readonly List<string?> _observedLevels = [];
    private readonly IProtocolRecorder _recorder = Substitute.For<IProtocolRecorder>();
    private int _aiCallCount;
    private ReviewFileResult? _persistedResult;

    public FileReviewerMultiPassUnionTests()
    {
        this._recorder
            .BeginAsync(
                Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<AiConnectionModelCategory?>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<ReviewPassKind?>(), Arg.Any<string?>())
            .Returns(ci =>
            {
                this._beginReasons.Add(ci.ArgAt<string?>(8));
                return Guid.NewGuid();
            });

        // Capture the per-file result at the single completion write so tests can inspect the unioned comments.
        this._jobRepository
            .When(r => r.UpdateFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var result = ci.ArgAt<ReviewFileResult>(0);
                if (result.IsComplete)
                {
                    this._persistedResult = result;
                }
            });
    }

    private FileReviewer CreateReviewer(
        IAiRuntimeResolver? aiRuntimeResolver = null,
        ILogicalModelResolver? logicalModelResolver = null,
        IStructuralCodeAnalyzer? structuralAnalyzer = null,
        ILogger<FileByFileReviewOrchestrator>? logger = null,
        LocalReviewVerificationExecutor? verificationExecutor = null)
    {
        this._aiCore
            .ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.ArgAt<ReviewSystemContext>(1);
                ctx.LoopMetrics = new ReviewLoopMetrics(0, null, null, 90, 100, 10, 1);
                this._observedModelIds.Add(ctx.ModelId);
                this._observedLenses.Add(ctx.ActiveLens);
                this._observedLevels.Add(ctx.ActiveReasoningLevel);
                var template = PassComments[Math.Min(this._aiCallCount, PassComments.Count - 1)];
                this._aiCallCount++;
                // Anchor each finding to the file under review so it survives per-file filtering regardless of the
                // fixture's path (security-floor fixtures use a security-sensitive path, not Program.cs).
                var filePath = ctx.PerFileHint?.FilePath ?? template.FilePath;
                var comment = new ReviewComment(filePath, template.LineNumber, template.Severity, template.Message);
                return new ReviewResult("summary", [comment]);
            });

        return TestFileReviewers.Create(
            null,
            this._aiCore,
            this._recorder,
            this._jobRepository,
            new AiReviewOptions(),
            logger ?? NullLogger<FileByFileReviewOrchestrator>.Instance,
            null,
            null,
            aiRuntimeResolver,
            null,
            null,
            verificationExecutor,
            null,
            logicalModelResolver: logicalModelResolver,
            structuralAnalyzer: structuralAnalyzer);
    }

    // Minimal chat-capable configured-model DTO carrying the RemoteModelId the review core selects on.
    private static AiConfiguredModelDto ConfiguredModel(string remoteModelId)
    {
        return new AiConfiguredModelDto(
            Guid.NewGuid(),
            remoteModelId,
            remoteModelId,
            [AiOperationKind.Chat],
            [ProviderDeclaredProtocolModes.Auto]);
    }

    // Builds a changed file whose size heuristic lands on the requested tier (<=30 Low, <=150 Medium, else High).
    private static ChangedFile FileForTier(FileComplexityTier tier)
    {
        var changedLines = tier switch
        {
            FileComplexityTier.Low => 5,
            FileComplexityTier.Medium => 60,
            _ => 200,
        };

        var diff = new StringBuilder("@@ -1,1 +1,1 @@\n");
        for (var i = 0; i < changedLines; i++)
        {
            diff.Append("+ added line ").Append(i).Append('\n');
        }

        return new ChangedFile("Program.cs", ChangeType.Edit, "full content", diff.ToString());
    }

    private static (ReviewJob job, PullRequest pr) Fixture(ChangedFile file)
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 32, 1);
        var pr = new PullRequest(
            "https://dev.azure.com/org", "proj", "repo", "repo", 32, 1, "PR", null, "feature/x", "main",
            new List<ChangedFile> { file }.AsReadOnly());
        return (job, pr);
    }

    private static ReviewSystemContext MultiPassContext(int passCount)
    {
        return new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = passCount,
            // Supply an eval-harness resample model so the fan-out runs over the tier connection (the production
            // per-client review-pass path is covered separately).
            MultiPassDiversity = new MultiPassDiversity(DefaultModel: "gpt-5.4"),
        };
    }

    // Production multi-pass context: no eval pass count, the extra passes come from the ordered review-pass list.
    // Each configured model id becomes an ordinary (lens-less) resample pass.
    private static ReviewSystemContext ProductionContext(string tierModelId, params Guid[] passModelIds)
    {
        return ProductionContextWithPasses(tierModelId, passModelIds.Select(id => new ReviewPassSpec(id)).ToArray());
    }

    // Production multi-pass context whose passes carry explicit specs, so a pass can opt into a specialist lens.
    private static ReviewSystemContext ProductionContextWithPasses(string tierModelId, params ReviewPassSpec[] passes)
    {
        return new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            ModelId = tierModelId,
            ReviewPasses = passes,
        };
    }

    // A changed file at a security-sensitive path (fires the security floor's deterministic path leg) sized to the
    // requested tier, so a security-lens pass is in scope regardless of the model-judged complexity tier.
    private static ChangedFile SecurityFileForTier(FileComplexityTier tier)
    {
        var sized = FileForTier(tier);
        return new ChangedFile("src/auth/TokenValidator.cs", ChangeType.Edit, "full content", sized.UnifiedDiff);
    }

    // A resolved chat runtime whose configured model carries the given remote id; the observed context ModelId on
    // each resample pass is this value, so tests can assert which model each pass ran on.
    private static IResolvedAiChatRuntime RuntimeForModel(string remoteModelId)
    {
        var runtime = Substitute.For<IResolvedAiChatRuntime>();
        runtime.ChatClient.Returns(Substitute.For<IChatClient>());
        runtime.Model.Returns(ConfiguredModel(remoteModelId));
        return runtime;
    }

    [Fact]
    public async Task ClosedInventoryRetainsAProvenOutOfScopeModelAssignmentWithoutCallingIt()
    {
        var modelId = Guid.NewGuid();
        var resolver = Substitute.For<IAiRuntimeResolver>();
        var runtime = RuntimeForModel("model-b");
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), modelId, Arg.Any<CancellationToken>()).Returns(runtime);
        var reviewer = this.CreateReviewer(aiRuntimeResolver: resolver);
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, ProductionContext("model-a", modelId), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.NotNull(this._persistedResult!.ModelEvidence);
        Assert.True(this._persistedResult.ModelEvidence.InventoryComplete);
        Assert.Contains(
            this._persistedResult.ModelEvidence.Passes, pass => pass.ModelId == "model-b" && pass.Disposition == ModelGenerationDisposition.NotApplicable);
        await this._aiCore.Received(1).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CompletedBaselineIsCheckpointedBeforeAnAdditionalModelFails()
    {
        var reviewer = this.CreateReviewer();
        var calls = 0;
        this._aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1
                ? Task.FromResult(
                    new ReviewResult("zero", [])
                        { GenerationDisposition = ModelGenerationDisposition.Completed })
                : Task.FromException<ReviewResult>(new InvalidOperationException("failed")));
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        var context = MultiPassContext(2);
        context.ModelId = "model-a";

        await Assert.ThrowsAsync<InvalidOperationException>(() => reviewer.ReviewAsync(
            job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None));

        var checkpoint = this._jobRepository.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "UpdateFileResultAsync")
            .Select(call => (ReviewFileResult)call.GetArguments()[0]!).Last();
        Assert.NotNull(checkpoint.ModelEvidence);
        Assert.Contains(checkpoint.ModelEvidence.Passes, pass => pass.ModelId == "model-a" && pass.IsCertified && pass.Candidates.Count == 0);
        Assert.Contains(checkpoint.ModelEvidence.Passes, pass => pass.ModelId == "gpt-5.4" && pass.Disposition == ModelGenerationDisposition.Failed);
    }

    // The baseline pass runs at the level its tier purpose's assignment or logical model chose, then at the client's
    // baseline level, then at the default level of the tier's configured model.
    [Theory]
    [InlineData("high", null, null, "high")]
    [InlineData("low", "high", "none", "low")]
    [InlineData(null, "medium", "none", "medium")]
    [InlineData(null, null, "none", "none")]
    public async Task TheBaselinePass_RunsAtTheLevelChosenForItsTier(
        string? configuredLevel,
        string? clientBaseline,
        string? modelDefault,
        string expected)
    {
        var tier = RuntimeForModel("tier-model");
        tier.Capabilities.Returns(Capabilities(configuredLevel, modelDefault));
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(tier);
        var reviewer = this.CreateReviewer(aiRuntimeResolver: resolver);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        var context = ProductionContext("tier-model");
        context.BaselineReasoningLevel = clientBaseline;

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, tier.ChatClient, CancellationToken.None);

        Assert.Equal(expected, this._observedLevels[0]);
    }

    // The baseline pass takes the level chosen for its tier, and a pass that names a logical model takes the level of
    // that logical model. The client's baseline level applies to neither here.
    [Fact]
    public async Task TheBaselineAndANameBasedPass_EachRunAtTheLevelOfTheirOwnLogicalModel()
    {
        var reviewer = this.ReviewerWithTierAndDeepPass("low", passRuntimeLevel: "high");
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        var context = ProductionContextWithPasses("tier-model", new ReviewPassSpec(Guid.Empty, LogicalModelName: "deep"));
        context.BaselineReasoningLevel = "medium";

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(["tier-model", "logical-deep"], this._observedModelIds);
        Assert.Equal(["low", "high"], this._observedLevels);
    }

    // The level of a pass wins over the level of its logical model.
    [Fact]
    public async Task ThePassLevel_WinsOverTheLevelOfItsLogicalModel()
    {
        var reviewer = this.ReviewerWithTierAndDeepPass("low", passRuntimeLevel: "high");
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        var context = ProductionContextWithPasses("tier-model", new ReviewPassSpec(Guid.Empty, ReasoningLevel: "max", LogicalModelName: "deep"));

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(["low", "max"], this._observedLevels);
    }

    // A file whose tier resolves to no model is reviewed on the default client, at the level chosen for the default
    // review model and then at the client's baseline level.
    [Theory]
    [InlineData(null, "high", "high")]
    [InlineData("xhigh", "high", "xhigh")]
    public async Task WithoutAModelForTheTier_TheBaselinePassRunsAtTheLevelOfTheDefaultModel(
        string? defaultConfiguredLevel,
        string clientBaseline,
        string expected)
    {
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IResolvedAiChatRuntime>(new InvalidOperationException("No model for the tier.")));
        var reviewer = this.CreateReviewer(aiRuntimeResolver: resolver);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        var context = ProductionContext("default-model");
        context.BaselineReasoningLevel = clientBaseline;
        context.RuntimeCapabilities = Capabilities(defaultConfiguredLevel, null);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(expected, this._observedLevels[0]);
    }

    private FileReviewer ReviewerWithTierAndDeepPass(string tierLevel, string passRuntimeLevel)
    {
        var tier = RuntimeForModel("tier-model");
        tier.Capabilities.Returns(Capabilities(tierLevel, null));
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(tier);
        var passRuntime = RuntimeForModel("logical-deep");
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        logicalResolver
            .ResolveChatRuntimeAsync(Arg.Any<Guid>(), "deep", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelChatRuntime(passRuntime, "deep", LogicalModelLayer.TenantCatalog, passRuntimeLevel));
        return this.CreateReviewer(aiRuntimeResolver: resolver, logicalModelResolver: logicalResolver);
    }

    private static AgentReviewRuntimeCapabilities Capabilities(string? configuredLevel, string? modelDefault)
    {
        return new AgentReviewRuntimeCapabilities(
            false,
            false,
            false,
            false,
            DefaultReasoningLevel: modelDefault,
            ConfiguredReasoningLevel: configuredLevel);
    }

    [Fact]
    public async Task EqualCohortLabelsKeepEachActualConfiguredRuntimeIdentity()
    {
        var baseline = RuntimeForModel("same-remote");
        var additional = RuntimeForModel("same-remote");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(baseline);
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), additional.Model.Id, Arg.Any<CancellationToken>()).Returns(additional);
        var reviewer = this.CreateReviewer(aiRuntimeResolver: resolver);
        var checkpoints = new List<ModelReviewEvidence>();
        this._jobRepository.When(store => store.UpdateFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>())).Do(call =>
        {
            if (call.Arg<ReviewFileResult>().ModelEvidence is { } proof)
            {
                checkpoints.Add(proof);
            }
        });
        this._aiCore.ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewResult("zero", []) { GenerationDisposition = ModelGenerationDisposition.Completed });
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);
        await reviewer.ReviewAsync(
            job, pr, file, 1, 1, ProductionContext("same-remote", additional.Model.Id), null, baseline.ChatClient, CancellationToken.None);
        var passes = this._persistedResult!.ModelEvidence!.Passes.Where(pass => pass.IsCertified).OrderBy(pass => pass.Ordinal).ToArray();
        Assert.Equal(2, passes.Length);
        Assert.NotEqual(baseline.Model.Id, additional.Model.Id);
        Assert.Equal(baseline.Model.Id, passes[0].ConfiguredModelId);
        Assert.Equal(additional.Model.Id, passes[1].ConfiguredModelId);
        Assert.All(checkpoints.Where(proof => proof.InventoryComplete), proof => Assert.Contains(proof.Passes, pass => pass.Ordinal == 1));
    }

    [Fact]
    public async Task FlagOff_RunsSinglePass_ByteIdenticalToToday()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        // Flag off — even a Medium file must not fan out.
        var baseContext = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = false,
            MultiPassUnionPassCount = 3,
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, baseContext, null, Substitute.For<IChatClient>(), CancellationToken.None);

        await this._aiCore.Received(1).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
        Assert.NotNull(this._persistedResult);
        var comments = this._persistedResult!.Comments!;
        Assert.Single(comments);
        // No union stamping when the flag is off — provenance is exactly as a single-pass review produces.
        Assert.Null(comments[0].OriginPassKind);
        await this._recorder.DidNotReceive().RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EvalResamplePasses_PreserveEveryJudgeWithheldFindingAndItsProducingMetadata()
    {
        var verifier = Substitute.For<IReviewFindingVerifier>();
        verifier.VerifyAsync(
            Arg.Any<IReadOnlyList<VerificationWorkItem>>(), Arg.Any<IReadOnlyList<InvariantFact>>(),
            Arg.Any<ReviewVerificationContext?>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult<IReadOnlyList<VerificationOutcome>>(
            call.Arg<IReadOnlyList<VerificationWorkItem>>().Select(item => new VerificationOutcome(
                item.Claim.ClaimId, item.Claim.FindingId,
                VerificationOutcome.NonVerifiableKind, FinalGateDecision.SummaryOnlyDisposition, [], [], VerificationOutcome.NoEvidence,
                null, VerificationOutcome.AiMicroVerifierEvaluator, true) { JudgeDegradation = EvidenceJudgeDegradations.OutputLimit }).ToList()));
        var executor = new LocalReviewVerificationExecutor(new DeterministicReviewClaimExtractor(), verifier, this._recorder);
        var reviewer = this.CreateReviewer(verificationExecutor: executor);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(3), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Empty(this._persistedResult!.Comments!);
        Assert.Equal(3, this._persistedResult.WithheldFindings!.Count);
        Assert.All(this._persistedResult.WithheldFindings, finding => Assert.Equal(EvidenceJudgeDegradations.OutputLimit, finding.ReasonCode));
        Assert.Equal(2, this._persistedResult.WithheldFindings[1].Comment.OriginPassIndex);
        Assert.Equal(3, this._persistedResult.WithheldFindings[2].Comment.OriginPassIndex);
        Assert.Equal("gpt-5.4", this._persistedResult.WithheldFindings[1].Comment.OriginModelId);
    }

    [Fact]
    public async Task LowTier_RunsSinglePass_EvenWhenEnabled()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(3), null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Tier binding: multi-pass union runs only for Medium/High tiers; a Low-tier file gets exactly one pass.
        await this._aiCore.Received(1).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());
        await this._recorder.DidNotReceive().RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(FileComplexityTier.Medium)]
    [InlineData(FileComplexityTier.High)]
    public async Task InScopeTier_FansOutKTimes_AndUnionsDistinctFindings(FileComplexityTier tier)
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(tier);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(3), null, Substitute.For<IChatClient>(), CancellationToken.None);

        // k=3 fan-out: the baseline pass plus two resamples.
        await this._aiCore.Received(3).ReviewAsync(Arg.Any<PullRequest>(), Arg.Any<ReviewSystemContext>(), Arg.Any<CancellationToken>());

        // Union preserves every distinct finding — the three passes each contributed one.
        Assert.NotNull(this._persistedResult);
        var comments = this._persistedResult!.Comments!;
        Assert.Equal(3, comments.Count);
        Assert.Equal(NullRefLeakOffByOneMessages, comments.Select(c => c.Message).ToArray());
    }

    [Fact]
    public async Task EachFindingNamesTheDefinitionItsLineFallsInside()
    {
        // A line number says where a finding is; the definition says what it is about, and it is what makes
        // "which parts of this codebase keep producing findings" answerable later.
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.IsAvailable.Returns(true);
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer
            .ResolveEnclosingDefinitionsAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns([new EnclosingDefinition(DefinitionKind.Method, "Process", 10, 40, 120)]);

        var reviewer = this.CreateReviewer(structuralAnalyzer: analyzer);
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(0), null, Substitute.For<IChatClient>(), CancellationToken.None);

        var comment = this._persistedResult!.Comments![0];
        Assert.Equal("Process", comment.OriginSymbolName);
        Assert.Equal(nameof(DefinitionKind.Method), comment.OriginSymbolKind);
    }

    [Fact]
    public async Task AFindingWhoseLineFallsOutsideEveryDefinitionStaysUnattributed()
    {
        // Rather than reaching for the nearest definition: a using directive or a file-level statement belongs to
        // no method, and saying it does would put findings in code that never produced them.
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.IsAvailable.Returns(true);
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer
            .ResolveEnclosingDefinitionsAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns([]);

        var reviewer = this.CreateReviewer(structuralAnalyzer: analyzer);
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(0), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Null(this._persistedResult!.Comments![0].OriginSymbolName);
    }

    [Fact]
    public async Task TheFileIsParsedOnceHoweverManyLinesAreAttributed()
    {
        // Provenance is metadata, and neither analyzer backend caches a parse: asking per line would parse the
        // same file once per finding on the review's own hot path. The port takes every range in one request.
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.IsAvailable.Returns(true);
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer
            .ResolveEnclosingDefinitionsAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new EnclosingDefinition(DefinitionKind.Class, "Program", 1, 120, 120),
                new EnclosingDefinition(DefinitionKind.Method, "Process", 10, 40, 120),
            ]);

        var reviewer = this.CreateReviewer(structuralAnalyzer: analyzer);
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(0), null, Substitute.For<IChatClient>(), CancellationToken.None);

        await analyzer.Received(1).ResolveEnclosingDefinitionsAsync(
            Arg.Any<StructuralParseRequest>(),
            Arg.Any<CancellationToken>());

        // The innermost definition containing the line wins, so the finding names the method rather than the class
        // that also spans it.
        Assert.Equal("Process", this._persistedResult!.Comments![0].OriginSymbolName);
    }

    [Fact]
    public async Task AnAnalyzerThatThrowsCostsTheProvenanceAndNotTheReview()
    {
        var analyzer = Substitute.For<IStructuralCodeAnalyzer>();
        analyzer.IsAvailable.Returns(true);
        analyzer.CanAnalyze(Arg.Any<string>()).Returns(true);
        analyzer
            .ResolveEnclosingDefinitionsAsync(Arg.Any<StructuralParseRequest>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<EnclosingDefinition>>(_ => throw new InvalidOperationException("parser fault"));

        var reviewer = this.CreateReviewer(structuralAnalyzer: analyzer);
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(0), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.NotEmpty(this._persistedResult!.Comments!);
        Assert.Null(this._persistedResult!.Comments![0].OriginSymbolName);
    }

    [Fact]
    public async Task WithNoAnalyzerConfiguredTheReviewIsUnchanged()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(0), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.NotEmpty(this._persistedResult!.Comments!);
        Assert.Null(this._persistedResult!.Comments![0].OriginSymbolName);
    }

    [Fact]
    public async Task InScopeTier_RecordsProvenancePerPass()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.High);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(3), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.NotNull(this._persistedResult);
        var comments = this._persistedResult!.Comments!;

        // The baseline pass keeps its natural (unstamped) origin; the two resamples are tagged as union passes.
        Assert.Null(comments[0].OriginPassKind);
        Assert.Equal(nameof(ReviewPassKind.MultiPassUnion), comments[1].OriginPassKind);
        Assert.Equal(nameof(ReviewPassKind.MultiPassUnion), comments[2].OriginPassKind);

        // Each resample finding also carries the 1-based pass index (baseline = pass 1, so resamples are 2 and 3),
        // which the frontend renders as "Pass N". The baseline finding has no numbered origin.
        Assert.Null(comments[0].OriginPassIndex);
        Assert.Equal(2, comments[1].OriginPassIndex);
        Assert.Equal(3, comments[2].OriginPassIndex);

        // A single completion event records the per-pass catch counts so funnel attribution keeps working.
        await this._recorder.Received(1).RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InScopeTier_RecordsPassIndexInProtocolReason()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.High);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, MultiPassContext(3), null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Each additional union pass opens a protocol pass whose reason carries the 1-based pass index in the
        // "pass #N" form the frontend parses (/pass #(\d+)/) to render "Pass N". k=3 => resample passes #2 and #3.
        var unionReasons = this._beginReasons
            .Where(reason => reason is not null && reason.Contains("multi-pass union", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(2, unionReasons.Count);
        Assert.All(unionReasons, reason => Assert.Matches(@"pass #\d+", reason!));
        Assert.Contains(unionReasons, reason => reason!.Contains("pass #2", StringComparison.Ordinal));
        Assert.Contains(unionReasons, reason => reason!.Contains("pass #3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resampling_ResamplePassesUseDefaultModel_BaselineKeepsTierModel()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        var baseContext = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 3,
            // The file's tier model; resample passes must switch off this to the diversity default model.
            ModelId = "gpt-5.3-codex",
            MultiPassDiversity = new MultiPassDiversity(DefaultModel: "gpt-5.4"),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, baseContext, null, Substitute.For<IChatClient>(), CancellationToken.None);

        // k=3: the baseline pass plus two resamples, observed in call order.
        Assert.Equal(3, this._observedModelIds.Count);
        // The baseline pass stays on the file's tier model.
        Assert.Equal("gpt-5.3-codex", this._observedModelIds[0]);
        // The resample passes run the diversity default model — the recall lever.
        Assert.Equal("gpt-5.4", this._observedModelIds[1]);
        Assert.Equal("gpt-5.4", this._observedModelIds[2]);
    }

    [Fact]
    public async Task Production_FlagOnEmptyPassList_SkipsExtraPasses_SinglePass()
    {
        // Flag on, but the client configured no review passes: exactly one pass runs and a skip event is recorded
        // (never a tier-model resample). No completion event.
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(job, pr, file, 1, 1, ProductionContext("gpt-5.3-codex"), null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Single(this._observedModelIds);
        Assert.Equal("gpt-5.3-codex", this._observedModelIds[0]);
        await this._recorder.Received(1).RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionSkipped,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await this._recorder.DidNotReceive().RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Production_ResolvesEachPassFromReviewPassList_BaselineKeepsTierModel()
    {
        // Two configured review-pass models: the baseline keeps the tier model, and each additional pass runs on the
        // model resolved for its own configured-model id — the union then preserves every distinct finding.
        var firstPassModel = Guid.NewGuid();
        var secondPassModel = Guid.NewGuid();
        // Build the runtimes first: configuring a substitute inside another substitute's Returns(...) corrupts
        // NSubstitute's last-call tracking.
        var firstRuntime = RuntimeForModel("model-a");
        var secondRuntime = RuntimeForModel("model-b");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), firstPassModel, Arg.Any<CancellationToken>())
            .Returns(firstRuntime);
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), secondPassModel, Arg.Any<CancellationToken>())
            .Returns(secondRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1, ProductionContext("gpt-5.3-codex", firstPassModel, secondPassModel), null,
            Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline + two passes, each on its own resolved model.
        Assert.Equal(3, this._observedModelIds.Count);
        Assert.Equal("gpt-5.3-codex", this._observedModelIds[0]);
        Assert.Equal("model-a", this._observedModelIds[1]);
        Assert.Equal("model-b", this._observedModelIds[2]);

        Assert.NotNull(this._persistedResult);
        var comments = this._persistedResult!.Comments!;
        Assert.Equal(3, comments.Count);
        Assert.Equal(NullRefLeakOffByOneMessages, comments.Select(c => c.Message).ToArray());

        // Each finding records the model that produced it, not the model the file's tier happened to start on.
        // This is what makes reviewer quality readable per model later.
        Assert.Equal(["gpt-5.3-codex", "model-a", "model-b"], comments.Select(c => c.OriginModelId));

        await this._recorder.Received(1).RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // A name-based pass resolves through the logical-model catalog — the runtime + effort come from the
    // resolved role, not from a configured-model id on the pass.
    [Fact]
    public async Task Production_NameBasedPass_ResolvesViaLogicalModelCatalog()
    {
        var passRuntime = RuntimeForModel("logical-deep");
        // The production resolver builds the runtime with the role name on it, so the pass carries the configured
        // name as well as the remote model it currently resolves to.
        passRuntime.LogicalModelName.Returns("deep");
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        logicalResolver
            .ResolveChatRuntimeAsync(Arg.Any<Guid>(), "deep", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new ResolvedLogicalModelChatRuntime(passRuntime, "deep", LogicalModelLayer.TenantCatalog, "high"));

        var reviewer = this.CreateReviewer(logicalModelResolver: logicalResolver);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses("gpt-5.3-codex", new ReviewPassSpec(Guid.Empty, LogicalModelName: "deep")),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline (tier) + one name-based pass resolved via the catalog.
        Assert.Equal(2, this._observedModelIds.Count);
        Assert.Equal("gpt-5.3-codex", this._observedModelIds[0]);
        Assert.Equal("logical-deep", this._observedModelIds[1]);

        // The pass's findings carry both identities: the configured name an operator compares models by, and the
        // remote model it currently resolves to, because that name can be repointed.
        Assert.NotNull(this._persistedResult);
        var passComment = this._persistedResult!.Comments![1];
        Assert.Equal("deep", passComment.OriginLogicalModelName);
        Assert.Equal("logical-deep", passComment.OriginModelId);

        await logicalResolver.Received(1)
            .ResolveChatRuntimeAsync(Arg.Any<Guid>(), "deep", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Production_UnresolvablePassModel_SkipsThatPassRunsOthers()
    {
        // The first configured pass model cannot be resolved (e.g. deleted): that pass is skipped with a per-pass
        // trace note, the remaining pass still runs, and the baseline is never resampled on the tier model.
        var missingPassModel = Guid.NewGuid();
        var resolvablePassModel = Guid.NewGuid();
        var resolvableRuntime = RuntimeForModel("model-b");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), missingPassModel, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IResolvedAiChatRuntime>(new InvalidOperationException("model deleted")));
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), resolvablePassModel, Arg.Any<CancellationToken>())
            .Returns(resolvableRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = FileForTier(FileComplexityTier.High);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1, ProductionContext("gpt-5.3-codex", missingPassModel, resolvablePassModel), null,
            Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline + only the resolvable pass — the unresolvable one is dropped.
        Assert.Equal(2, this._observedModelIds.Count);
        Assert.Equal("gpt-5.3-codex", this._observedModelIds[0]);
        Assert.Equal("model-b", this._observedModelIds[1]);

        await this._recorder.Received(1).RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionPassSkipped,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await this._recorder.Received(1).RecordReviewStrategyEventAsync(
            Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionCompleted,
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // A pass that names a logical model has no configured model id. When its resolution fails, the warning and the
    // skip event name the logical model and the exception type, so the cause is visible without the stack trace.
    [Fact]
    public async Task Production_UnresolvableLogicalModelPass_RecordsNameAndFailure()
    {
        var logicalResolver = Substitute.For<ILogicalModelResolver>();
        logicalResolver
            .ResolveChatRuntimeAsync(Arg.Any<Guid>(), "deep", Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ResolvedLogicalModelChatRuntime>(new InvalidOperationException("resolution failed")));
        string? skipDetails = null;
        this._recorder
            .RecordReviewStrategyEventAsync(
                Arg.Any<Guid>(), ReviewProtocolEventNames.MultiPassUnionPassSkipped,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => skipDetails = ci.ArgAt<string?>(3));
        var logger = new CapturingLogger();

        var reviewer = this.CreateReviewer(logicalModelResolver: logicalResolver, logger: logger);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses("gpt-5.3-codex", new ReviewPassSpec(Guid.Empty, LogicalModelName: "deep")),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.NotNull(skipDetails);
        using var details = JsonDocument.Parse(skipDetails!);
        Assert.Equal("deep", details.RootElement.GetProperty("logicalModelName").GetString());
        Assert.Equal(nameof(InvalidOperationException), details.RootElement.GetProperty("failure").GetString());
        Assert.False(details.RootElement.TryGetProperty("configuredModelId", out _));

        var warning = Assert.Single(logger.Entries, entry => entry.Exception is InvalidOperationException);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("deep", warning.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecurityLens_RunsOnFlaggedFile_EvenAtLowTier()
    {
        // A security-lens pass runs on a security-flagged file regardless of tier — here a Low-tier auth file the
        // ordinary Medium/High gate would exclude — so the lens reaches the discovery-limited population.
        var lensModel = Guid.NewGuid();
        var lensRuntime = RuntimeForModel("security-model");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), lensModel, Arg.Any<CancellationToken>())
            .Returns(lensRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = SecurityFileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses("gpt-5.3-codex", new ReviewPassSpec(lensModel, ReviewPassLens.Security)),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline + the security-lens pass, which ran with ActiveLens=security so it selects the specialist prompt.
        Assert.Equal(2, this._observedModelIds.Count);
        Assert.Equal(new[] { null, ReviewPassLens.Security }, this._observedLenses.ToArray());

        // The lens pass's finding carries the lens on its provenance so the UI can render "Pass N · Security".
        Assert.NotNull(this._persistedResult);
        Assert.Contains(this._persistedResult!.Comments!, c => c.OriginPassLens == ReviewPassLens.Security);
    }

    [Fact]
    public async Task SecurityLens_SkippedOnUnflaggedFile_EvenAtInScopeTier()
    {
        // The only configured pass is a security lens; on a non-security file it is out of scope, so the review
        // degrades to a single baseline pass even at an in-scope Medium tier.
        var lensModel = Guid.NewGuid();
        var lensRuntime = RuntimeForModel("security-model");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), lensModel, Arg.Any<CancellationToken>())
            .Returns(lensRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = FileForTier(FileComplexityTier.Medium); // Program.cs — not security-flagged
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses("gpt-5.3-codex", new ReviewPassSpec(lensModel, ReviewPassLens.Security)),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Single(this._observedModelIds);
        Assert.Equal(new string?[] { null }, this._observedLenses.ToArray());
        Assert.DoesNotContain(this._persistedResult!.Comments!, c => c.OriginPassLens is not null);
    }

    [Fact]
    public async Task OrdinaryPass_StaysMediumHighGated_SkippedOnLowFlaggedFile()
    {
        // An ordinary (lens-less) pass never runs on a Low tier, even on a security-flagged file — only the security
        // lens is decoupled from the tier gate — so this Low file runs baseline only.
        var ordinaryModel = Guid.NewGuid();
        var ordinaryRuntime = RuntimeForModel("ordinary-model");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), ordinaryModel, Arg.Any<CancellationToken>())
            .Returns(ordinaryRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = SecurityFileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses("gpt-5.3-codex", new ReviewPassSpec(ordinaryModel)),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Single(this._observedModelIds);
        Assert.Equal(new string?[] { null }, this._observedLenses.ToArray());
    }

    [Fact]
    public async Task MixedList_UnflaggedInScopeFile_RunsOrdinaryPass_SkipsSecurityLens()
    {
        // On a non-flagged Medium file: the ordinary pass runs, the security lens is out of scope and does not run.
        var ordinaryModel = Guid.NewGuid();
        var lensModel = Guid.NewGuid();
        var ordinaryRuntime = RuntimeForModel("ordinary-model");
        var lensRuntime = RuntimeForModel("security-model");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), ordinaryModel, Arg.Any<CancellationToken>())
            .Returns(ordinaryRuntime);
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), lensModel, Arg.Any<CancellationToken>())
            .Returns(lensRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses(
                "gpt-5.3-codex",
                new ReviewPassSpec(ordinaryModel),
                new ReviewPassSpec(lensModel, ReviewPassLens.Security)),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline + ordinary; the security lens is filtered out on a non-flagged file.
        Assert.Equal(new string?[] { null, null }, this._observedLenses.ToArray());
        Assert.Equal(new[] { "gpt-5.3-codex", "ordinary-model" }, this._observedModelIds.ToArray());
    }

    [Fact]
    public async Task MixedList_FlaggedLowFile_RunsSecurityLens_SkipsOrdinary()
    {
        // On a security-flagged Low file: the ordinary pass is tier-gated out, the security lens runs. The lens entry
        // is at list position 2 (ordinal 1) so it is pass #3 — the tier-skipped ordinary entry still consumes pass #2.
        var ordinaryModel = Guid.NewGuid();
        var lensModel = Guid.NewGuid();
        var ordinaryRuntime = RuntimeForModel("ordinary-model");
        var lensRuntime = RuntimeForModel("security-model");
        var resolver = Substitute.For<IAiRuntimeResolver>();
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), ordinaryModel, Arg.Any<CancellationToken>())
            .Returns(ordinaryRuntime);
        resolver.ResolveChatRuntimeForModelAsync(Arg.Any<Guid>(), lensModel, Arg.Any<CancellationToken>())
            .Returns(lensRuntime);

        var reviewer = this.CreateReviewer(resolver);
        var file = SecurityFileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        await reviewer.ReviewAsync(
            job, pr, file, 1, 1,
            ProductionContextWithPasses(
                "gpt-5.3-codex",
                new ReviewPassSpec(ordinaryModel),
                new ReviewPassSpec(lensModel, ReviewPassLens.Security)),
            null, Substitute.For<IChatClient>(), CancellationToken.None);

        // Baseline + the security lens; the ordinary pass is filtered out on a Low tier.
        Assert.Equal(new[] { null, ReviewPassLens.Security }, this._observedLenses.ToArray());
        Assert.Equal(new[] { "gpt-5.3-codex", "security-model" }, this._observedModelIds.ToArray());

        // The lens finding is pass #3: the tier-skipped ordinary entry (ordinal 0 -> pass #2) still consumed its index.
        Assert.NotNull(this._persistedResult);
        var lensComment = this._persistedResult!.Comments!.Single(c => c.OriginPassLens == ReviewPassLens.Security);
        Assert.Equal(3, lensComment.OriginPassIndex);
    }

    [Fact]
    public async Task Eval_LensArm_RunsSecurityLensOnFlaggedFile()
    {
        // Eval-harness path (MultiPassUnionPassCount set) with a Lens-mode diversity carrying a security arm: on a
        // security-flagged file the resample pass runs under the security lens (ActiveLens=security), any tier.
        var reviewer = this.CreateReviewer();
        var file = SecurityFileForTier(FileComplexityTier.Low);
        var (job, pr) = Fixture(file);

        var context = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 2,
            MultiPassDiversity = new MultiPassDiversity(
                MultiPassDiversityMode.Lens,
                Arms: [new MultiPassArm("security", Lens: ReviewPassLens.Security)]),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(new[] { null, ReviewPassLens.Security }, this._observedLenses.ToArray());
    }

    [Fact]
    public async Task Eval_LensArm_SkippedOnUnflaggedFile()
    {
        // The lens arm is scoped to security-flagged files; on a non-flagged file it is out of scope even at an
        // in-scope tier, so the eval run degrades to a single baseline pass.
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        var context = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 2,
            MultiPassDiversity = new MultiPassDiversity(
                MultiPassDiversityMode.Lens,
                Arms: [new MultiPassArm("security", Lens: ReviewPassLens.Security)]),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, context, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Single(this._observedModelIds);
        Assert.Equal(new string?[] { null }, this._observedLenses.ToArray());
    }

    [Fact]
    public async Task CrossModel_RoutesResamplePassesToArmModels_BaselineKeepsTierModel()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        var baseContext = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 3,
            ModelId = "gpt-5.3-codex",
            MultiPassDiversity = new MultiPassDiversity(
                MultiPassDiversityMode.CrossModel,
                Arms:
                [
                    new MultiPassArm("gpt-5.4", "gpt-5.4"),
                    new MultiPassArm("mini", "gpt-5.4-mini"),
                ]),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, baseContext, null, Substitute.For<IChatClient>(), CancellationToken.None);

        // The baseline pass stays on the file's tier model; the resample passes span the declared arm models.
        Assert.Equal(TierThenGpt54ThenGpt54Mini, this._observedModelIds.ToArray());
    }

    [Fact]
    public async Task CrossModel_CyclesArmsWhenFewerThanResamplePasses()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.High);
        var (job, pr) = Fixture(file);

        var baseContext = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 3,
            ModelId = "gpt-5.4",
            // One arm, two resample passes — the arm model is reused for both.
            MultiPassDiversity = new MultiPassDiversity(
                MultiPassDiversityMode.CrossModel,
                Arms: [new MultiPassArm("codex", "gpt-5.3-codex")]),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, baseContext, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(Gpt54ThenCodexTwice, this._observedModelIds.ToArray());
    }

    [Fact]
    public async Task CrossModel_WithoutArms_FallsBackToDefaultModel()
    {
        var reviewer = this.CreateReviewer();
        var file = FileForTier(FileComplexityTier.Medium);
        var (job, pr) = Fixture(file);

        var baseContext = new ReviewSystemContext(null, [], null)
        {
            DefaultReviewChatClient = Substitute.For<IChatClient>(),
            EnableMultiPassUnion = true,
            MultiPassUnionPassCount = 3,
            ModelId = "gpt-5.3-codex",
            // Cross-model with no arms degrades to the diversity default model on the resample passes.
            MultiPassDiversity = new MultiPassDiversity(MultiPassDiversityMode.CrossModel, "gpt-5.4", Arms: null),
        };

        await reviewer.ReviewAsync(job, pr, file, 1, 1, baseContext, null, Substitute.For<IChatClient>(), CancellationToken.None);

        Assert.Equal(CodexThenGpt54Twice, this._observedModelIds.ToArray());
    }

    // Records every log entry with its level, rendered message and exception.
    private sealed class CapturingLogger : ILogger<FileByFileReviewOrchestrator>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (this.Entries)
            {
                this.Entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
