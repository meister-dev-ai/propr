// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;
using MeisterDev.ProPR.ProRV.Abstractions;
using MeisterDev.ProPR.Runner.Execution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MeisterDev.ProPR.Runner.Tests.Composition;

/// <summary>
///     The server and a runner review the same pull request with the same settings, and both ask the model the same questions.
///     A difference in the requests is a difference in the review.
/// </summary>
public sealed class ServerAndRunnerRequestsTests
{
    private const int JudgeTokenLimit = 6000;
    private const int JudgeRetryTokenLimit = 12000;
    private const string HybridFilter = "hybrid-v1";

    private static readonly Guid Client = Guid.Parse("c1c1c1c1-0000-4000-8000-000000000001");

    private static readonly ReviewPassSpec SecondFilePass = new(Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001"));
    private static readonly ReviewPassSpec PullRequestWidePass = new(Guid.Parse("a1a1a1a1-0000-4000-8000-000000000002"), Scope: ReviewPassScope.PrWide);

    [Fact]
    public async Task TheSamePullRequest_LeadsToTheSameModelRequests()
    {
        var server = await ReviewOnTheServerAsync(SecondFilePass);
        var runner = await ReviewOnARunnerAsync(SecondFilePass);

        Assert.Equal(
            [
                "comment relevance", "contradiction check", "duplicate judge", "evidence judge", "file review", "root causes", "synthesis", "triage",
            ],
            server.Stages);
        Assert.Equal(server.Requests, runner.Requests);
    }

    [Fact]
    public async Task APullRequestWidePass_RunsOnlyOnTheServer()
    {
        var server = await ReviewOnTheServerAsync(PullRequestWidePass);
        var runner = await ReviewOnARunnerAsync(PullRequestWidePass);

        Assert.Equal(["pull-request-wide investigation", "pull-request-wide plan", "pull-request-wide synthesis"], server.Stages.Except(runner.Stages));
    }

    [Fact]
    public async Task TheConfiguredTokenLimitOfTheEvidenceJudge_ReachesTheModel()
    {
        var server = await ReviewOnTheServerAsync();

        var judgments = server.Requests.Where(request => request.Contains("\"stage\": \"evidence judge\"", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(judgments);
        Assert.All(judgments, request => Assert.Contains($"\"maxOutputTokens\": {JudgeTokenLimit}", request, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheConfiguredRetryLimitOfTheEvidenceJudge_ReachesTheModel()
    {
        var model = new RecordingReviewModel { CutsTheFirstJudgment = true };

        await ReviewOnTheServerAsync(model, [], HybridFilter, null);

        Assert.Contains(
            model.Requests,
            request => request.Contains("\"stage\": \"evidence judge\"", StringComparison.Ordinal) &&
                       request.Contains($"\"maxOutputTokens\": {JudgeRetryTokenLimit}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pass-through-v1")]
    [InlineData("heuristic-v1")]
    [InlineData(HybridFilter)]
    public async Task TheSelectedCommentRelevanceFilter_ChecksTheFindingsOfEachFile(string? filter)
    {
        var recorder = Substitute.For<IProtocolRecorder>();

        await ReviewOnTheServerAsync(new RecordingReviewModel(), [], filter, recorder);

        var filters = recorder.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IProtocolRecorder.RecordCommentRelevanceEventAsync))
            .Select(call => JsonDocument.Parse((string)call.GetArguments()[2]!).RootElement.GetProperty("implementationId").GetString());
        Assert.Equal(filter is null ? [] : [filter, filter], filters);
    }

    private static Task<RecordingReviewModel> ReviewOnTheServerAsync(params ReviewPassSpec[] passes) =>
        ReviewOnTheServerAsync(new RecordingReviewModel(), passes, HybridFilter, null);

    private static async Task<RecordingReviewModel> ReviewOnTheServerAsync(
        RecordingReviewModel model, ReviewPassSpec[] passes, string? relevanceFilter, IProtocolRecorder? recorder)
    {
        await using var services = CreateServices(model, relevanceFilter, recorder);
        await using var scope = services.CreateAsyncScope();
        var job = await AddJobAsync(scope.ServiceProvider);

        await scope.ServiceProvider.GetRequiredService<IFileByFileReviewOrchestrator>()
            .ReviewAsync(job, PullRequest(), Context(scope.ServiceProvider, model, passes), CancellationToken.None, model);

        return model;
    }

    private static async Task<RecordingReviewModel> ReviewOnARunnerAsync(params ReviewPassSpec[] passes)
    {
        var model = new RecordingReviewModel();
        await using var services = CreateServices(model, HybridFilter, null);
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var job = await AddJobAsync(provider);

        using var engine = ReviewEngine.Compose(
            RunnerReviewEngine.Services(
                provider.GetRequiredService<IOptions<AiReviewOptions>>(),
                provider.GetRequiredService<IProtocolRecorder>(),
                provider.GetRequiredService<IJobRepository>(),
                model,
                provider.GetRequiredService<IAiRuntimeResolver>(),
                provider.GetRequiredService<ILogicalModelResolver>(),
                provider.GetRequiredService<IThreadMemoryService>(),
                provider.GetRequiredService<IProRVPrefilter>(),
                provider.GetRequiredService<IStructuralCodeAnalyzer>(),
                Substitute.For<ILicensingCapabilityService>(),
                () => false,
                provider.GetRequiredService<ILoggerFactory>()));
        await engine.ReviewAsync(job, PullRequest(), Context(provider, model, passes), CancellationToken.None);

        return model;
    }

    /// <summary>The services of a server without a database. Both reviews take their model and their storage from them.</summary>
    private static ServiceProvider CreateServices(IChatClient model, string? relevanceFilter, IProtocolRecorder? recorder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MEISTER_JWT_SECRET"] = "runner-composition-test-secret-32!",
                    ["AI_EVIDENCE_JUDGE_MAX_OUTPUT_TOKENS"] = $"{JudgeTokenLimit}",
                    ["AI_EVIDENCE_JUDGE_RETRY_MAX_OUTPUT_TOKENS"] = $"{JudgeRetryTokenLimit}",
                })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration, includeAdapters: false);
        services.AddReviewingModule(configuration, selectedCommentRelevanceFilterId: relevanceFilter);

        services.AddSingleton<IScmProviderRegistry, NoOpScmProviderRegistry>();
        services.AddSingleton<IAiRuntimeResolver>(new OneModelForEveryPurpose(model));
        services.AddSingleton(Substitute.For<ILogicalModelResolver>());
        services.AddSingleton(MemoryWithoutThreads());
        if (recorder is not null)
        {
            services.AddSingleton(recorder);
        }

        return services.BuildServiceProvider();
    }

    private static IThreadMemoryService MemoryWithoutThreads()
    {
        var memory = Substitute.For<IThreadMemoryService>();
        memory.RetrieveAndReconsiderAsync(
                Arg.Any<Guid>(), Arg.Any<ReviewJob>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ReviewResult>(), Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(), Arg.Any<float?>(), Arg.Any<ReviewSystemContext?>())
            .Returns(call => call.Arg<ReviewResult>());
        return memory;
    }

    private static async Task<ReviewJob> AddJobAsync(IServiceProvider services)
    {
        var job = new ReviewJob(Guid.Parse("d1d1d1d1-0000-4000-8000-000000000001"), Client, "https://dev.azure.com/testorg", "project", "repository", 7, 1);
        await services.GetRequiredService<IJobRepository>().AddAsync(job);
        return job;
    }

    private static PullRequest PullRequest() => new(
        "https://dev.azure.com/testorg", "project", "repository", "shop", 7, 1, "Show the total of an order", "The order page shows the total.",
        "feature/total", "main", [Changed("src/Order.cs", "Order"), Changed("src/Basket.cs", "Basket")]);

    private static ChangedFile Changed(string path, string type)
    {
        var lines = Source(type);
        var added = string.Join('\n', lines.Select(line => "+" + line));
        return new ChangedFile(path, ChangeType.Add, string.Join('\n', lines), $"@@ -0,0 +1,{lines.Length} @@\n{added}", false);
    }

    private static string[] Source(string type) =>
    [
        $"public sealed class {type}",
        "{",
        "    // The password of the customer plays no part here.",
        "    public decimal Total(decimal sum, decimal discount) { var total = sum; return total; }",
        "}",
    ];

    private static ReviewSystemContext Context(IServiceProvider services, IChatClient model, ReviewPassSpec[] passes)
    {
        var tools = Substitute.For<IReviewContextTools>();
        tools.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => string.Join('\n', Source(Path.GetFileNameWithoutExtension(call.ArgAt<string>(0)))));
        return new ReviewSystemContext(null, [], tools)
        {
            ModelId = "review-model",
            DefaultReviewChatClient = model,
            DefaultReviewModelId = "review-model",
            TierChatClient = model,
            EnableMultiPassUnion = passes.Length > 0,
            ReviewPasses = passes,
            ProtocolRecorder = services.GetRequiredService<IProtocolRecorder>(),
        };
    }

    /// <summary>Resolves every purpose to the same client, with a model id that names the purpose.</summary>
    private sealed class OneModelForEveryPurpose(IChatClient client) : IAiRuntimeResolver
    {
        public Task<IResolvedAiChatRuntime> ResolveChatRuntimeAsync(Guid clientId, AiPurpose purpose, CancellationToken ct = default) =>
            Task.FromResult(this.Runtime(clientId, purpose, $"model-{purpose}"));

        public Task<IResolvedAiChatRuntime> ResolveChatRuntimeForModelAsync(Guid clientId, Guid configuredModelId, CancellationToken ct = default) =>
            Task.FromResult(this.Runtime(clientId, AiPurpose.ReviewDefault, $"model-{configuredModelId}"));

        public Task<IResolvedAiEmbeddingRuntime> ResolveEmbeddingRuntimeAsync(
            Guid clientId, AiPurpose purpose, int? expectedDimensions = null, CancellationToken ct = default) =>
            throw new NotSupportedException("The review of this test creates no embeddings.");

        private IResolvedAiChatRuntime Runtime(Guid clientId, AiPurpose purpose, string modelId)
        {
            var model = new AiConfiguredModelDto(
                Guid.Empty, modelId, modelId, [AiOperationKind.Chat], [], SupportsStructuredOutput: true, SupportsToolUse: true);
            var binding = new AiPurposeBindingDto(Guid.Empty, purpose, RemoteModelId: model.RemoteModelId);
            var connection = new AiConnectionDto(
                Guid.Empty, clientId, "test", "test", "https://model.test", "none", AiDiscoveryMode.ManualOnly, true, [model], [binding],
                AiVerificationResultDto.NeverVerified, default, default);
            return new ResolvedAiChatRuntime(connection, model, binding, client, new AgentReviewRuntimeCapabilities(false, false, false, false));
        }
    }
}
