// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;

/// <summary>
///     Runs the review workspace cleanup when the host starts and then every
///     <see cref="ReviewWorkspaceOptions.CleanupIntervalMinutes" /> minutes.
/// </summary>
/// <remarks>
///     <para>
///         The cleanup also runs before each workspace preparation. An installation that prepared no workspace kept
///         its mirrors and released workspaces after their retention period until the next preparation, for example
///         the mirrors of a deleted tenant. The periodic sweep bounds how long a mirror stays after the last fetch
///         into it: <see cref="ReviewWorkspaceOptions.MirrorRetentionDays" /> plus one interval.
///     </para>
///     <para>
///         A host without a workspace root has prepared no workspace, so the worker skips the sweep there and does not
///         create the root. A root that the host may not read counts as a failed sweep and is logged.
///     </para>
/// </remarks>
internal sealed partial class ReviewWorkspaceCleanupWorker(
    ReviewWorkspaceCleanupService cleanup,
    IOptions<ReviewWorkspaceOptions> options,
    TimeProvider timeProvider,
    ILogger<ReviewWorkspaceCleanupWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The sweep reads and deletes directories synchronously, so the first sweep starts after the host has
        // finished starting.
        await Task.Yield();

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.CleanupIntervalMinutes));
        LogWorkerStarted(logger, interval.TotalMinutes);

        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            do
            {
                await this.SweepOnceAsync(stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>Runs one cleanup sweep, unless the workspace root does not exist.</summary>
    /// <param name="ct">The cancellation token.</param>
    internal async Task SweepOnceAsync(CancellationToken ct)
    {
        try
        {
            if (!RootExists(cleanup.RootPath))
            {
                return;
            }

            await cleanup.RunCleanupAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An exception that leaves a background service stops the host. The next sweep runs after the interval.
            LogSweepFailed(logger, exception);
        }
    }

    /// <summary>
    ///     Whether the workspace root exists. <see cref="Directory.Exists" /> also answers false for a root that the
    ///     process may not read, so an access failure throws here and the sweep logs it as a failure.
    /// </summary>
    private static bool RootExists(string rootPath)
    {
        try
        {
            return (File.GetAttributes(rootPath) & FileAttributes.Directory) != 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Review workspace cleanup worker started (every {IntervalMinutes} minutes).")]
    private static partial void LogWorkerStarted(ILogger logger, double intervalMinutes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Review workspace cleanup sweep failed; the next sweep retries.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
