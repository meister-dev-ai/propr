// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     Scoped holder for the per-purpose model selection used by the offline runtime resolver.
/// </summary>
public sealed class OfflineTierModelAccessor : IOfflineTierModelAccessor
{
    /// <inheritdoc />
    public OfflineTierModelSelection? Selection { get; set; }
}
