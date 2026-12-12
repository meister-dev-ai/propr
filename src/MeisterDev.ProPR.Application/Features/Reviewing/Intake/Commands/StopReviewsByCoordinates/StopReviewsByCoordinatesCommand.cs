// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;

/// <summary>Asks to stop the reviews of one pull request in one client and to pause its automatic reviews.</summary>
/// <param name="ClientId">The client whose review jobs are stopped.</param>
/// <param name="ProviderScopePath">The scope coordinate that the review jobs of the client record.</param>
/// <param name="ProviderProjectKey">The project coordinate that the review jobs of the client record.</param>
/// <param name="RepositoryId">The repository coordinate that the review jobs of the client record.</param>
/// <param name="PullRequestId">The number of the pull request.</param>
/// <param name="RequestedByUserId">The user who asked for the stop, when known.</param>
public sealed record StopReviewsByCoordinatesCommand(
    Guid ClientId,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    int PullRequestId,
    Guid? RequestedByUserId);
