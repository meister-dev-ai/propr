// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text;
using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Refuses a review job that exceeds a size bound of the client before any model call: it records the refusal on the
///     job and posts the reason on the pull request.
/// </summary>
/// <remarks>
///     The refusal is recorded before the notice goes out, so a provider that refuses the comment leaves a job that still
///     records why it did not run. The store answers whether this call was the one that refused the job, which keeps a
///     re-dispatch of the same revision from posting a second notice.
/// </remarks>
public sealed partial class ReviewAdmissionRefusal(
    IReviewJobExecutionStore jobs,
    IReviewAdmissionNotice admissionNotice,
    ILogger<ReviewAdmissionRefusal> logger)
{
    /// <summary>
    ///     Measures what this review would take on and refuses it when a diff bound the client set is exceeded. Returns
    ///     whether the review was refused.
    /// </summary>
    public async Task<bool> RefuseOversizedReviewAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext systemContext,
        IReadOnlyList<string> carriedForwardPaths,
        ReviewAdmissionPolicy policy,
        CancellationToken ct)
    {
        if (!policy.AnyDiffBoundConfigured)
        {
            return false;
        }

        var carriedForward = new HashSet<string>(carriedForwardPaths, StringComparer.OrdinalIgnoreCase);
        var toReview = pr.ChangedFiles
            .Where(file => !systemContext.ExclusionRules.Matches(file.Path) && !carriedForward.Contains(file.Path))
            .ToList();

        var measurement = new ReviewAdmissionMeasurement(
            toReview.Count,
            toReview.Sum(file => ReviewDiffProcessor.CountChangedLines(file.UnifiedDiff)),
            // The bound is on bytes, and a diff is sent as UTF-8, so the count is of UTF-8 bytes. A string's
            // length counts UTF-16 code units, which under-reports every diff carrying a non-ASCII character.
            toReview.Sum(file => (long)Encoding.UTF8.GetByteCount(file.UnifiedDiff ?? string.Empty)));

        var decision = ReviewAdmissionEvaluator.Evaluate(policy, measurement, DateTimeOffset.UtcNow);
        if (decision.Outcome != ReviewAdmissionOutcome.Refuse)
        {
            return false;
        }

        if (await jobs.SetAdmissionRefusedAsync(job.Id, decision.Reason!, policy.Fingerprint, ct))
        {
            await admissionNotice.PostAsync(job, decision.Reason!, pr.ExistingThreads, ct);
        }

        LogReviewRefusedBySize(logger, job.Id, job.PullRequestId, decision.Reason!);
        return true;
    }

    /// <summary>
    ///     Refuses a job whose repository passed the client's repository-size bound while workspace preparation was
    ///     transferring it.
    /// </summary>
    /// <param name="job">The refused job.</param>
    /// <param name="breach">The size measured when the transfer was stopped, and the bound it passed.</param>
    /// <param name="policy">
    ///     The size bounds of the client at the start of the job, which the workspace preparation applied. The refusal
    ///     records them, and an automatic trigger compares them with the client's current bounds before it reviews this
    ///     head again.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    public async Task RefuseOversizedRepositoryAsync(
        ReviewJob job,
        ReviewRepositorySizeBreach breach,
        ReviewAdmissionPolicy policy,
        CancellationToken ct)
    {
        var decision = ReviewAdmissionEvaluator.RefuseOversizedRepository(breach.MeasuredMegabytes, breach.LimitMegabytes);

        if (await jobs.SetAdmissionRefusedAsync(job.Id, decision.Reason!, policy.Fingerprint, ct))
        {
            // Preparation is stopped before the pull request is fetched, so there are no threads to reply into.
            await admissionNotice.PostAsync(job, decision.Reason!, existingThreads: null, ct);
        }

        LogReviewRefusedBySize(logger, job.Id, job.PullRequestId, decision.Reason!);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review job {JobId} for pull request {PullRequestId} was refused before it started: {Reason}")]
    private static partial void LogReviewRefusedBySize(ILogger logger, Guid jobId, int pullRequestId, string reason);
}
