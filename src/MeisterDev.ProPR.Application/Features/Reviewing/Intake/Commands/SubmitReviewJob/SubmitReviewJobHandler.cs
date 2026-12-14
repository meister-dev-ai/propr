// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;

/// <summary>
///     Handles creation and deduplication of review intake jobs.
///     <para>
///         The concurrent-review ceiling is not applied here. A submission is queued whatever else is
///         running, and the ceiling is enforced where a job is claimed for execution, so work above the
///         ceiling waits in the queue instead of being refused at submission. A refusal here would also
///         drop the work, because one path into this handler carries a webhook delivery, which is not sent
///         again.
///     </para>
/// </summary>
public sealed partial class SubmitReviewJobHandler(
    IReviewJobIntakeStore intakeStore,
    IReviewExecutionQueue executionQueue,
    ILogger<SubmitReviewJobHandler> logger,
    IPullRequestFetcher? pullRequestFetcher = null,
    IClientRegistry? clientRegistry = null,
    IBlockedPullRequestStore? blockedPullRequestStore = null,
    IPullRequestReviewSuppressionStore? suppressionStore = null)
{
    /// <summary>Creates a new review job unless an active job already exists for the requested PR iteration.</summary>
    public async Task<SubmitReviewJobResult> HandleAsync(
        SubmitReviewJobCommand command,
        CancellationToken cancellationToken = default)
    {
        var request = command.Request;

        var existing = await intakeStore.FindActiveJobAsync(
            command.ClientId,
            request,
            cancellationToken);

        if (existing is not null)
        {
            await this.ClearSuppressionAsync(command);
            return ToResult(existing, true);
        }

        if (blockedPullRequestStore is not null && await blockedPullRequestStore.IsBlockedAsync(
                command.ClientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                cancellationToken))
        {
            LogReviewSubmissionBlocked(logger, command.ClientId, request.PullRequestId);
            return new SubmitReviewJobResult(Guid.Empty, JobStatus.Pending, false, true);
        }

        var resolvedProfileId = await this.ResolveReviewPipelineProfileIdAsync(command.ClientId, cancellationToken);
        request = request with
        {
            ResolvedReviewPipelineProfileId = resolvedProfileId,
            ResolvedFileReviewGrouping = clientRegistry is null
                ? null
                : await clientRegistry.GetFileReviewGroupingSettingsAsync(command.ClientId, cancellationToken),
        };

        var job = await intakeStore.CreatePendingJobAsync(command.ClientId, request, cancellationToken);
        await executionQueue.EnqueueAsync(job.Id, cancellationToken);
        await this.ClearSuppressionAsync(command);

        if (pullRequestFetcher is null)
        {
            return ToResult(job, false);
        }

        try
        {
            var pr = await pullRequestFetcher.FetchAsync(
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                request.IterationId,
                clientId: command.ClientId,
                cancellationToken: cancellationToken);

            if (pr is null)
            {
                return ToResult(job, false);
            }

            await intakeStore.UpdatePrContextAsync(
                job.Id,
                pr.Title,
                pr.RepositoryName,
                pr.SourceBranch,
                pr.TargetBranch,
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogPrContextFetchFailed(logger, job.Id, ex);
        }

        return ToResult(job, false);
    }

    // An explicit request is the decision a paused pull request waits for. The store ends the pause of the pull request
    // on the scope of the request (see ClearPullRequestAsync). The job is already queued or running, so the removal
    // ignores the request's cancellation, and a failure to remove the pause is logged; the pause then ends with the next
    // push.
    private async Task ClearSuppressionAsync(SubmitReviewJobCommand command)
    {
        if (!command.IsExplicitRequest || suppressionStore is null)
        {
            return;
        }

        var request = command.Request;
        try
        {
            await suppressionStore.ClearPullRequestAsync(
                new PullRequestReviewSuppressionKey(
                    command.ClientId, request.ProviderScopePath, request.ProviderProjectKey, request.RepositoryId, request.PullRequestId),
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSuppressionNotCleared(logger, command.ClientId, request.PullRequestId, ex);
        }
    }

    private async Task<string> ResolveReviewPipelineProfileIdAsync(
        Guid clientId,
        CancellationToken cancellationToken)
    {
        string? configuredProfileId = null;
        if (clientRegistry is not null)
        {
            configuredProfileId = await clientRegistry.GetDefaultReviewPipelineProfileIdAsync(clientId, cancellationToken);
        }

        return string.IsNullOrWhiteSpace(configuredProfileId)
            ? ReviewPipelineProfileCatalog.FileByFileBalancedProfileId
            : configuredProfileId;
    }

    private static SubmitReviewJobResult ToResult(ReviewJob job, bool isDuplicate)
    {
        return new SubmitReviewJobResult(
            job.Id,
            job.Status,
            isDuplicate);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not remove the pause of automatic reviews of PR #{PrId} for client {ClientId} after an explicit review request.")]
    private static partial void LogSuppressionNotCleared(ILogger logger, Guid clientId, int prId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to fetch PR context for intake job {JobId}; continuing without PR context.")]
    private static partial void LogPrContextFetchFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Skipped review submission for client {ClientId} PR #{PrId} because the pull request is blocked.")]
    private static partial void LogReviewSubmissionBlocked(ILogger logger, Guid clientId, int prId);
}
