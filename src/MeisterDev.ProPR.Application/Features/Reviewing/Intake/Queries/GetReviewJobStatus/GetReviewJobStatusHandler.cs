// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.GetReviewJobStatus;

/// <summary>Handles loading the status of a review intake job.</summary>
public sealed class GetReviewJobStatusHandler(IReviewJobIntakeStore intakeStore)
{
    /// <summary>Returns the status DTO for the requested job, or <see langword="null" /> when the job does not exist.</summary>
    public async Task<ReviewJobStatusDto?> HandleAsync(
        GetReviewJobStatusQuery query,
        CancellationToken cancellationToken = default)
    {
        var job = query.ExpectedClientId is { } clientId
            ? await intakeStore.GetForClientAsync(clientId, query.JobId, cancellationToken)
            : await intakeStore.GetByIdAsync(query.JobId, cancellationToken);
        if (job is null)
        {
            return null;
        }

        return new ReviewJobStatusDto(
            job.Id,
            job.Status,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId,
            job.SubmittedAt,
            job.CompletedAt,
            job.Result is null
                ? null
                : new ReviewJobResultDto(
                    job.Result.Summary,
                    job.Result.Comments
                        .Select(comment => new ReviewJobCommentDto(
                            comment.FilePath,
                            comment.LineNumber,
                            comment.Severity,
                            comment.Message,
                            comment.RiskAssessment,
                            comment.FindingClassification,
                            comment.RelatedLocations,
                            comment.RootCauseGroupSize))
                        .ToArray()),
            job.ErrorMessage)
        {
            ClientId = job.ClientId,
            Provider = job.Provider,
            Host = job.ProviderHost,
            Repository = job.RepositoryReference,
            CodeReview = job.CodeReviewReference,
            ReviewRevision = job.ReviewRevisionReference,
        };
    }
}
