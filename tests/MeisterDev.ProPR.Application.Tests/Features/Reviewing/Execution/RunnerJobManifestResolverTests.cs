// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Runner.Contracts;
using MeisterDev.ProPR.CodeInsights.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Execution;

public sealed class RunnerJobManifestResolverTests
{
    [Fact]
    public async Task ManifestCapturesClientVocabularyOnce()
    {
        var vocabulary = Substitute.For<IFindingTypeVocabularyProvider>();
        var id = Guid.NewGuid();
        vocabulary.GetVocabularyAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new FindingTypeVocabulary(1, [new(id, "tenant-boundary", "Tenant boundary", "Definition")]));
        var job = JobWithRevision();
        var manifest = (await this.CreateResolver(findingVocabulary: vocabulary).ResolveAsync(RequestFor(job))).Manifest!;
        Assert.Equal(id, Assert.Single(manifest.Prompts.FindingTypeVocabulary!.CustomTypes).Id);
        await vocabulary.Received(1).GetVocabularyAsync(job.ClientId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheManifest_CarriesResolvedLowEffortSupport(bool supported)
    {
        var runtime = Runtime("reviewer-default");
        runtime.SupportsLowReasoningEffort.Returns(supported);
        this._runtimes.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(runtime);

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        Assert.Equal(supported, resolution.Manifest!.DefaultModel.SupportsLowReasoningEffort);
    }

    // A runner sends a model only the levels it accepts, and a call without a level gets the model's default level, so
    // the binding carries both. The flag for the level none keeps a runner that reads no list on its former behaviour.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheManifest_CarriesTheLevelsAndTheDefaultLevelOfTheModel(bool defaultsToNone)
    {
        var runtime = Runtime("reviewer-default");
        var model = runtime.Model with { DefaultReasoningLevel = defaultsToNone ? "none" : null, ReasoningLevels = ["none", "low", "high"] };
        runtime.Model.Returns(model);
        this._runtimes.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(runtime);

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        Assert.Equal(defaultsToNone, resolution.Manifest!.DefaultModel.SupportsReasoningEffortNone);
        Assert.Equal(model.DefaultReasoningLevel, resolution.Manifest.DefaultModel.DefaultReasoningLevel);
        Assert.Equal(["none", "low", "high"], resolution.Manifest.DefaultModel.ReasoningLevels);
    }

    // A runner reviews every file on the default model. Its binding carries the level of the logical model, and the
    // level of the review purpose's assignment travels beside it, because the evidence judge takes the level of the
    // logical model and not the level of the review purpose. An empty level reads as no level on every runner.
    [Theory]
    [InlineData(null, null, "", null)]
    [InlineData(null, "high", "high", null)]
    [InlineData("xhigh", "high", "high", "xhigh")]
    public async Task TheManifest_CarriesTheLevelsOfTheLogicalModelAndOfThePurposeApart(
        string? purposeLevel,
        string? logicalModelLevel,
        string expectedLogicalModelLevel,
        string? expectedPurposeLevel)
    {
        var runtime = Runtime("reviewer-default");
        runtime.PurposeReasoningLevel.Returns(purposeLevel);
        runtime.LogicalModelReasoningLevel.Returns(logicalModelLevel);
        this._runtimes.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>()).Returns(runtime);

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        Assert.Equal(expectedLogicalModelLevel, resolution.Manifest!.DefaultModel.ReasoningEffort);
        Assert.Equal(expectedPurposeLevel, resolution.Manifest.DefaultModel.PurposeReasoningLevel);
    }

