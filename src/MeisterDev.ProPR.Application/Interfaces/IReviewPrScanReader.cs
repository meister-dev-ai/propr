// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Reads the persisted scan progress for a pull request.
/// </summary>
public interface IReviewPrScanReader
{
    /// <summary>Finds an existing provider-equivalent scan without changing its persisted identity.</summary>
    Task<ReviewPrScan?> FindByProviderCoordinatesAsync(
        Guid clientId, ScmProvider provider, string organizationUrl,
        string projectId, string repositoryId, int pullRequestId, CancellationToken ct = default)
        => Task.FromResult<ReviewPrScan?>(null);

    /// <summary>
    ///     Gets the scan record for the given client and pull request,
    ///     or <c>null</c> if no scan has been performed yet.
    ///     The <see cref="ReviewPrScan.Threads" /> collection is included.
    /// </summary>
    /// <param name="clientId">The client identifier.</param>
    /// <param name="organizationUrl">The host that issued the repository identifier.</param>
    /// <param name="projectId">The project within that host, empty where the host has none.</param>
    /// <param name="repositoryId">Provider repository identifier.</param>
    /// <param name="pullRequestId">Provider pull request number.</param>
    /// <param name="ct">A token to monitor for cancellation requests.</param>
    Task<ReviewPrScan?> GetAsync(
        Guid clientId,
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct = default);
}
