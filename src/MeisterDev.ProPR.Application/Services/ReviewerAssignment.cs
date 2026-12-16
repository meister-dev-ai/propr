// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Offers the configured trigger reviewer of a client as an optional reviewer on the pull request of a review job.
/// </summary>
/// <remarks>
///     The trigger reviewer selects which pull requests ProPR is asked to review. It decides nothing about which threads
///     are ProPR's.
/// </remarks>
public sealed class ReviewerAssignment(IClientRegistry clientRegistry, IScmProviderRegistry providerRegistry)
{
    private const string ReviewAssignmentCapability = "reviewAssignment";

    /// <summary>Reads the configured trigger reviewer of the client of the job, or null when none is configured.</summary>
    public async Task<ReviewerIdentity?> ResolveConfiguredReviewerAsync(ReviewJob job, CancellationToken ct)
    {
        return await clientRegistry.GetReviewerIdentityAsync(job.ClientId, job.ProviderHost, ct);
    }

    /// <summary>
    ///     Adds <paramref name="reviewer" /> as an optional reviewer of the pull request, when a reviewer is configured and
    ///     the provider supports review assignment.
    /// </summary>
    public async Task AddOptionalReviewerAsync(ReviewJob job, ReviewerIdentity? reviewer, CancellationToken ct)
    {
        if (reviewer is null)
        {
            return;
        }

        var providerCapabilities = providerRegistry.GetRegisteredCapabilities(job.Provider) ?? [];
        if (!providerCapabilities.Any(capability => string.Equals(
                capability,
                ReviewAssignmentCapability,
                StringComparison.Ordinal)))
        {
            return;
        }

        await providerRegistry.GetReviewAssignmentService(job.Provider)
            .AddOptionalReviewerAsync(job.ClientId, job.CodeReviewReference, reviewer, ct);
    }
}
