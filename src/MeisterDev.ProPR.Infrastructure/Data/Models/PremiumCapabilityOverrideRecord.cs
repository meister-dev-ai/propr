// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Licensing.Models;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>Persisted installation-wide override for one premium capability.</summary>
public sealed class PremiumCapabilityOverrideRecord
{
    public string CapabilityKey { get; set; } = string.Empty;

    public PremiumCapabilityOverrideState OverrideState { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}
