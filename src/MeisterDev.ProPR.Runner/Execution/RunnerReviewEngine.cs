// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Runner.Execution;

/// <summary>
///     The services that a runner gives to the <see cref="ReviewEngine" />. A runner has no database and no credentials: the
///     server relays the model requests and answers the thread memory, and the spool takes the trace and the results.
/// </summary>
internal static class RunnerReviewEngine
{
    /// <summary>The filter that the server selects.</summary>
    private const string CommentRelevanceFilterId = "hybrid-v1";

    /// <summary>
    ///     The optional services of the engine that a runner leaves out, and what follows for the review. Every remote review
    ///     records the entries that change it on its trace.
    /// </summary>
    internal static IReadOnlyList<RunnerMissingService> MissingServices { get; } =
    [
        new(
            nameof(ReviewEngineServices.ExposureCollector), true,
            "per-file analytics exposure collection is available only in-process; compatible human-miss model attribution remains unavailable"),
        new(nameof(ReviewEngineServices.ProviderRegistry), true, "native namespace projection is used only by the absent exposure collector"),
        new(
            nameof(ReviewEngineServices.PullRequestWidePasses), true,
            "pr_wide-scope pass entries do not run remotely; such entries are skipped with a log line"),
        new(nameof(ReviewEngineServices.UsageRecorder), false, "the relay meters every completion, so a second record would count the call twice"),
        new(nameof(ReviewEngineServices.BudgetScope), false, "the budget signal of the relay stops the review of new files"),
    ];

    internal static ReviewEngineServices Services(
        IOptions<AiReviewOptions> options,
        IProtocolRecorder recorder,
        IReviewFileResultStore results,
        IChatClient defaultClient,
        IAiRuntimeResolver modelRuntimes,
        ILogicalModelResolver logicalModels,
        IThreadMemoryService threadMemory,
        IProRVPrefilter knowledgePrefilter,
        IStructuralCodeAnalyzer structuralAnalyzer,
        ILicensingCapabilityService licensing,
        Func<bool> budgetExhausted,
        ILoggerFactory loggerFactory) => new()
    {
        Options = options,
        LoggerFactory = loggerFactory,
        ProtocolRecorder = recorder,
        FileResults = results,
        ModelRuntimes = modelRuntimes,
        ThreadMemory = threadMemory,
        KnowledgePrefilter = knowledgePrefilter,
        StructuralAnalyzer = structuralAnalyzer,
        LogicalModels = logicalModels,
        DefaultChatClient = defaultClient,
        Licensing = licensing,
        BudgetExhausted = budgetExhausted,
        CommentRelevanceFilterId = CommentRelevanceFilterId,

        // The relay answers every purpose with the default model of the manifest, so the judge runs on that model.
        EvidenceJudgeTokenCategory = AiConnectionModelCategory.Default,
    };

    /// <summary>
    ///     Records on the trace of the review each service whose absence changes the review, under a short protocol of its
    ///     own. An operator reads reviews there and may never see the log of the runner host.
    /// </summary>
    internal static async Task RecordMissingServicesAsync(IProtocolRecorder recorder, Guid jobId, int attemptNumber, CancellationToken ct)
    {
        var protocolId = await recorder.BeginAsync(jobId, attemptNumber, label: "runner-composition", ct: ct);
        foreach (var service in MissingServices.Where(service => service.ChangesTheReview))
        {
            await recorder.RecordReviewStrategyEventAsync(
                protocolId,
                "runner_collaborator_absent",
                JsonSerializer.Serialize(new { collaborator = service.Name, consequence = service.Consequence }),
                null,
                null,
                ct);
        }

        await recorder.SetCompletedAsync(protocolId, "Completed", 0, 0, 0, 0, null, ct);
    }
}

/// <summary>An optional service of the review engine that a runner leaves out.</summary>
/// <param name="Name">The name of the service.</param>
/// <param name="ChangesTheReview">Whether the review differs from a review on the server.</param>
/// <param name="Consequence">What follows from leaving it out.</param>
internal sealed record RunnerMissingService(string Name, bool ChangesTheReview, string Consequence);
