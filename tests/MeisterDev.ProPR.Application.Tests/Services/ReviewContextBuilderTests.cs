// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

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
using Microsoft.Extensions.AI;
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
            Substitute.For<IProtocolRecorder>(),
            this.tools,
            this.instructions,
            this.evaluator,
            this.exclusions,
            this.prompts,
            Substitute.For<ITenantReasoningCapturePolicyProvider>(),
            Substitute.For<IFindingTypeVocabularyProvider>(),
            Microsoft.Extensions.Options.Options.Create(options ?? new AiReviewOptions()),
            NullLogger<ReviewContextBuilder>.Instance);
    }
}
