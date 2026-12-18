// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>Values that the server and a runner derive from their own services for the review engine.</summary>
public static class ReviewHostServices
{
    /// <summary>
    ///     How many files a review may work on at once. Reviewing several files in parallel is a licensed capability, so
    ///     without it a review works on one file at a time, however high the configured number is. It is the rule that the
    ///     worker applies to whole jobs, one level down.
    /// </summary>
    /// <param name="licensing">The licensing service of the host.</param>
    /// <param name="configured">The configured number of files.</param>
    public static Func<CancellationToken, Task<int>> LicensedFileConcurrency(ILicensingCapabilityService licensing, int configured) =>
        async ct => ReviewConcurrencyPolicy.Effective(configured, await licensing.IsEnabledAsync(PremiumCapabilityKey.ParallelReviewExecution, ct));

    /// <summary>
    ///     The provider of linked work items for a platform, or <see langword="null" /> when the platform has none. The review
    ///     then answers the linked-item tools with an empty result.
    /// </summary>
    /// <param name="registry">The source control providers.</param>
    /// <param name="provider">The platform of the pull request.</param>
    /// <param name="logger">Records a platform without linked items.</param>
    public static ILinkedItemProvider? LinkedItems(IScmProviderRegistry registry, ScmProvider provider, ILogger logger)
    {
        try
        {
            return registry.GetLinkedItemProvider(provider);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "No linked-item provider is registered for {Provider}; linked-item tools return empty.", provider);
            return null;
        }
    }
}
