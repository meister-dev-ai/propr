// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.TestSupport;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewContextBuilderTests
{
    private readonly IReviewJobExecutionStore jobs = Substitute.For<IReviewJobExecutionStore>();
    private readonly IScmProviderRegistry providers = Substitute.For<IScmProviderRegistry>();
    private readonly IClientScmConnectionRepository connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IReviewContextToolsFactory tools = Substitute.For<IReviewContextToolsFactory>();
    private readonly IRepositoryInstructionFetcher instructions = Substitute.For<IRepositoryInstructionFetcher>();
    private readonly IRepositoryInstructionEvaluator evaluator = Substitute.For<IRepositoryInstructionEvaluator>();
    private readonly IRepositoryExclusionFetcher exclusions = Substitute.For<IRepositoryExclusionFetcher>();
    private readonly IPromptOverrideService prompts = Substitute.For<IPromptOverrideService>();
    private readonly IReviewRepositoryWorkspace workspace = Substitute.For<IReviewRepositoryWorkspace>();
    private readonly IProtocolRecorder protocols = Substitute.For<IProtocolRecorder>();
    private readonly ITenantReasoningCapturePolicyProvider capturePolicies = Substitute.For<ITenantReasoningCapturePolicyProvider>();
    private readonly IFindingTypeVocabularyProvider vocabularies = Substitute.For<IFindingTypeVocabularyProvider>();
    private readonly List<(LogLevel Level, string Message)> log = [];
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);

    private readonly ReviewChatRuntime runtime = new(
        Substitute.For<IChatClient>(), new AgentReviewRuntimeCapabilities(false, false, false, false), "logical", Guid.NewGuid());

    public ReviewContextBuilderTests()
    {
        this.instructions.FetchAsync(default!, default!, default!, default!, default, default).ReturnsForAnyArgs([]);
        this.prompts.GetOverrideAsync(default, default, default!, default).ReturnsForAnyArgs((string?)null);
        this.exclusions.FetchAsync(default!, default!, default!, default!, default, default).ReturnsForAnyArgs(ReviewExclusionRules.Default);
    }

    [Fact]
    public async Task AResumedJobWithoutChangedFilesNeedsNoFileReview()
    {
        var resumed = new ReviewJobReuseState(false, null, false, this.job, null, null);

        var (context, carriedForward) = await this.Builder().BuildAsync(
            this.job, PullRequest(), resumed, this.runtime, this.Prepared(), ClientReviewSettings.Default, CancellationToken.None);

        Assert.Null(context);
        Assert.Empty(carriedForward);
        this.tools.DidNotReceiveWithAnyArgs().Create(default!);
    }

    // Resume runs before carry-forward and both claim paths in one case-insensitive set. A file that the resumed job
    // reviewed at this revision keeps that result, and the result of the baseline for the same file in other casing
    // is not written beside it.
    [Fact]
    public async Task AResumedResultWinsOverTheBaselineResultForTheSameFileInOtherCasing()
    {
        var resumeJob = WithCompletedResult(new ReviewJob(Guid.NewGuid(), this.job.ClientId, "https://dev.azure.com/org", "proj", "repo", 7, 3), "src/A.cs");
        var baselineJob = WithCompletedResult(new ReviewJob(Guid.NewGuid(), this.job.ClientId, "https://dev.azure.com/org", "proj", "repo", 7, 2), "src/a.cs");
        baselineJob.SetReviewRevision(new ReviewRevision("baseline-head", "base-sha", null, null, null));
        this.workspace.GetPathsChangedSinceAsync("baseline-head", Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.Ordinal));
        var state = new ReviewJobReuseState(true, baselineJob, false, resumeJob, null, null);

        var (_, carriedForward) = await this.Builder().BuildAsync(
            this.job, PullRequest("src/A.cs"), state, this.runtime, this.Prepared(), ClientReviewSettings.Default, CancellationToken.None);

        Assert.Empty(carriedForward);
        await this.jobs.Received(1).AddFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>());
        await this.jobs.Received(1).AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/A.cs" && !row.IsCarriedForward), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedWorkspacePreparationFailsTheReview()
    {
        var failed = new ReviewRepositoryWorkspacePreparationResult(null, new ReviewWorkspaceFailure("clone", "git_failed", "remote hung up", false, false));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => this.Builder().BuildAsync(
            this.job, PullRequest("src/a.cs"), NewIteration(), this.runtime, failed, ClientReviewSettings.Default, CancellationToken.None));

        Assert.Contains("'clone' (git_failed): remote hung up", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildsTheContextFromTheSettingsTheRuntimeAndTheRepository()
    {
        var settings = ClientReviewSettings.Default with
        {
            Behaviour = ClientReviewSettings.Default.Behaviour with { CustomSystemMessage = "Be brief.", IncludeLinkedItemsInContext = true },
        };
        this.exclusions.FetchAsync(default!, default!, default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("down"));
        this.prompts.GetOverrideAsync(this.job.ClientId, null, "SystemPrompt", Arg.Any<CancellationToken>()).Returns("Custom prompt.");
        this.connections.GetByClientIdAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down"));
        var prepared = this.Prepared();

        var (context, carriedForward) = await this.Builder().BuildAsync(
            this.job, PullRequest("src/a.cs"), NewIteration(), this.runtime, prepared, settings, CancellationToken.None);

        Assert.NotNull(context);
        Assert.Empty(carriedForward);
        Assert.Equal("Be brief.", context.ClientSystemMessage);
        Assert.True(context.IncludeLinkedItemsInContext);
        Assert.Same(this.runtime.ChatClient, context.DefaultReviewChatClient);
        Assert.Equal("logical", context.LogicalModelName);
        Assert.Equal(this.runtime.ConfiguredModelId, context.ConfiguredModelId);
        Assert.Same(this.workspace, context.ReviewWorkspace);
        Assert.Same(ReviewExclusionRules.Default, context.ExclusionRules);
        Assert.Null(context.SourceConnectionId);
        var promptOverride = Assert.Single(context.PromptOverrides);
        Assert.Equal("SystemPrompt", promptOverride.Key);
        Assert.Equal("Custom prompt.", promptOverride.Value);
        await this.evaluator.DidNotReceiveWithAnyArgs().EvaluateRelevanceAsync(default!, default!, default);
        this.tools.Received(1).Create(Arg.Is<ReviewContextToolsRequest>(request => request.Workspace == this.workspace && request.TargetBranch == "main"));
    }

    [Fact]
    public async Task APullRequestWithoutChangedFilesAndWithoutEarlierResultsIsStillReviewed()
    {
        var (context, carriedForward) = await this.BuildAsync(PullRequest(), NewIteration());

        Assert.NotNull(context);
        Assert.Empty(carriedForward);
    }

    [Fact]
    public async Task AnEmptyDeltaAgainstACompleteBaselineCarriesTheResultsForwardWithoutAFileReview()
    {
        var state = new ReviewJobReuseState(true, this.Baseline("src/a.cs"), true, null, null, null);

        var (context, carriedForward) = await this.BuildAsync(PullRequest(), state);

        Assert.Null(context);
        Assert.Equal(["src/a.cs"], carriedForward);
    }

    // The delta against a complete baseline already holds only the changed files, so the workspace is not asked for a
    // second comparison.
    [Fact]
    public async Task ACompleteBaselineCarriesForwardTheFilesOutsideTheDelta()
    {
        var state = new ReviewJobReuseState(true, this.Baseline("src/changed.cs", "src/same.cs"), true, null, null, null);

        var (context, carriedForward) = await this.BuildAsync(PullRequest("src/changed.cs"), state);

        Assert.NotNull(context);
        Assert.Equal(["src/same.cs"], carriedForward);
        await this.workspace.DidNotReceiveWithAnyArgs().GetPathsChangedSinceAsync(default!, default);
    }

    [Fact]
    public async Task APartialBaselineCarriesForwardOnlyTheFilesThatDidNotChangeSince()
    {
        this.workspace.GetPathsChangedSinceAsync("baseline-head", Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "src/changed.cs" });
        var state = new ReviewJobReuseState(true, this.Baseline("src/changed.cs", "src/same.cs"), false, null, null, null);

        var (context, carriedForward) = await this.BuildAsync(PullRequest("src/changed.cs", "src/same.cs"), state);

        Assert.NotNull(context);
        Assert.Equal(["src/same.cs"], carriedForward);
    }

    [Fact]
    public async Task APartialBaselineWithoutARecordedHeadCarriesNothingForward()
    {
        var baseline = this.Baseline("src/same.cs");
        baseline.SetReviewRevision(null);
        this.workspace.GetPathsChangedSinceAsync(default!, default).ReturnsForAnyArgs(new HashSet<string>());
        var state = new ReviewJobReuseState(true, baseline, false, null, null, null);

        var (_, carriedForward) = await this.BuildAsync(PullRequest("src/same.cs"), state);

        Assert.Empty(carriedForward);
        await this.workspace.DidNotReceiveWithAnyArgs().GetPathsChangedSinceAsync(default!, default);
    }

    [Fact]
    public async Task AFileThatAnExclusionRuleMatchesNowIsNotCarriedForwardFromAPartialBaseline()
    {
        var rules = ReviewExclusionRules.FromPatterns(["generated/**"]);
        this.exclusions.FetchAsync("https://dev.azure.com/org", "proj", "repo", "main", this.job.ClientId, Arg.Any<CancellationToken>()).Returns(rules);
        this.workspace.GetPathsChangedSinceAsync("baseline-head", Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        var state = new ReviewJobReuseState(true, this.Baseline("generated/a.cs", "src/a.cs"), false, null, null, null);

        var (context, carriedForward) = await this.BuildAsync(PullRequest("generated/a.cs", "src/a.cs"), state);

        Assert.Equal(["src/a.cs"], carriedForward);
        Assert.Same(rules, context!.ExclusionRules);
    }

    [Fact]
    public async Task TheContextCarriesTheSettingsOfTheClientAndTheLimitsOfTheTenant()
    {
        ReviewPassSpec[] passes = [new(Guid.NewGuid(), "security")];
        var settings = ClientReviewSettings.Default with
        {
            Behaviour = ClientReviewSettings.Default.Behaviour with
            {
                OutputLanguage = "de",
                EnableMultiPassUnion = true,
                IncludeLinkedItemsInContext = false,
                ReviewPasses = passes,
                BaselineReasoningLevel = "high",
            },
            Limits = new TenantReviewLimits(1_000, 2_000),
        };
        var vocabulary = new FindingTypeVocabulary(
            FindingTypeTaxonomy.Version, [new FindingCustomTypeDefinition(Guid.NewGuid(), "house-rule", "House rule", "Breaks a house rule.")]);
        this.vocabularies.GetVocabularyAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(vocabulary);

        var (context, _) = await this.BuildAsync(PullRequest("src/a.cs"), NewIteration(), settings);

        Assert.NotNull(context);
        Assert.Equal("de", context.OutputLanguage);
        Assert.True(context.EnableMultiPassUnion);
        Assert.False(context.IncludeLinkedItemsInContext);
        Assert.Same(passes, context.ReviewPasses);
        Assert.Equal("high", context.BaselineReasoningLevel);
        Assert.Equal(1_000, context.MaxFileSizeBytes);
        Assert.Equal(2_000, context.MaxStructuralParseBytes);
        Assert.Equal("house-rule", Assert.Single(context.FindingTypeVocabulary.CustomTypes).Slug);
    }

    [Fact]
    public async Task TheContextCarriesTheModelTheGroupingAndTheSourceOfTheJob()
    {
        var connectionId = Guid.NewGuid();
        this.job.SetAiConfig(connectionId, "review-model", 0.25f);
        this.job.SetFileReviewGrouping(new FileReviewGroupingSettings(true, 12_345));
        this.providers.GetSourceIdentityPolicy(this.job.Provider).Returns(ReviewSourcePolicies.Get(this.job.Provider));

        var (context, _) = await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        Assert.NotNull(context);
        Assert.Equal(connectionId, context.RuntimeConnectionId);
        Assert.Equal("review-model", context.ModelId);
        Assert.Equal("review-model", context.DefaultReviewModelId);
        Assert.Equal(0.25f, context.Temperature);
        Assert.True(context.GroupFileReviews);
        Assert.Equal(12_345, context.GroupFileReviewMaxInputTokens);
        Assert.Equal(this.runtime.Capabilities, context.RuntimeCapabilities);
        Assert.Same(this.protocols, context.ProtocolRecorder);
        Assert.Equal("AzureDevOps:https://dev.azure.com", context.ProviderScope);
    }

    [Theory]
    [InlineData(ReasoningCapturePolicy.InstallationDefault, null)]
    [InlineData(ReasoningCapturePolicy.Enabled, true)]
    [InlineData(ReasoningCapturePolicy.Disabled, false)]
    public async Task TheTenantOfTheClientDecidesWhetherReasoningIsCaptured(ReasoningCapturePolicy policy, bool? expected)
    {
        this.capturePolicies.GetForClientAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(policy);

        var (context, _) = await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        Assert.Equal(expected, context!.CaptureReasoning);
    }

    [Fact]
    public async Task TheContextNamesTheActiveConnectionOfTheHostOfTheJob()
    {
        var active = this.Connection("https://dev.azure.com/org", true);
        this.connections.GetByClientIdAsync(this.job.ClientId, Arg.Any<CancellationToken>())
            .Returns([this.Connection("https://dev.azure.com/org", false), this.Connection("https://git.example.com", true), active]);

        var (context, _) = await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        Assert.Equal(active.Id, context!.SourceConnectionId);
    }

    [Fact]
    public async Task ACancelledConnectionLookupCancelsTheReview()
    {
        using var cancellation = new CancellationTokenSource();
        this.connections.GetByClientIdAsync(default, default).ReturnsForAnyArgs<IReadOnlyList<ClientScmConnectionDto>>(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this.Builder().BuildAsync(
            this.job, PullRequest("src/a.cs"), NewIteration(), this.runtime, this.Prepared(), ClientReviewSettings.Default, cancellation.Token));
    }

    [Fact]
    public async Task OnlyTheInstructionsRelevantForTheChangedFilesReachTheReview()
    {
        var relevant = new RepositoryInstruction("sql.md", "SQL rules", "For SQL files", "Use parameters.");
        RepositoryInstruction[] fetched = [relevant, new("css.md", "CSS rules", "For CSS files", "Use tokens.")];
        this.instructions.FetchAsync("https://dev.azure.com/org", "proj", "repo", "main", this.job.ClientId, Arg.Any<CancellationToken>()).Returns(fetched);
        this.evaluator.EvaluateRelevanceAsync(
                fetched, Arg.Is<IReadOnlyList<string>>(paths => paths.SequenceEqual(new[] { "db/a.sql", "db/b.sql" })), Arg.Any<CancellationToken>())
            .Returns([relevant]);

        var (context, _) = await this.BuildAsync(PullRequest("db/a.sql", "db/b.sql"), NewIteration());

        Assert.Same(relevant, Assert.Single(context!.RepositoryInstructions));
    }

    [Fact]
    public async Task TheReviewToolsWorkOnThePreparedWorkspaceWithinTheLimitsOfTheTenant()
    {
        var lease = new ReviewRepositoryWorkspaceLease(
            this.job.Id, "ws-1", "/mirror", "/head", "head", "base", "merge-base", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "ready");
        this.workspace.Lease.Returns(lease);
        var created = Substitute.For<IReviewContextTools>();
        ReviewContextToolsRequest? request = null;
        this.tools.Create(Arg.Do<ReviewContextToolsRequest>(value => request = value)).Returns(created);

        var (context, _) = await this.BuildAsync(
            PullRequest("src/a.cs"), NewIteration(), ClientReviewSettings.Default with { Limits = new TenantReviewLimits(1_000, 2_000) });

        Assert.Same(created, context!.ReviewTools);
        Assert.NotNull(request);
        Assert.Equal(this.job.CodeReviewReference, request.CodeReview);
        Assert.Equal("feature", request.SourceBranch);
        Assert.Equal("main", request.TargetBranch);
        Assert.Equal(3, request.IterationId);
        Assert.Equal(this.job.ClientId, request.ClientId);
        Assert.Equal("https://dev.azure.com/org", request.ProviderScopePath);
        Assert.Equal(["src/a.cs"], request.ChangedPathSnapshots!.Select(snapshot => snapshot.Path));
        Assert.Equal(1_000, request.MaxFileSizeBytes);
        Assert.Same(lease, request.WorkspaceLease);
        Assert.Null(request.KnowledgeSourceIds);
    }

    [Fact]
    public async Task TheReviewToolsSearchOnlyTheKnowledgeSourcesSelectedForTheJob()
    {
        var sourceId = Guid.NewGuid();
        this.job.SetProCursorSourceScope(ProCursorSourceScopeMode.SelectedSources, [sourceId]);

        await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        this.tools.Received(1).Create(Arg.Is<ReviewContextToolsRequest>(request => request.KnowledgeSourceIds!.Single() == sourceId));
    }

    [Fact]
    public async Task AFailedLookupOfThePromptOverridesLeavesTheGlobalPrompts()
    {
        this.prompts.GetOverrideAsync(this.job.ClientId, null, "SystemPrompt", Arg.Any<CancellationToken>()).Returns("Custom prompt.");
        this.prompts.GetOverrideAsync(this.job.ClientId, null, "PerFileContextPrompt", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("db down"));

        var (context, _) = await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        Assert.Empty(context!.PromptOverrides);
    }

    // The review continues without the exclusion rules, the connection and the prompt overrides it could not read. The
    // warnings are the only trace of that, so each one carries the id that leads to the job or the client.
    [Fact]
    public async Task EachLookupTheReviewContinuesWithoutLeavesAWarning()
    {
        this.exclusions.FetchAsync(default!, default!, default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("rules down"));
        this.connections.GetByClientIdAsync(default, default).ThrowsAsyncForAnyArgs(new TimeoutException("db down"));
        this.prompts.GetOverrideAsync(default, default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("prompts down"));

        await this.BuildAsync(PullRequest("src/a.cs"), NewIteration());

        var warnings = this.log.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Single(
            warnings, message => message.Contains("exclusion rules", StringComparison.Ordinal) && message.Contains($"{this.job.Id}", StringComparison.Ordinal));
        Assert.Single(
            warnings,
            message => message.Contains(nameof(TimeoutException), StringComparison.Ordinal) && message.Contains($"{this.job.Id}", StringComparison.Ordinal));
        Assert.Single(
            warnings,
            message => message.Contains("prompt overrides", StringComparison.Ordinal) && message.Contains($"{this.job.ClientId}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinkedItemsAreLeftOutWhenTheClientDidNotOptIn()
    {
        var pr = PullRequest("src/a.cs");

        var attached = await this.Builder().AttachLinkedItemsAsync(
            this.job, pr, new ReviewSystemContext(null, [], null) { IncludeLinkedItemsInContext = false }, CancellationToken.None);

        Assert.Same(pr, attached);
        this.providers.DidNotReceiveWithAnyArgs().GetLinkedItemProvider(default);
    }

    [Fact]
    public async Task AFailedLinkedItemDiscoveryLeavesThePullRequestUnchanged()
    {
        this.providers.GetLinkedItemProvider(Arg.Any<ScmProvider>()).Throws(new NotSupportedException());
        var pr = PullRequest("src/a.cs");

        var attached = await this.Builder().AttachLinkedItemsAsync(
            this.job, pr, new ReviewSystemContext(null, [], null) { IncludeLinkedItemsInContext = true }, CancellationToken.None);

        Assert.Same(pr, attached);
        Assert.Contains($"{this.job.Id}", Assert.Single(this.log).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscoveredLinkedItemsAreAttachedWithinTheConfiguredBounds()
    {
        var longDescription = new string('d', 200);
        var linkedItems = Substitute.For<ILinkedItemProvider>();
        linkedItems.DiscoverLinkedItemsAsync(this.job.ClientId, Arg.Any<PullRequest>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new LinkedItem("1", "Issue", "First", longDescription, null, []),
                new LinkedItem("1", "Issue", "First again", null, null, []),
                new LinkedItem("2", "Issue", "Second", "Short.", null, []),
                new LinkedItem("3", "Issue", "Third", null, null, []),
            ]);
        this.providers.GetLinkedItemProvider(this.job.Provider).Returns(linkedItems);
        var pr = PullRequest("src/a.cs");
        var options = new AiReviewOptions { MaxLinkedItemsInContext = 2, MaxLinkedItemDescriptionChars = 128 };

        var attached = await this.Builder(options).AttachLinkedItemsAsync(
            this.job, pr, new ReviewSystemContext(null, [], null) { IncludeLinkedItemsInContext = true }, CancellationToken.None);

        Assert.Null(pr.LinkedItems);
        Assert.NotNull(attached.LinkedItems);
        Assert.Equal(["First", "Second"], attached.LinkedItems.Select(item => item.Title));
        Assert.Equal(new string('d', 128) + "…", attached.LinkedItems[0].Description);
        Assert.Equal("Short.", attached.LinkedItems[1].Description);

        // The log states how many items the review received, and never their titles or descriptions.
        var entry = Assert.Single(this.log);
        Assert.Contains("4 discovered, 2 injected, 1 dropped", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("First", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Short.", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADiscoveryWithoutItemsLeavesThePullRequestUnchanged()
    {
        var linkedItems = Substitute.For<ILinkedItemProvider>();
        linkedItems.DiscoverLinkedItemsAsync(default, default!, default).ReturnsForAnyArgs([]);
        this.providers.GetLinkedItemProvider(this.job.Provider).Returns(linkedItems);
        var pr = PullRequest("src/a.cs");

        var attached = await this.Builder().AttachLinkedItemsAsync(
            this.job, pr, new ReviewSystemContext(null, [], null) { IncludeLinkedItemsInContext = true }, CancellationToken.None);

        Assert.Same(pr, attached);
    }

    private static ReviewJob WithCompletedResult(ReviewJob job, string path)
    {
        var row = new ReviewFileResult(job.Id, path);
        row.MarkCompleted("done", [], ["pass-1"]);
        job.FileReviewResults.Add(row);
        return job;
    }

    private static ReviewJobReuseState NewIteration()
    {
        return new ReviewJobReuseState(true, null, false, null, null, null);
    }

    private static PullRequest PullRequest(params string[] paths)
    {
        return new PullRequest(
            "https://dev.azure.com/org", "proj", "repo", "repo", 7, 3, "Title", null, "feature", "main",
            paths.Select(path => new ChangedFile(path, ChangeType.Edit, "content", "@@ -1 +1 @@")).ToList());
    }

    private Task<(ReviewSystemContext? SystemContext, List<string> CarriedForwardPaths)> BuildAsync(
        PullRequest pr, ReviewJobReuseState state, ClientReviewSettings? settings = null)
    {
        return this.Builder().BuildAsync(this.job, pr, state, this.runtime, this.Prepared(), settings ?? ClientReviewSettings.Default, CancellationToken.None);
    }

    private ReviewJob Baseline(params string[] reviewedPaths)
    {
        var baseline = new ReviewJob(Guid.NewGuid(), this.job.ClientId, "https://dev.azure.com/org", "proj", "repo", 7, 2);
        baseline.SetReviewRevision(new ReviewRevision("baseline-head", "base-sha", null, null, null));
        foreach (var path in reviewedPaths)
        {
            WithCompletedResult(baseline, path);
        }

        return baseline;
    }

    private ClientScmConnectionDto Connection(string hostBaseUrl, bool isActive)
    {
        return new ClientScmConnectionDto(
            Guid.NewGuid(), this.job.ClientId, this.job.Provider, hostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "Connection", isActive,
            "verified", null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    }

    private ReviewRepositoryWorkspacePreparationResult Prepared()
    {
        return new ReviewRepositoryWorkspacePreparationResult(this.workspace, null);
    }

    private ReviewContextBuilder Builder(AiReviewOptions? options = null)
    {
        var reuse = new ReviewJobReuse(this.jobs, Substitute.For<IReviewPrScanWatermarkStore>(), NullLogger.Instance, this.providers);
        return new ReviewContextBuilder(
            this.jobs,
            reuse,
            this.providers,
            this.connections,
            this.protocols,
            this.tools,
            this.instructions,
            this.evaluator,
            this.exclusions,
            this.prompts,
            this.capturePolicies,
            this.vocabularies,
            Microsoft.Extensions.Options.Options.Create(options ?? new AiReviewOptions()),
            new RecordingLogger(this.log));
    }

    private sealed class RecordingLogger(List<(LogLevel Level, string Message)> entries) : ILogger<ReviewContextBuilder>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
