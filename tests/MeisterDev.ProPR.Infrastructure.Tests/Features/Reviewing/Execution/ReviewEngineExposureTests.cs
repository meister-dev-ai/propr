// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.ProRV.Abstractions;
using MeisterDev.ProPR.TestSupport;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution;

public sealed class ReviewEngineExposureTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileReview_RecordsItsExposureWhenTheHostHasACollector(bool collectExposure)
    {
        var repository = Substitute.For<IJobRepository>();
        ReviewFileResult? completed = null;
        repository.When(value => value.UpdateFileResultAsync(Arg.Any<ReviewFileResult>(), Arg.Any<CancellationToken>()))
            .Do(call => completed = call.ArgAt<ReviewFileResult>(0));
        var collector = Substitute.For<ICodeInsightReviewExposureCollector>();
        using var engine = ReviewEngine.Compose(
            Services(repository) with
            {
                ExposureCollector = collectExposure ? collector : null,
                ProviderRegistry = collectExposure ? LocalScmPolicies.Registry : null,
            });
        var model = Substitute.For<IChatClient>();
        model.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(
                new ChatResponse(
                    new ChatMessage(
                        ChatRole.Assistant,
                        """{"summary":"No findings.","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""")));
        var file = new ChangedFile("src/Example.cs", ChangeType.Edit, "class Example {}", "@@ -1 +1 @@\n+class Example {}", false);
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "project", "repository", 32, 1);
        var pr = new PullRequest(
            "https://dev.azure.com/org", "project", "repository", "repository", 32, 1,
            "Review", null, "feature/example", "main", [file]);
        var context = new ReviewSystemContext(null, [], null) { ModelId = "review-model" };

        await engine.FileReviewer.ReviewAsync(job, pr, file, 1, 1, context, null, model, CancellationToken.None);

        Assert.NotNull(completed);
        Assert.True(completed.IsComplete);
        Assert.Empty(completed.Comments!);
        await collector.Received(collectExposure ? 1 : 0).RecordAsync(
            Arg.Is<CodeInsightPullRequestKey>(key =>
                key.ClientId == job.ClientId && key.RepositoryId == job.RepositoryId && key.PullRequestId == job.PullRequestId),
            job.Id, file.Path, Arg.Any<string>(), "review-model", Arg.Is<string?>(value => value == null), "AzureDevOps:https://dev.azure.com",
            "completed-file-baseline", Arg.Any<DateTimeOffset>(), CancellationToken.None);
    }

    [Fact]
    public void ACollectorWithoutTheSourceControlProviders_IsRefused()
    {
        var services = Services(Substitute.For<IJobRepository>()) with { ExposureCollector = Substitute.For<ICodeInsightReviewExposureCollector>() };

        var error = Assert.Throws<ArgumentNullException>(() => ReviewEngine.Compose(services));

        Assert.Equal("providerRegistry", error.ParamName);
    }

    private static ReviewEngineServices Services(IJobRepository repository) => new()
    {
        Options = Microsoft.Extensions.Options.Options.Create(new AiReviewOptions()),
        LoggerFactory = NullLoggerFactory.Instance,
        ProtocolRecorder = Substitute.For<IProtocolRecorder>(),
        FileResults = repository,
        ModelRuntimes = TestFileReviewers.NoModelRuntimes(),
        ThreadMemory = TestFileReviewers.NoThreadMemory(),
        KnowledgePrefilter = Substitute.For<IProRVPrefilter>(),
        StructuralAnalyzer = TestFileReviewers.NoStructuralAnalysis(),
    };
}
