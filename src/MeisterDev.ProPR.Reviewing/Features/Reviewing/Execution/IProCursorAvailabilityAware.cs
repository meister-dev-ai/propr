// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;

/// <summary>
///     Exposes whether review-context tools should register ProCursor-backed AI functions.
/// </summary>
internal interface IProCursorAvailabilityAware
{
    bool SupportsProCursorTools { get; }
}
