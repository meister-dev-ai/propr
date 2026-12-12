// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.Enums;

/// <summary>
///     Trigger behavior for tracked-branch refresh scheduling.
/// </summary>
public enum ProCursorRefreshTriggerMode
{
    /// <summary>
    ///     Manual refresh mode.
    /// </summary>
    Manual = 0,

    /// <summary>
    ///     Automatic refresh triggered on branch updates.
    /// </summary>
    BranchUpdate = 1,
}
