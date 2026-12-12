// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.AzureDevOps.ProCursor;

public partial class AdoWikiMaterializer
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Materialized ProCursor wiki source {SourceId} branch {BranchName} at commit {CommitSha} with {FileCount} files.")]
    private static partial void LogMaterializedWikiSource(
        ILogger logger,
        Guid sourceId,
        string branchName,
        string commitSha,
        int fileCount);
}
