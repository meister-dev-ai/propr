// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.ReviewCore;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>
///     Passes what a review reports to the statistics of the server: which model reviewed which file goes to Code Insights,
///     and the tokens of the triage go to the daily usage of the client.
/// </summary>
public sealed class ServerReviewObserver : IReviewObserver
{
    private readonly ICodeInsightReviewExposureCollector? _exposureCollector;
    private readonly IScmProviderRegistry? _providerRegistry;
    private readonly IModelUsageRecorder? _usageRecorder;

    /// <summary>Creates the observer. Each service is optional, and a missing one records nothing.</summary>
    /// <param name="exposureCollector">Records which model saw which file.</param>
    /// <param name="providerRegistry">
    ///     Identifies the pull request for the exposure collector. It is required when the collector is given.
    /// </param>
    /// <param name="usageRecorder">Records the daily usage of a client.</param>
    public ServerReviewObserver(
        ICodeInsightReviewExposureCollector? exposureCollector,
        IScmProviderRegistry? providerRegistry,
        IModelUsageRecorder? usageRecorder)
    {
        if (exposureCollector is not null)
        {
            ArgumentNullException.ThrowIfNull(providerRegistry);
        }

        this._exposureCollector = exposureCollector;
        this._providerRegistry = providerRegistry;
        this._usageRecorder = usageRecorder;
    }

    /// <inheritdoc />
    public Task FileReviewedAsync(ReviewJob job, string filePath, string modelId, string? logicalModelName, CancellationToken ct) =>
        this._exposureCollector is null
            ? Task.CompletedTask
            : this._exposureCollector.RecordAsync(
                new CodeInsightPullRequestKey(job.ClientId, job.RepositoryId, job.PullRequestId), job.Id, filePath,
                ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId), modelId, logicalModelName,
                ProviderSourceIdentity.FromReviewJob(job, this._providerRegistry!.GetSourceIdentityPolicy(job.Provider)).Value,
                "completed-file-baseline", DateTimeOffset.UtcNow, ct);

    /// <inheritdoc />
    public Task ModelAnsweredAsync(Guid clientId, IResolvedAiChatRuntime runtime, ChatResponse? response, CancellationToken ct) =>
        this._usageRecorder is null ? Task.CompletedTask : this._usageRecorder.RecordAsync(clientId, runtime, response, ct);
}
