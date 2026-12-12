// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.CodeInsights.Metrics;

public sealed partial class CodeInsightSealSweeper
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Sealed {SealedCount} pull request(s) whose closure the synchronization path never observed.")]
    private static partial void LogSweepSealed(ILogger logger, int sealedCount);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Selecting unsealed code-insight pull requests failed, so this seal sweep examined no pull request.")]
    private static partial void LogCandidateSelectionFailed(ILogger logger, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Asking the provider about PR {PullRequestId} (client {ClientId}) failed; it stays unmeasured.")]
    private static partial void LogExamineFailed(ILogger logger, long pullRequestId, Guid clientId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Recording the seal attempt on aggregate {AggregateId} failed; the next sweep may spend a slot "
                  + "on it again.")]
    private static partial void LogAttemptNotRecorded(ILogger logger, Guid aggregateId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Observing the threads of PR {PullRequestId} (client {ClientId}) failed; it is sealed from the "
                  + "judgements already recorded.")]
    private static partial void LogObservationFailed(ILogger logger, long pullRequestId, Guid clientId, Exception ex);
}
