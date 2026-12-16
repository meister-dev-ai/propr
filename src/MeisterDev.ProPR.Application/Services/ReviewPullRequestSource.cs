// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Loads what a review job reviews: the local workspace of the repository, prepared from the branches of the pull
///     request, and the pull request with its changed files.
/// </summary>
public sealed partial class ReviewPullRequestSource(
    IPullRequestFetcher prFetcher,
    IReviewRepositoryWorkspaceManager workspaceManager,
    IReviewJobExecutionStore jobs,
    ILogger<ReviewPullRequestSource> logger)
{
    /// <summary>
    ///     Reads the branch names of the pull request and prepares the workspace from them, before the full content
    ///     fetch, which then avoids per-file provider requests.
    /// </summary>
    /// <remarks>
    ///     Preparation carries the repository-size bound of the client and stops the transfer that passes it. The result
    ///     then carries the breach, and the caller refuses the job.
    /// </remarks>
    public async Task<ReviewRepositoryWorkspacePreparationResult> PrepareWorkspaceAsync(
        ReviewJob job,
        ReviewAdmissionPolicy policy,
        CancellationToken ct)
    {
        var prRef = await prFetcher.FetchRefAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.ClientId,
            ct);

        return await workspaceManager.PrepareAsync(
            new ReviewRepositoryWorkspaceRequest(
                job.Id,
                job.ClientId,
                job.Provider,
                job.OrganizationUrl,
                job.CodeReviewReference.Repository,
                job.PullRequestId,
                job.ReviewRevisionReference ?? throw new InvalidOperationException("A review revision is required for local workspace preparation."),
                prRef.SourceBranch,
                prRef.TargetBranch,
                MaxRepositoryMegabytes: policy.MaxRepositoryMegabytes),
            ct);
    }

    /// <summary>
    ///     Fetches the pull request of the job and records its author. Returns null when the pull request is no longer
    ///     active, after cancelling the job for an abandoned pull request and failing it for a closed one.
    /// </summary>
    public async Task<PullRequest?> FetchAsync(
        ReviewJob job,
        int? compareToIterationId,
        ReviewRevision? compareToReviewRevision,
        IReviewRepositoryWorkspace? workspace,
        IReadOnlyList<string> additionalFilePaths,
        CancellationToken ct)
    {
        var pr = await prFetcher.FetchAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            compareToIterationId,
            job.ClientId,
            ct,
            compareToReviewRevision,
            workspace,
            additionalFilePaths.Count > 0 ? additionalFilePaths : null);

        if (pr.Status == PrStatus.Active)
        {
            await this.RecordPullRequestAuthorAsync(job, pr.Author, ct);
            return pr;
        }

        LogPrNoLongerActive(logger, job.PullRequestId, pr.Status, job.Id);
        if (pr.Status == PrStatus.Abandoned)
        {
            LogPrAbandonedCancellingJob(logger, job.PullRequestId, job.Id);
            await jobs.SetCancelledAsync(job.Id, ct);
        }
        else
        {
            await jobs.SetFailedAsync(job.Id, "PR was closed or abandoned before review could begin", ct);
        }

        return null;
    }

    // Recorded from the fetch and not from the completion. The fetch is the one point where the adapter's fetch result
    // is in hand: every later projection of the pull request rebuilds the record and drops the author, and a completion
    // can be handled on a replica that never performed the fetch. A review that did not complete is excluded by the
    // reader of these columns, not by withholding this write.
    //
    // A fetch that named no author records nothing, which leaves the columns empty. The authenticated identity that
    // performed the fetch is never substituted: it names the connection ProPR posts as, not the person who opened the
    // pull request.
    //
    // The write is isolated from the review. These columns feed metering and nothing in the review reads them, so a
    // write that fails is logged and the review continues. Cancellation is rethrown, because reporting it as a failed
    // write would hide that the job was cancelled.
    private async Task RecordPullRequestAuthorAsync(ReviewJob job, PullRequestAuthor? author, CancellationToken ct)
    {
        if (author is null)
        {
            return;
        }

        try
        {
            await jobs.UpdatePullRequestAuthorAsync(job.Id, author, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPullRequestAuthorNotRecorded(logger, job.Id, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PR #{PrId} is no longer active (status: {Status}) — failing job {JobId}")]
    private static partial void LogPrNoLongerActive(ILogger logger, int prId, PrStatus status, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PR #{PrId} was abandoned — cancelling review job {JobId} instead of failing it")]
    private static partial void LogPrAbandonedCancellingJob(ILogger logger, int prId, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recording the pull request author for job {JobId} failed — the review is unaffected and the "
                  + "job carries no author")]
    private static partial void LogPullRequestAuthorNotRecorded(ILogger logger, Guid jobId, Exception ex);
}
