// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;

/// <summary>Request payload for submitting a pull request review job.</summary>
public sealed record SubmitReviewJobRequestDto(
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    int PullRequestId,
    int IterationId,
    float? ReviewTemperature = null)
{
    /// <summary>Normalized SCM provider family for the submitted review target.</summary>
    public required ScmProvider Provider { get; init; }

    /// <summary>Normalized provider host reference when the caller can supply it.</summary>
    public ProviderHostRef? Host { get; init; }

    /// <summary>Normalized repository reference when the caller can supply it.</summary>
    public RepositoryRef? Repository { get; init; }

    /// <summary>Normalized review reference when the caller can supply it.</summary>
    public CodeReviewRef? CodeReview { get; init; }

    /// <summary>Normalized review revision when the caller can supply it.</summary>
    public ReviewRevision? ReviewRevision { get; init; }

    /// <summary>Normalized reviewer-trigger identity when the caller can supply trigger context.</summary>
    public ReviewerIdentity? RequestedReviewerIdentity { get; init; }

    /// <summary>
    ///     Review pipeline profile identifier resolved from the client default (or the balanced fallback) before
    ///     persistence. Snapshotted onto the created job so the file-by-file pipeline runs the intended profile.
    /// </summary>
    public string? ResolvedReviewPipelineProfileId { get; init; }

    /// <summary>The client grouping settings resolved before the job is queued.</summary>
    public FileReviewGroupingSettings? ResolvedFileReviewGrouping { get; init; }
}
