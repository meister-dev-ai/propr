// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;

/// <summary>The result of a stop of the reviews of one pull request.</summary>
/// <param name="StoppedJobIds">The review jobs that were running or queued and are stopped now.</param>
/// <param name="HeadSha">
///     The head commit at which automatic reviews are paused, or null when ProPR knew none. In that case the next
///     automatic pass records the head it reads.
/// </param>
public sealed record StopReviewsByCoordinatesResult(IReadOnlyList<Guid> StoppedJobIds, string? HeadSha);
