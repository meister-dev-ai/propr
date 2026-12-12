// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Updates provider-native review thread status.</summary>
public interface IReviewThreadStatusWriter
{
    /// <summary>The provider family implemented by this adapter.</summary>
    ScmProvider Provider { get; }

    /// <summary>Applies the normalized resolve action using the native status grammar.</summary>
    Task ResolveThreadAsync(Guid clientId, ReviewThreadRef thread, CancellationToken ct = default);

    /// <summary>Updates the target review thread status.</summary>
    Task UpdateThreadStatusAsync(
        Guid clientId,
        ReviewThreadRef thread,
        string status,
        CancellationToken ct = default);
}
