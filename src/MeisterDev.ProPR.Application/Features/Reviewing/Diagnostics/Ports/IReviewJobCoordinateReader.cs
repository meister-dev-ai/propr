// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;

/// <summary>Reads the coordinates that the review jobs of a pull request recorded.</summary>
public interface IReviewJobCoordinateReader
{
    /// <summary>
    ///     Reads the distinct coordinates that the review jobs of the pull request in one client recorded. A job matches
    ///     when its provider family and number agree and its host and repository coordinate agree without case.
    /// </summary>
    Task<IReadOnlyList<PrCoordinates>> ReadJobCoordinatesAsync(
        Guid clientId,
        ScmProvider provider,
        string hostBaseUrl,
        string repositoryId,
        int pullRequestNumber,
        CancellationToken ct);
}
