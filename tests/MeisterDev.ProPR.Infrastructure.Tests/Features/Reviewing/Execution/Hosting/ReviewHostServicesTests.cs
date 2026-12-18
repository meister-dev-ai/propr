// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.ReviewCore;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Hosting;

/// <summary>The services of the server and the runner pass to the review engine what the review asks of them.</summary>
public sealed class ReviewHostServicesTests
{
    private static readonly ReviewJob Job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "project", "repository", 32, 1);

    [Fact]
    public async Task TheServerObserver_RecordsTheTokensOfATriageForTheClient()
    {
        var usage = Substitute.For<IModelUsageRecorder>();
        var runtime = Substitute.For<IResolvedAiChatRuntime>();
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}"));
        var clientId = Guid.NewGuid();

        await new ServerReviewObserver(null, null, usage).ModelAnsweredAsync(clientId, runtime, response, CancellationToken.None);

        await usage.Received(1).RecordAsync(clientId, runtime, response, CancellationToken.None);
    }

    [Fact]
    public async Task TheServerObserver_RecordsWhichModelReviewedAFileOfThePullRequest()
    {
        var collector = Substitute.For<ICodeInsightReviewExposureCollector>();

        await new ServerReviewObserver(collector, MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry, null)
            .FileReviewedAsync(Job, "src/Example.cs", "review-model", "reviewer", CancellationToken.None);

        await collector.Received(1).RecordAsync(
            new CodeInsightPullRequestKey(Job.ClientId, "repository", 32), Job.Id, "src/Example.cs", "1", "review-model", "reviewer",
            "AzureDevOps:https://dev.azure.com", "completed-file-baseline", Arg.Any<DateTimeOffset>(), CancellationToken.None);
    }

    [Fact]
    public async Task TheServerObserverWithoutStatistics_RecordsNothing()
    {
        var observer = new ServerReviewObserver(null, null, null);

        await observer.FileReviewedAsync(Job, "src/Example.cs", "review-model", null, CancellationToken.None);
        await observer.ModelAnsweredAsync(Job.ClientId, Substitute.For<IResolvedAiChatRuntime>(), null, CancellationToken.None);
    }

    [Fact]
    public async Task TheThreadMemory_ChecksTheFindingsOfTheClientOfTheReview()
    {
        var memory = Substitute.For<IThreadMemoryService>();
        var draft = new ReviewResult("Draft.", []);
        var checkedResult = new ReviewResult("Checked.", []);
        var context = new ReviewSystemContext(null, [], null);
        var protocolId = Guid.NewGuid();
        memory.RetrieveAndReconsiderAsync(Job.ClientId, Job, "src/Example.cs", "@@ -1 +1 @@", draft, protocolId, CancellationToken.None, 0.2f, context)
            .Returns(checkedResult);

        var result = await new ThreadMemoryReconsideration(memory).ReconsiderAsync(
            Job, "src/Example.cs", "@@ -1 +1 @@", draft, protocolId, 0.2f, context, CancellationToken.None);

        Assert.Same(checkedResult, result);
    }

    [Fact]
    public void TheBudgetOfTheClient_ReportsTheSoftCapThatStoppedTheReviewWithItsAmounts()
    {
        var limit = new BudgetScopeSpendingLimit(BudgetWithAReachedSoftCap());

        Assert.True(limit.IsReached);
        Assert.Equal(new ReviewSpending(1m, 5m), limit.Spending);
    }

    // The review asks before each file. A cap that the review never found reached before a file left no file out, so the
    // result does not report the review as stopped at it.
    [Fact]
    public void TheBudgetOfTheClient_ReportsNoSoftCapThatTheReviewDidNotStopAt()
    {
        var limit = new BudgetScopeSpendingLimit(BudgetWithAReachedSoftCap());

        Assert.Null(limit.Spending);
    }

    private static IBudgetScopeAccessor BudgetWithAReachedSoftCap()
    {
        var budget = Substitute.For<IBudgetScopeAccessor>();
        budget.Current.Returns(
            new BudgetScope(
                new BudgetCaps(null, null, null, null, 1m, null),
                new ReviewSpendBaseline(ReviewScopeSpend.None, ReviewScopeSpend.None, new ReviewScopeSpend(5m, false), ReviewScopeSpend.None)));
        return budget;
    }

    [Fact]
    public void AReviewWithoutBudget_HasNoLimit()
    {
        var limit = new BudgetScopeSpendingLimit(Substitute.For<IBudgetScopeAccessor>());

        Assert.False(limit.IsReached);
        Assert.Null(limit.Spending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSignalOfAnotherHost_ReportsTheLimitWithoutAmounts(bool reached)
    {
        var limit = new SignalSpendingLimit(() => reached);

        Assert.Equal(reached, limit.IsReached);
        Assert.Equal(reached ? new ReviewSpending(null, null) : null, limit.Spending);
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(false, 1)]
    public async Task TheNumberOfFilesAtOnce_FollowsTheLicense(bool licensed, int expected)
    {
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(PremiumCapabilityKey.ParallelReviewExecution, Arg.Any<CancellationToken>()).Returns(licensed);

        var concurrency = await ReviewHostServices.LicensedFileConcurrency(licensing, 6)(CancellationToken.None);

        Assert.Equal(expected, concurrency);
    }

    [Fact]
    public void AGatewayWithoutProCursor_GivesNoKnowledgeSource()
    {
        var gateway = Substitute.For<IProCursorGateway>();
        gateway.IsConfigured.Returns(false);

        Assert.Null(ProCursorReviewKnowledge.For(gateway));
    }

    [Fact]
    public async Task AConfiguredGateway_AnswersTheQuestionsOfTheReview()
    {
        var gateway = Substitute.For<IProCursorGateway>();
        gateway.IsConfigured.Returns(true);
        var request = new ProCursorKnowledgeQueryRequest(Guid.NewGuid(), "Where is the total computed?", null, null);
        var answer = new ProCursorKnowledgeAnswerDto("complete", [], null);
        gateway.AskKnowledgeAsync(request, CancellationToken.None).Returns(answer);

        var source = ProCursorReviewKnowledge.For(gateway);

        Assert.Same(answer, await source!.AskKnowledgeAsync(request, CancellationToken.None));
    }

    [Fact]
    public void APlatformWithoutLinkedItems_GivesNoLinkedItemProvider()
    {
        var registry = Substitute.For<IScmProviderRegistry>();
        registry.GetLinkedItemProvider(ScmProvider.Forgejo).Throws(new InvalidOperationException("No provider."));

        Assert.Null(ReviewHostServices.LinkedItems(registry, ScmProvider.Forgejo, NullLogger.Instance));
    }

    [Fact]
    public void APlatformWithLinkedItems_GivesItsProvider()
    {
        var registry = Substitute.For<IScmProviderRegistry>();
        var provider = Substitute.For<ILinkedItemProvider>();
        registry.GetLinkedItemProvider(ScmProvider.AzureDevOps).Returns(provider);

        Assert.Same(provider, ReviewHostServices.LinkedItems(registry, ScmProvider.AzureDevOps, NullLogger.Instance));
    }
}
