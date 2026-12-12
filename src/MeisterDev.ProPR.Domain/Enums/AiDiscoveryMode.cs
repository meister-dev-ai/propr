// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>
///     Controls whether operators rely on provider discovery or manual model entry.
/// </summary>
public enum AiDiscoveryMode
{
    /// <summary>Use provider catalog discovery when available.</summary>
    ProviderCatalog = 0,

    /// <summary>Skip discovery and require manual model entry.</summary>
    ManualOnly = 1,
}
