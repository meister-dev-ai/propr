// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

/// <summary>
///     What a host gives to the <see cref="ReviewEngine" />. Every host has to supply the required members. An optional
///     member that a host leaves out turns off the function that its description names.
/// </summary>
public sealed record ReviewEngineServices
{
    /// <summary>The settings of the review.</summary>
    public required IOptions<AiReviewOptions> Options { get; init; }

    /// <summary>Creates the loggers of the review stages.</summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>Receives the trace of the review.</summary>
    public required IProtocolRecorder ProtocolRecorder { get; init; }

    /// <summary>Keeps the result of each file until the summary is written.</summary>
    public required IReviewFileResultStore FileResults { get; init; }

    /// <summary>Finds the model for each purpose of the review.</summary>
    public required IAiRuntimeResolver ModelRuntimes { get; init; }

    /// <summary>Compares the findings of a file with earlier discussions of the same code.</summary>
    public required IThreadMemoryService ThreadMemory { get; init; }

    /// <summary>Selects the knowledge that a specialised review pass receives for a file.</summary>
    public required IProRVPrefilter KnowledgePrefilter { get; init; }

    /// <summary>Parses the source files for the context of a file review and for the place of a finding.</summary>
    public required IStructuralCodeAnalyzer StructuralAnalyzer { get; init; }

    /// <summary>Finds a model by the name of its role. Without it, a review pass uses the model that it names directly.</summary>
    public ILogicalModelResolver? LogicalModels { get; init; }

    /// <summary>The model of a review that is started without a client of its own.</summary>
    public IChatClient? DefaultChatClient { get; init; }

    /// <summary>Records which model saw which file, for the analysis of findings that the review missed.</summary>
    public ICodeInsightReviewExposureCollector? ExposureCollector { get; init; }

    /// <summary>The source control providers. The exposure collector needs them to identify a pull request.</summary>
    public IScmProviderRegistry? ProviderRegistry { get; init; }

    /// <summary>Records the token usage of the triage, which belongs to no file.</summary>
    public IModelUsageRecorder? UsageRecorder { get; init; }

    /// <summary>The spending of the current review. Without it, only <see cref="BudgetExhausted" /> stops the review of new files.</summary>
    public IBudgetScopeAccessor? BudgetScope { get; init; }

    /// <summary>Reports whether the budget of the review is used up, for a host that does not know the amounts.</summary>
    public Func<bool>? BudgetExhausted { get; init; }

    /// <summary>Decides whether the review may work on several files at once. Without it, the configured number applies.</summary>
    public ILicensingCapabilityService? Licensing { get; init; }

    /// <summary>The comment relevance filter. Without it, no filter runs.</summary>
    public string? CommentRelevanceFilterId { get; init; }

    /// <summary>The category under which the tokens of the evidence judge are recorded.</summary>
    public AiConnectionModelCategory EvidenceJudgeTokenCategory { get; init; } = AiConnectionModelCategory.LowEffort;

    /// <summary>Whether the review runs the passes over the whole pull request that a client configures.</summary>
    public bool PullRequestWidePasses { get; init; }
}