    // The executor keeps one binding per logical model, so a pass level in the binding would reach every pass on that
    // logical model. The pass's own level travels on the pass, and every binding carries the level of the logical model.
    [Fact]
    public async Task APassLevel_TravelsOnThePass_AndTheBindingCarriesTheLevelOfTheLogicalModel()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "reviewer-medium"),
                new ReviewPassSpec(Guid.NewGuid(), Lens: "security", ReasoningLevel: "high", LogicalModelName: "reviewer-medium"),
            ]
        });

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Equal(["medium", "medium"], manifest.Passes.Select(pass => pass.Model.ReasoningEffort));
        Assert.Equal([null, "high"], manifest.Passes.Select(pass => pass.ReasoningLevel));
    }

    private readonly IClientRegistry _clients = new ClientRegistryBuilder().Build();
    private readonly IRepositoryExclusionFetcher _exclusions = Substitute.For<IRepositoryExclusionFetcher>();
    private readonly IRepositoryInstructionFetcher _instructions = Substitute.For<IRepositoryInstructionFetcher>();
    private readonly IRepositoryInstructionEvaluator _relevance = Substitute.For<IRepositoryInstructionEvaluator>();
    private readonly IAiRuntimeResolver _runtimes = Substitute.For<IAiRuntimeResolver>();
    private readonly ILogicalModelResolver _logicalModels = Substitute.For<ILogicalModelResolver>();

    public RunnerJobManifestResolverTests()
    {
        this._runtimes.ResolveChatRuntimeAsync(Arg.Any<Guid>(), Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns(_ => Runtime("reviewer-default"));
        this._logicalModels.ResolveChatRuntimeAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<IProtocolRecorder?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(ci => new ResolvedLogicalModelChatRuntime(
                Runtime(ci.ArgAt<string>(1)),
                ci.ArgAt<string>(1),
                LogicalModelLayer.TenantCatalog,
                "medium"));

        this._clients.ReviewSettings().WithBehaviour(behaviour =>
            behaviour with { ReviewPasses = [new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "reviewer-medium")] });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { BaselineReasoningLevel = null });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { OutputLanguage = "en" });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { CustomSystemMessage = null });
        this._exclusions.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(ReviewExclusionRules.Empty);
        this._instructions.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RepositoryInstruction>>(_ => []);
    }

    // The control plane resolves a name to a connection; the manifest carries only what is safe to send.
    private static IResolvedAiChatRuntime Runtime(string logicalModelName)
    {
        var model = new AiConfiguredModelDto(
            Guid.NewGuid(),
            "gpt-5-mini",
            "Reviewer",
            [AiOperationKind.Chat],
            [ProviderDeclaredProtocolModes.Auto],
            TokenizerName: "o200k_base",
            MaxInputTokens: 200_000,
            MaxContextTokens: 400_000,
            SupportsToolUse: true,
            SupportsStructuredOutput: true);

        var connection = Substitute.For<IResolvedAiChatRuntime>();
        connection.Connection.Returns(
            new AiConnectionDto(
                Guid.NewGuid(),
                null,
                "Primary",
                "meisterdev/openAi",
                "https://api.invalid",
                "meisterdev/openAi:ApiKey",
                AiDiscoveryMode.ManualOnly,
                true,
                [model],
                [],
                new AiVerificationResultDto(AiVerificationStatus.NeverVerified),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow));
        connection.Model.Returns(model);
        connection.LogicalModelName.Returns(logicalModelName);
        return connection;
    }

    private static ReviewJob JobWithRevision()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 42, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "rev", "base...head"));
        return job;
    }

    private static RunnerJobManifestRequest RequestFor(ReviewJob job)
    {
        return new RunnerJobManifestRequest(
            job,
            new ReviewJobLease(job.Id, "host-a", 3, DateTimeOffset.UtcNow.AddMinutes(2)),
            "main",
            ["src/a.cs"],
            $"/runner/workspace/{job.Id:D}",
            1_073_741_824);
    }

    private RunnerJobManifestResolver CreateResolver(
        IBudgetCapsProvider? caps = null,
        IReviewSpendAccumulator? spend = null,
        IScmProviderRegistry? providerRegistry = null,
        AiReviewOptions? reviewOptions = null,
        ILicensingCapabilityService? licensing = null,
        IReviewJobExecutionStore? executionStore = null,
        ITenantReasoningCapturePolicyProvider? reasoningCapturePolicies = null,
        IClientScmConnectionRepository? scmConnections = null,
        IReviewFileResultStore? resultStore = null, IFindingTypeVocabularyProvider? findingVocabulary = null,
        IReviewTimeLimitReader? timeLimits = null)
    {
        return new RunnerJobManifestResolver(
            this._clients,
            this._exclusions,
            this._instructions,
            this._relevance,
            NullLogger<RunnerJobManifestResolver>.Instance,
            providerRegistry ?? LocalScmPolicies.Registry,
            this._runtimes,
            this._logicalModels,
            budgetCapsProvider: caps,
            spendAccumulator: spend,
            reviewOptions: reviewOptions,
            licensing: licensing,
            executionStore: executionStore,
            reasoningCapturePolicies: reasoningCapturePolicies,
            scmConnections: scmConnections,
            resultStore: resultStore, findingTypeVocabularyProvider: findingVocabulary,
            timeLimits: timeLimits);
    }

    [Fact]
    public async Task RetainedDispatchDescribesTheActualOrdinalScopeLensAndShadowAssignment()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new(Guid.NewGuid(), LogicalModelName: "reviewer-medium", Lens: ReviewPassLens.Security),
                new(Guid.NewGuid(), LogicalModelName: "reviewer-wide", Scope: ReviewPassScope.PrWide, Shadow: true)
            ]
        });
        var store = Substitute.For<IReviewFileResultStore>();
        ModelReviewManifest? retained = null;
        store.RecordModelManifestAsync(job.Id, 1, Arg.Do<ModelReviewManifest>(value => retained = value), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await this.CreateResolver(resultStore: store).ResolveAsync(RequestFor(job));

        Assert.NotNull(result.Manifest);
        Assert.NotNull(retained);
        Assert.Collection(
            retained.AllowedModels,
            baseline =>
            {
                Assert.Equal(1, baseline.Ordinal);
                Assert.Equal(ReviewPassScope.PerFile, baseline.Scope);
                Assert.False(baseline.Shadow);
            },
            file =>
            {
                Assert.Equal(2, file.Ordinal);
                Assert.Equal(ReviewPassScope.PerFile, file.Scope);
                Assert.Equal(ReviewPassLens.Security, file.Lens);
            },
            wide =>
            {
                Assert.Equal(3, wide.Ordinal);
                Assert.Equal(ReviewPassScope.PrWide, wide.Scope);
                Assert.True(wide.Shadow);
            });
    }

    [Fact]
    public async Task OptionalSourceLookupFailureKeepsTheOrdinaryManifestAndUnknownSourceProof()
    {
        var job = JobWithRevision();
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetByClientIdAsync(job.ClientId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("private connection lookup failed"));
        var store = Substitute.For<IReviewFileResultStore>();

        var result = await this.CreateResolver(scmConnections: connections, resultStore: store).ResolveAsync(RequestFor(job));

        Assert.NotNull(result.Manifest);
        Assert.Equal("head-sha", result.Manifest.Target.HeadSha);
        Assert.Null(result.Manifest.Target.SourceConnectionId);
        await store.Received(1).RecordModelManifestAsync(
            job.Id, 1,
            Arg.Is<ModelReviewManifest>(proof => proof.SourceConnectionId == null && proof.Files.Count == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OptionalSourceLookupPreservesCallerCancellation()
    {
        var job = JobWithRevision();
        using var cancellation = new CancellationTokenSource();
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetByClientIdAsync(job.ClientId, cancellation.Token).Returns<IReadOnlyList<ClientScmConnectionDto>>(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            this.CreateResolver(scmConnections: connections).ResolveAsync(RequestFor(job), cancellation.Token));
    }

    // A runner binds its own reasoning-capture switch, so a manifest that left the field out would let the
    // runner decide what a tenant's reasoning is allowed to leave behind.
    [Theory]
    [InlineData(ReasoningCapturePolicy.Disabled, false)]
    [InlineData(ReasoningCapturePolicy.Enabled, true)]
    public async Task TheManifest_CarriesTheTenantsReasoningCapturePolicy(
        ReasoningCapturePolicy policy,
        bool expected)
    {
        var job = JobWithRevision();
        var policies = Substitute.For<ITenantReasoningCapturePolicyProvider>();
        policies.GetForClientAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns(policy);

        var resolution = await this
            .CreateResolver(
                reviewOptions: new AiReviewOptions { CaptureReasoningInProtocol = !expected },
                reasoningCapturePolicies: policies)
            .ResolveAsync(RequestFor(job));

        Assert.Equal(expected, resolution.Manifest!.Behaviour!.CaptureReasoning);
    }

    // A tenant that states nothing leaves the installation switch in charge, and the manifest states that
    // resolved value so the runner's own switch does not decide it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheManifest_CarriesTheInstallationSwitchWhenTheTenantStatesNothing(bool installationSwitch)
    {
        var job = JobWithRevision();
        var policies = Substitute.For<ITenantReasoningCapturePolicyProvider>();
        policies.GetForClientAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(ReasoningCapturePolicy.InstallationDefault);

        var resolution = await this
            .CreateResolver(
                reviewOptions: new AiReviewOptions { CaptureReasoningInProtocol = installationSwitch },
                reasoningCapturePolicies: policies)
            .ResolveAsync(RequestFor(job));

        Assert.Equal(installationSwitch, resolution.Manifest!.Behaviour!.CaptureReasoning);
    }

    // The offline harness composes neither the policy provider nor the review options; the runner then keeps
    // the default it had before the field existed.
    [Fact]
    public async Task TheManifest_LeavesTheFieldUnsetWhenThisHostStatesNothing()
    {
        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        Assert.Null(resolution.Manifest!.Behaviour!.CaptureReasoning);
    }

    // The same stamp the in-process path writes at review start. Ingested spend is priced through the job's
    // connection and the overview reads the model off the job. A dispatched job that never passed through
    // review start had neither, so its cost stayed null however much it spent.
    [Fact]
    public async Task ResolvingAManifest_StampsTheJobsAiConfigLikeReviewStartWould()
    {
        var job = JobWithRevision();
        var executionStore = Substitute.For<IReviewJobExecutionStore>();

        var resolution = await this.CreateResolver(executionStore: executionStore).ResolveAsync(RequestFor(job));

        Assert.True(resolution.Succeeded);
        await executionStore.Received(1).UpdateAiConfigAsync(
            job.Id,
            Arg.Is<Guid?>(connectionId => connectionId != Guid.Empty),
            "gpt-5-mini",
            Arg.Any<CancellationToken>(),
            Arg.Any<float?>());
    }

    // The executor composes no PR-wide generator. A job whose pass list publishes from a pr_wide entry
    // must be refused at dispatch, not leased to a host that would review less than was asked without
    // reporting it.
    [Fact]
    public async Task APublishingPrWidePass_RefusesDispatchByName()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "reviewer-medium"),
                new ReviewPassSpec(Guid.NewGuid(), Scope: ReviewPassScope.PrWide, LogicalModelName: "reviewer-high"),
            ]
        });

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.False(resolution.Succeeded);
        Assert.Contains("pr_wide", resolution.Refusal!, StringComparison.Ordinal);
    }

    // A shadow entry publishes nothing, so skipping it remotely changes telemetry, not the review.
    // Refusing dispatch for it would strand jobs over a pass the client is still evaluating.
    [Fact]
    public async Task AShadowPrWidePass_StillDispatches()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses = [new ReviewPassSpec(Guid.NewGuid(), Scope: ReviewPassScope.PrWide, Shadow: true, LogicalModelName: "reviewer-high")]
        });

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.True(resolution.Succeeded);
    }

    // The license lives in this database; a runner has no way to read it. Carried resolved, so the
    // executor's planner applies the same clamp the in-process planner would.
    [Fact]
    public async Task TheManifest_CarriesWhetherParallelExecutionIsLicensed()
    {
        var job = JobWithRevision();
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(PremiumCapabilityKey.ParallelReviewExecution, Arg.Any<CancellationToken>()).Returns(false);

        var resolution = await this.CreateResolver(licensing: licensing).ResolveAsync(RequestFor(job));

        Assert.False(resolution.Manifest!.ParallelReviewExecutionLicensed);
    }

    [Fact]
    public async Task WithoutALicensingService_TheManifestReadsLicensed()
    {
        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        Assert.True(resolution.Manifest!.ParallelReviewExecutionLicensed);
    }

    // Linked items are discovered at dispatch because discovery is a credentialed provider call. The
    // manifest carries the same bounded, provider-neutral summaries the in-process prompt is built from.
    [Fact]
    public async Task TheManifest_CarriesTheLinkedItemsTheInProcessPathWouldAttach()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { IncludeLinkedItemsInContext = true });
        var registry = RegistryDiscovering(
            new LinkedItem(
                "AB#12", "User Story", "Add the widget", "So the widget exists.", "https://items.invalid/12",
                [new LinkedItemRef("Parent", "AB#4", null, "The epic")]),
            new LinkedItem("AB#13", "Bug", "Widget crashes", null, null, []));

        var resolution = await this.CreateResolver(providerRegistry: registry, reviewOptions: new AiReviewOptions())
            .ResolveAsync(this.RequestWithConversation(job));

        Assert.True(resolution.Succeeded);
        var items = resolution.Manifest!.LinkedItems;
        Assert.NotNull(items);
        Assert.Equal(["AB#12", "AB#13"], items!.Select(item => item.ProviderKey));
        var first = items[0];
        Assert.Equal("User Story", first.ItemType);
        Assert.Equal("So the widget exists.", first.Description);
        var link = Assert.Single(first.RelatedLinks);
        Assert.Equal("Parent", link.Kind);
        Assert.Equal("AB#4", link.TargetKey);
    }

    // The same ceiling the in-process path applies before the prompt is built, applied at the same kind of
    // moment: nothing oversized leaves the control plane just because the review runs elsewhere.
    [Fact]
    public async Task LinkedItems_AreBoundedBeforeTheyRideTheManifest()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { IncludeLinkedItemsInContext = true });
        var registry = RegistryDiscovering(
            new LinkedItem("AB#1", "Bug", "One", null, null, []),
            new LinkedItem("AB#2", "Bug", "Two", null, null, []));

        var resolution = await this.CreateResolver(
                providerRegistry: registry,
                reviewOptions: new AiReviewOptions { MaxLinkedItemsInContext = 1 })
            .ResolveAsync(this.RequestWithConversation(job));

        Assert.Equal(["AB#1"], resolution.Manifest!.LinkedItems!.Select(item => item.ProviderKey));
    }

    // A client that keeps linked items out of context must not even pay for discovery, and the manifest
    // carries the same nothing the in-process prompt would see.
    [Fact]
    public async Task LinkedItems_AreNotDiscoveredWhenTheClientKeepsThemOut()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { IncludeLinkedItemsInContext = false });
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();

        var resolution = await this.CreateResolver(providerRegistry: registry, reviewOptions: new AiReviewOptions())
            .ResolveAsync(this.RequestWithConversation(job));

        Assert.True(resolution.Succeeded);
        Assert.Null(resolution.Manifest!.LinkedItems);
        registry.DidNotReceive().GetLinkedItemProvider(Arg.Any<ScmProvider>());
    }

    // The in-process path reviews without linked items when discovery fails; refusing the dispatch here
    // would make the remote path stricter than the local one for the same failure.
    [Fact]
    public async Task AFailedDiscovery_CostsTheLinkedItemsAndNotTheDispatch()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { IncludeLinkedItemsInContext = true });
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.GetLinkedItemProvider(Arg.Any<ScmProvider>()).Throws(new InvalidOperationException("provider down"));

        var resolution = await this.CreateResolver(providerRegistry: registry, reviewOptions: new AiReviewOptions())
            .ResolveAsync(this.RequestWithConversation(job));

        Assert.True(resolution.Succeeded);
        Assert.Null(resolution.Manifest!.LinkedItems);
    }

    private RunnerJobManifestRequest RequestWithConversation(ReviewJob job)
    {
        var conversation = new PullRequest(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            "repo",
            job.PullRequestId,
            job.IterationId,
            "Add the widget",
            "AB#12",
            "feature/widget",
            "main",
            []);

        return RequestFor(job) with { Conversation = conversation };
    }

    private static IScmProviderRegistry RegistryDiscovering(params LinkedItem[] items)
    {
        var provider = Substitute.For<ILinkedItemProvider>();
        provider.DiscoverLinkedItemsAsync(Arg.Any<Guid>(), Arg.Any<PullRequest>(), Arg.Any<CancellationToken>())
            .Returns(items);
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.GetLinkedItemProvider(Arg.Any<ScmProvider>()).Returns(provider);
        return registry;
    }

    // The parity that matters: what the manifest says a review is configured with has to be what the
    // in-process path would read for the same job, or a review means one thing locally and another
    // remotely, and the difference only shows up where it is hardest to notice.
    [Fact]
    public async Task TheManifest_CarriesWhatTheInProcessPathWouldRead()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { OutputLanguage = "de" });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "reviewer-medium"),
                new ReviewPassSpec(Guid.NewGuid(), Lens: "security", LogicalModelName: "reviewer-high"),
            ]
        });
        this._exclusions.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(ReviewExclusionRules.FromPatterns(["**/*.min.js"]));

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.True(resolution.Succeeded);
        var manifest = resolution.Manifest!;

        // Each of these is read by the in-process path from the same accessor.
        var configured = await this._clients.GetReviewSettingsAsync(job.ClientId);
        Assert.Equal(configured.Behaviour.OutputLanguage, manifest.Prompts.Language);
        var configuredPasses = configured.Behaviour.ReviewPasses;
        Assert.Equal(configuredPasses.Count, manifest.Passes.Count);
        Assert.Equal(
            configuredPasses.Select(pass => pass.LogicalModelName),
            manifest.Passes.Select(pass => pass.Model.LogicalModelName));
        Assert.Equal(configuredPasses.Select(pass => pass.Lens), manifest.Passes.Select(pass => pass.Lens));
        Assert.Equal(["**/*.min.js"], manifest.Exclusions);
        Assert.Equal(["src/a.cs"], manifest.Target.ChangedPaths);
        Assert.Equal("head-sha", manifest.Target.HeadSha);
        Assert.Equal("base-sha", manifest.Target.BaseSha);
        Assert.Equal(3, manifest.LeaseGeneration);
        Assert.Equal(RunnerContractVersion.Current, manifest.ContractVersion);
    }

    // The pass ordinal is how a pass's trace is identified, so the order the client configured has to
    // survive into the manifest rather than being reconstructed on the far side.
    // The per-client decisions that change what a review does. A runner has no client record to read them
    // from, so a manifest that omits them lets every one fall to its default, and the review becomes a
    // different review with nothing to show it. The clearest case is the pass list, which does nothing
    // unless the union is on.
    [Fact]
    public async Task TheManifest_CarriesThePerClientDecisionsThatChangeWhatAReviewDoes()
    {
        var job = JobWithRevision();
        job.SetAiConfig(null, "gpt-5.6-luna", 0.25f);
        job.SetFileReviewGrouping(new FileReviewGroupingSettings(true, 12_000));
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { EnableMultiPassUnion = true });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { IncludeLinkedItemsInContext = false });

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        var behaviour = resolution.Manifest!.Behaviour;
        Assert.NotNull(behaviour);
        Assert.True(behaviour!.EnableMultiPassUnion);
        Assert.False(behaviour.IncludeLinkedItemsInContext);
        Assert.Equal(0.25f, behaviour.Temperature);
        Assert.True(behaviour.GroupFileReviews);
        Assert.Equal(12_000, behaviour.GroupFileReviewMaxInputTokens);
    }

    // Read from the client, not assumed: a client with everything off must produce a manifest that states it
    // rather than one that omits the section and lets the executor guess.
    [Fact]
    public async Task TheManifest_SaysSoWhenEveryDecisionIsOff()
    {
        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()));

        var behaviour = resolution.Manifest!.Behaviour;
        Assert.NotNull(behaviour);
        Assert.False(behaviour!.EnableMultiPassUnion);
        Assert.False(behaviour.GroupFileReviews);
        Assert.Null(behaviour.Temperature);
    }

    // A member added to the behaviour without a source in the resolver keeps its default on every manifest,
    // and the runner then reviews with its own value. With every source stated, each member has to differ
    // from the manifest of a client that states nothing.
    [Fact]
    public async Task TheManifest_FillsEveryBehaviourMember_WhenEverySourceIsStated()
    {
        var unstated = (await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()))).Manifest!.Behaviour!;

        var job = JobWithRevision();
        job.SetAiConfig(null, "gpt-5.6-luna", 0.25f);
        job.SetReviewPipelineProfile("pipeline-profile");
        job.SetFileReviewGrouping(new FileReviewGroupingSettings(true, 12_000));
        this._clients.ReviewSettings()
            .WithBehaviour(behaviour => behaviour with { EnableMultiPassUnion = true, IncludeLinkedItemsInContext = false })
            .WithLimits(new TenantReviewLimits(262_144, 131_072));
        var policies = Substitute.For<ITenantReasoningCapturePolicyProvider>();
        policies.GetForClientAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns(ReasoningCapturePolicy.Enabled);

        var stated = (await this
                .CreateResolver(reviewOptions: new AiReviewOptions(), reasoningCapturePolicies: policies)
                .ResolveAsync(RequestFor(job)))
            .Manifest!.Behaviour!;

        var unchanged = typeof(RunnerReviewBehaviour).GetProperties()
            .Where(property => Equals(property.GetValue(unstated), property.GetValue(stated)))
            .Select(property => property.Name);
        Assert.Empty(unchanged);
    }

    [Fact]
    public async Task ThePassOrdinals_FollowTheConfiguredOrder()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "first"),
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "second"),
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "third"),
            ]
        });

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Equal([1, 2, 3], manifest.Passes.Select(pass => pass.Ordinal));
        Assert.Equal(["first", "second", "third"], manifest.Passes.Select(pass => pass.Model.LogicalModelName));
    }

    // Resolving once is the point. A configuration change made while the review runs must not reach into a
    // review already under way, which is as true in-process as it is for a runner.
    [Fact]
    public async Task AConfigurationChangeAfterDispatch_DoesNotReachTheRunningJob()
    {
        var job = JobWithRevision();
        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { OutputLanguage = "fr" });
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { ReviewPasses = [] });

        Assert.Equal("en", manifest.Prompts.Language);
        Assert.Single(manifest.Passes);
    }

    [Fact]
    public async Task AJobWithNoPinnedRevision_IsRefusedRatherThanDispatched()
    {
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 42, 1);

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.False(resolution.Succeeded);
        Assert.Null(resolution.Manifest);
        Assert.Contains("head and base commit", resolution.Refusal!, StringComparison.Ordinal);
    }

    // An executor cannot tell a value that failed to resolve from one deliberately left empty, so a partial
    // manifest would have it review under configuration that was never chosen.
    [Fact]
    public async Task AFailureAnywhereInResolution_RefusesTheLeaseInsteadOfSendingAPartialManifest()
    {
        var job = JobWithRevision();
        this._exclusions.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns<ReviewExclusionRules>(_ => throw new InvalidOperationException("provider unreachable"));

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.False(resolution.Succeeded);
        Assert.Null(resolution.Manifest);
        Assert.Contains("provider unreachable", resolution.Refusal!, StringComparison.Ordinal);
    }

    // A pass that still binds a concrete model cannot run remotely: resolving that binding is what keeps
    // the provider key on the control plane, and a name is the only thing safe to send.
    [Fact]
    public async Task APassBindingAConcreteModel_RefusesTheLease()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with { ReviewPasses = [new ReviewPassSpec(Guid.NewGuid())] });

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.False(resolution.Succeeded);
        Assert.Contains("logical model", resolution.Refusal!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BudgetHeadroom_IsTheTightestHardCapLessWhatIsAlreadySpent()
    {
        var job = JobWithRevision();
        var caps = Substitute.For<IBudgetCapsProvider>();
        caps.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new BudgetCaps(null, 100m, null, 20m, null, null));
        var spend = Substitute.For<IReviewSpendAccumulator>();
        spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewSpendBaseline(
                    new ReviewScopeSpend(30m, false),
                    new ReviewScopeSpend(5m, false),
                    ReviewScopeSpend.None, ReviewScopeSpend.None));

        var manifest = (await this.CreateResolver(caps, spend).ResolveAsync(RequestFor(job))).Manifest!;

        // Monthly leaves 70; the pull request leaves 15. The tighter one is what the executor may spend.
        Assert.Equal(15m, manifest.BudgetHeadroomUsd);
    }

    [Fact]
    public async Task BudgetHeadroom_TakesTheTenantCapWhenItIsTheTighterOne()
    {
        var job = JobWithRevision();
        var caps = Substitute.For<IBudgetCapsProvider>();
        caps.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>())
            .Returns(new BudgetCaps(null, 100m, null, null, null, null, null, 5_000m));
        var spend = Substitute.For<IReviewSpendAccumulator>();
        spend.GetBaselineAsync(Arg.Any<ReviewSpendSubject>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new ReviewSpendBaseline(
                    new ReviewScopeSpend(30m, false),
                    ReviewScopeSpend.None,
                    ReviewScopeSpend.None,
                    new ReviewScopeSpend(4_995m, false)));

        var manifest = (await this.CreateResolver(caps, spend).ResolveAsync(RequestFor(job))).Manifest!;

        // The client month leaves 70; the tenant month leaves 5.
        Assert.Equal(5m, manifest.BudgetHeadroomUsd);
    }

    [Fact]
    public async Task Behaviour_CarriesTheTenantPerFileLimits_OntoTheManifest()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithLimits(new TenantReviewLimits(262_144, 131_072));

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Equal(262_144, manifest.Behaviour!.MaxFileSizeBytes);
        Assert.Equal(131_072, manifest.Behaviour.MaxStructuralParseBytes);
        Assert.Equal(RunnerContractVersion.Current, manifest.ContractVersion);
    }

    // Dispatch registers the proxy tools with the per-file limit it read. A limit changed after that read must not
    // reach the manifest, or the runner and its tools would apply different limits to the same job.
    [Fact]
    public async Task Behaviour_TakesThePerFileLimitsFromTheSettingsThatDispatchRead()
    {
        var job = JobWithRevision();
        var dispatched = this._clients.ReviewSettings().Settings with { Limits = new TenantReviewLimits(262_144, 131_072) };
        this._clients.ReviewSettings().WithLimits(new TenantReviewLimits(1_024, 512));

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job) with { Settings = dispatched })).Manifest!;

        Assert.Equal(262_144, manifest.Behaviour!.MaxFileSizeBytes);
        Assert.Equal(131_072, manifest.Behaviour.MaxStructuralParseBytes);
        await this._clients.DidNotReceive().GetReviewSettingsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // A runner has no database to read the tenant's maximum review duration from, so the manifest carries it,
    // with the time left that the store measured for this execution.
    [Fact]
    public async Task TheManifest_CarriesTheTenantsMaximumReviewDurationAndTheTimeLeft()
    {
        var job = JobWithRevision();
        var timeLimits = Substitute.For<IReviewTimeLimitReader>();
        timeLimits.ReadAsync(job.Id, Arg.Any<CancellationToken>())
            .Returns(new ReviewTimeLimitReading(1800, TimeSpan.FromSeconds(1750)));

        var manifest = (await this.CreateResolver(timeLimits: timeLimits).ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Equal(new RunnerReviewTimeLimit(1800, 1750), manifest.TimeLimit);
    }

    [Fact]
    public async Task TheManifest_CarriesNoTimeLimit_WhenTheTenantSetsNone()
    {
        var job = JobWithRevision();
        var timeLimits = Substitute.For<IReviewTimeLimitReader>();
        timeLimits.ReadAsync(job.Id, Arg.Any<CancellationToken>()).Returns((ReviewTimeLimitReading?)null);

        var manifest = (await this.CreateResolver(timeLimits: timeLimits).ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Null(manifest.TimeLimit);
    }

    [Fact]
    public async Task Behaviour_LeavesThePerFileLimitsUnstated_WhenTheTenantStatesNone()
    {
        var job = JobWithRevision();
        // Stated explicitly: left unconfigured the substitute answers null and the test would exercise only
        // the resolver's fallback, never a limits object whose two fields are both unset.
        this._clients.ReviewSettings().WithLimits(TenantReviewLimits.None);

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Null(manifest.Behaviour!.MaxFileSizeBytes);
        Assert.Null(manifest.Behaviour.MaxStructuralParseBytes);
    }

    [Fact]
    public async Task Behaviour_LeavesThePerFileLimitsUnstated_WhenTheRegistryAnswersNothing()
    {
        var job = JobWithRevision();
        this._clients.GetReviewSettingsAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns((ClientReviewSettings?)null);

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Null(manifest.Behaviour!.MaxFileSizeBytes);
        Assert.Null(manifest.Behaviour.MaxStructuralParseBytes);
    }

    [Fact]
    public async Task NoConfiguredHardCap_MeansNoHeadroomToReport()
    {
        var job = JobWithRevision();
        var caps = Substitute.For<IBudgetCapsProvider>();
        caps.GetCapsAsync(job.ClientId, Arg.Any<CancellationToken>()).Returns(BudgetCaps.None);

        var manifest = (await this.CreateResolver(caps, Substitute.For<IReviewSpendAccumulator>())
            .ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Null(manifest.BudgetHeadroomUsd);
    }

    [Fact]
    public async Task RepositoryInstructions_AreNarrowedToTheOnesRelevantToTheChangedPaths()
    {
        var job = JobWithRevision();
        var all = new List<RepositoryInstruction>
        {
            new("a.md", "A", "always", "body a"),
            new("b.md", "B", "sometimes", "body b"),
        };
        this._instructions.FetchAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RepositoryInstruction>>(_ => all);
        this._relevance.EvaluateRelevanceAsync(
                Arg.Any<IReadOnlyList<RepositoryInstruction>>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RepositoryInstruction>>(_ => [all[1]]);

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Single(manifest.RepositoryInstructions);
        Assert.Equal("b.md", manifest.RepositoryInstructions[0].FileName);
        Assert.Equal("body b", manifest.RepositoryInstructions[0].Body);
    }

    // The relay routes by name and nothing else. A client whose review purpose points straight at a
    // connection has no name to send, and dispatching anyway would hand the runner a manifest whose first
    // model call cannot be served.
    [Fact]
    public async Task AClientWithoutANamedDefaultModel_IsRefusedRatherThanDispatched()
    {
        var job = JobWithRevision();
        var unnamed = Runtime("ignored");
        unnamed.LogicalModelName.Returns((string?)null);
        this._runtimes.ResolveChatRuntimeAsync(job.ClientId, Arg.Any<AiPurpose>(), Arg.Any<CancellationToken>())
            .Returns(unnamed);

        var resolution = await this.CreateResolver().ResolveAsync(RequestFor(job));

        Assert.False(resolution.Succeeded);
        Assert.Contains("logical model", resolution.Refusal, StringComparison.OrdinalIgnoreCase);
    }

    // A shadow pass runs for comparison and never publishes. Dropping the flag on the way out would make a
    // runner post findings from a pass the client is still evaluating.
    [Fact]
    public async Task AShadowPass_TravelsAsAShadowPass()
    {
        var job = JobWithRevision();
        this._clients.ReviewSettings().WithBehaviour(behaviour => behaviour with
        {
            ReviewPasses =
            [
                new ReviewPassSpec(Guid.NewGuid(), LogicalModelName: "live"),
                new ReviewPassSpec(Guid.NewGuid(), Shadow: true, LogicalModelName: "candidate"),
            ]
        });

        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(job))).Manifest!;

        Assert.Equal([false, true], manifest.Passes.Select(pass => pass.Shadow));
    }

    // The executor budgets its context against these before it makes a call, and cannot ask the control
    // plane what it is about to call: the manifest is the only description it gets.
    [Fact]
    public async Task EachModel_TravelsWithWhatTheExecutorNeedsToCountTokensAgainstIt()
    {
        var manifest = (await this.CreateResolver().ResolveAsync(RequestFor(JobWithRevision()))).Manifest!;

        Assert.Equal("reviewer-default", manifest.DefaultModel.LogicalModelName);
        Assert.Equal("gpt-5-mini", manifest.DefaultModel.RemoteModelId);
        Assert.Equal("o200k_base", manifest.DefaultModel.TokenizerName);
        Assert.Equal(400_000, manifest.DefaultModel.MaxContextTokens);
        Assert.Equal("meisterdev/openAi", manifest.DefaultModel.ProviderKind);

        var pass = Assert.Single(manifest.Passes);
        Assert.Equal("reviewer-medium", pass.Model.LogicalModelName);
        Assert.Equal("medium", pass.Model.ReasoningEffort);
    }

    // The reviewer reads the conversation to avoid raising again what has already been answered, and it
    // cannot fetch it: reading a review's threads needs a credential the executor does not hold.
    [Fact]
    public async Task TheConversationAlreadyOnTheReview_TravelsWithTheManifest()
    {
        var job = JobWithRevision();
        var request = RequestFor(job) with
        {
            Description = "Adds the widget.",
            ExistingThreads =
            [
                new PrCommentThread("t1", "src/a.cs", 12, [new PrThreadComment("Reviewer", "Is this bounded?")], "active"),
            ],
        };

        var manifest = (await this.CreateResolver().ResolveAsync(request)).Manifest!;

        Assert.Equal("Adds the widget.", manifest.Target.Description);
        var thread = Assert.Single(manifest.Target.ExistingThreads);
        Assert.Equal("src/a.cs", thread.FilePath);
        Assert.Equal(12, thread.LineNumber);
        Assert.Equal("active", thread.Status);
        Assert.Equal("Is this bounded?", Assert.Single(thread.Comments).Content);
    }
}
