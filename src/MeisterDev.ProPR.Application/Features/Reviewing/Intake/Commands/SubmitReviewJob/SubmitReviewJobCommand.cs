// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;

/// <summary>Command for submitting a new review job on behalf of a client.</summary>
/// <param name="ClientId">The client the review runs under.</param>
/// <param name="Request">The pull request and revision to review.</param>
/// <param name="IsExplicitRequest">
///     Whether a caller asked for this review through the API, as opposed to an automatic trigger. An explicit
///     request ends a pause of automatic reviews that a stop recorded.
/// </param>
public sealed record SubmitReviewJobCommand(Guid ClientId, SubmitReviewJobRequestDto Request, bool IsExplicitRequest = false);
