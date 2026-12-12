// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;

/// <summary>Feature-owned persistence port for review-job intake operations.</summary>
public interface IReviewJobIntakeStore
{
    /// <summary>
    ///     Returns the current active job for the supplied normalized review target and revision,
    ///     or <see langword="null" /> when none exists.
    /// </summary>
    Task<ReviewJob?> FindActiveJobAsync(
        Guid clientId,
        SubmitReviewJobRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a new pending review job for the supplied client and request details.</summary>
    Task<ReviewJob> CreatePendingJobAsync(
        Guid clientId,
        SubmitReviewJobRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a single review job by identifier, or <see langword="null" /> if it does not exist.</summary>
    Task<ReviewJob?> GetByIdAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Returns a review job only when the specified client owns it.</summary>
    Task<ReviewJob?> GetForClientAsync(Guid clientId, Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Updates the PR context snapshot captured from the provider after the job was created.</summary>
    Task UpdatePrContextAsync(
        Guid jobId,
        string? title,
        string? repositoryName,
        string? sourceBranch,
        string? targetBranch,
        CancellationToken cancellationToken = default);
}
