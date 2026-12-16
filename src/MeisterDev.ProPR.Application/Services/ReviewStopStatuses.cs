// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>The stored job statuses after which a review neither continues nor posts to the provider.</summary>
internal static class ReviewStopStatuses
{
    /// <summary>Whether <paramref name="status" /> records a stop, a cancellation, a supersede, a budget stop or a refused admission.</summary>
    public static bool Contains(JobStatus? status)
    {
        return status is JobStatus.Cancelled or JobStatus.Superseded or JobStatus.Stopped
            or JobStatus.BudgetExceeded or JobStatus.BudgetHeld or JobStatus.AdmissionRefused or JobStatus.AdmissionHeld;
    }
}
