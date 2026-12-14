// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     In-memory review-job intake store for offline Reviewing execution.
/// </summary>
public sealed class OfflineReviewJobIntakeStore(InMemoryReviewJobRepository jobs) : IReviewJobIntakeStore
{
    public Task<ReviewJob?> FindActiveJobAsync(
        Guid clientId,
        SubmitReviewJobRequestDto request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(
            jobs.FindActiveJob(
                clientId,
                request.ProviderScopePath,
                request.ProviderProjectKey,
                request.RepositoryId,
                request.PullRequestId,
                request.IterationId));
    }

    public async Task<ReviewJob> CreatePendingJobAsync(
        Guid clientId,
        SubmitReviewJobRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var job = new ReviewJob(
            Guid.NewGuid(),
            clientId,
            request.ProviderScopePath,
            request.ProviderProjectKey,
            request.RepositoryId,
            request.PullRequestId,
            request.IterationId);

        job.SetReviewPipelineProfile(
            string.IsNullOrWhiteSpace(request.ResolvedReviewPipelineProfileId)
                ? ReviewPipelineProfileCatalog.FileByFileBalancedProfileId
                : request.ResolvedReviewPipelineProfileId);
        job.SetFileReviewGrouping(request.ResolvedFileReviewGrouping);

        if (request.ReviewTemperature.HasValue)
        {
            job.SetAiConfig(job.AiConnectionId, job.AiModel, request.ReviewTemperature);
        }

        await jobs.AddAsync(job, cancellationToken);
        return job;
    }

    public Task<ReviewJob?> GetByIdAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(jobs.GetById(jobId));
    }

    public Task<ReviewJob?> GetForClientAsync(Guid clientId, Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = jobs.GetById(jobId);
        return Task.FromResult(job?.ClientId == clientId ? job : null);
    }

    public Task UpdatePrContextAsync(
        Guid jobId,
        string? title,
        string? repositoryName,
        string? sourceBranch,
        string? targetBranch,
        CancellationToken cancellationToken = default)
    {
        return jobs.UpdatePrContextAsync(jobId, title, repositoryName, sourceBranch, targetBranch, cancellationToken);
    }
}
