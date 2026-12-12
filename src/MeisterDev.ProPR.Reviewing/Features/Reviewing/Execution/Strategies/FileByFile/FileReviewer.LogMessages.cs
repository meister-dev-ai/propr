// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

internal sealed partial class FileReviewer
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Starting review for file {FilePath} ({Index}/{Total}) in job {JobId}")]
    private static partial void LogFileReviewStarted(ILogger logger, string filePath, int index, int total, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Completed review for file {FilePath} in job {JobId}")]
    private static partial void LogFileReviewCompleted(ILogger logger, string filePath, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to begin protocol recording for file {FilePath} in job {JobId}")]
    private static partial void LogProtocolBeginFailed(ILogger logger, string filePath, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Structural symbol attribution failed for {FilePath} in job {JobId}; its findings stay "
                  + "unattributed and the review is unaffected.")]
    private static partial void LogSymbolAttributionFailed(ILogger logger, Guid jobId, string filePath, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Multi-pass union pass #{PassIndex} for job {JobId} could not resolve its configured model "
                  + "{ConfiguredModelId} ({Failure}); skipping that pass for file {FilePath} (the other passes still run).")]
    private static partial void LogMultiPassUnionPassModelUnresolved(
        ILogger logger,
        Guid jobId,
        string filePath,
        Guid configuredModelId,
        int passIndex,
        string failure,
        Exception? ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Multi-pass union pass #{PassIndex} for job {JobId} could not resolve its logical model "
                  + "{LogicalModelName} ({Failure}); skipping that pass for file {FilePath} (the other passes still run).")]
    private static partial void LogMultiPassUnionLogicalModelPassUnresolved(
        ILogger logger,
        Guid jobId,
        string filePath,
        string logicalModelName,
        int passIndex,
        string failure,
        Exception? ex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "File {FilePath} classified as tier {Tier} ({ChangedLines} changed lines) in job {JobId}")]
    private static partial void LogTierAssigned(
        ILogger logger,
        string filePath,
        FileComplexityTier tier,
        int changedLines,
        Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "MaxIterationsOverride={MaxIterationsOverride} applied for file {FilePath} in job {JobId}")]
    private static partial void LogMaxIterationsOverrideApplied(
        ILogger logger,
        int maxIterationsOverride,
        string filePath,
        Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "{DismissalCount} dismissal pattern(s) injected into context for file {FilePath} in job {JobId}")]
    private static partial void LogDismissalsInjected(ILogger logger, int dismissalCount, string filePath, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Dropped {DroppedCount} INFO comment(s) from {FilePath} for job {JobId}")]
    private static partial void LogInfoCommentsDropped(ILogger logger, int droppedCount, string filePath, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Downgraded {DowngradedCount} comment severity(ies) in {FilePath} for job {JobId} (confidence floor applied)")]
    private static partial void LogSeverityDowngraded(ILogger logger, int downgradedCount, string filePath, Guid jobId);
}
