// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.ProCursor.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.AzureDevOps.ProCursor;

/// <summary>
///     Materializes a git-backed Azure DevOps repository for ProCursor indexing.
/// </summary>
public partial class AdoRepositoryMaterializer(
    IProCursorScmBroker scmBroker,
    IOptions<ProCursorOptions> options,
    ILogger<AdoRepositoryMaterializer> logger)
    : AdoGitProCursorMaterializerBase(scmBroker, options, logger)
{
    /// <inheritdoc />
    public override ProCursorSourceKind SourceKind => ProCursorSourceKind.Repository;

    /// <inheritdoc />
    protected override void LogMaterializedSource(
        ILogger logger,
        Guid sourceId,
        string branchName,
        string commitSha,
        int fileCount)
    {
        LogMaterializedRepositorySource(logger, sourceId, branchName, commitSha, fileCount);
    }
}
