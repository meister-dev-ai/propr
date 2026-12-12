// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Discovers provider-backed review requests assigned to the configured reviewer for one crawl configuration.</summary>
public interface IAssignedReviewDiscoveryService
{
    /// <summary>Lists open review requests that are currently assigned to the crawl configuration's reviewer.</summary>
    Task<IReadOnlyList<AssignedCodeReviewRef>> ListAssignedOpenReviewsAsync(
        CrawlConfigurationDto config,
        CancellationToken cancellationToken = default);
}
