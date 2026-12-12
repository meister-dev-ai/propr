// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.ProCursor.Core;

public sealed partial class ProCursorRefreshScheduler
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Failed to poll ProCursor source {SourceId} branch {TrackedBranchId} ({BranchName}) for refresh scheduling.")]
    private static partial void LogRefreshPollFailed(
        ILogger logger,
        Guid sourceId,
        Guid trackedBranchId,
        string branchName,
        Exception ex);
}
