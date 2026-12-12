// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Workspace;

public sealed class ReviewWorkspaceCleanupWorkerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     An installation that prepares no workspace, for example after the tenant that reviewed a repository was
    ///     deleted, removes the expired mirrors when the host starts and after each interval, and keeps the others.
    ///     The worker creates its timer before the first sweep, and the timer keeps a tick that occurs while the sweep
    ///     runs, so the test advances the clock once the first sweep has removed its mirror.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_RemovesExpiredMirrorsWhenTheHostStartsAndAfterEachInterval()
    {
        var root = CreateRoot();
        var clock = new FakeTimeProvider();
        var worker = CreateWorker(root, clock, cleanupIntervalMinutes: 60);
        var expiredAtStart = CreateMirror(root, "expired-at-start", DateTime.UtcNow.AddDays(-9));
        var recent = CreateMirror(root, "recent", DateTime.UtcNow.AddDays(-1));

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await WaitUntilAsync(() => !Directory.Exists(expiredAtStart));
            Assert.True(Directory.Exists(recent));

            var expiredLater = CreateMirror(root, "expired-later", DateTime.UtcNow.AddDays(-9));
            clock.Advance(TimeSpan.FromMinutes(59));
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            Assert.True(Directory.Exists(expiredLater));

            clock.Advance(TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => !Directory.Exists(expiredLater));
            Assert.True(Directory.Exists(recent));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
            TryDeleteRoot(root);
        }
    }

    [SkippableFact]
    public async Task SweepOnceAsync_WhenTheWorkspaceRootCannotBeRead_LogsAFailedSweep()
    {
        Skip.If(
            OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess,
            "Taking the permissions from a directory needs Unix file modes and a user other than root.");

        var parent = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "root");
        Directory.CreateDirectory(Path.Combine(root, "mirrors"));
        var logger = new RecordingLogger();
        var worker = CreateWorker(root, new FakeTimeProvider(), cleanupIntervalMinutes: 60, logger);
        File.SetUnixFileMode(parent, UnixFileMode.None);

        try
        {
            await worker.SweepOnceAsync(CancellationToken.None);

            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Exception is UnauthorizedAccessException);
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            TryDeleteRoot(parent);
        }
    }

    /// <summary>A sweep that fails is logged, and the worker sweeps again after the interval.</summary>
    [SkippableFact]
    public async Task ExecuteAsync_AfterAFailedSweep_SweepsAgainAfterTheInterval()
    {
        Skip.If(
            OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess,
            "Taking the permissions from a directory needs Unix file modes and a user other than root.");

        var parent = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "root");
        var expired = CreateMirror(root, "expired", DateTime.UtcNow.AddDays(-9));
        Directory.CreateDirectory(Path.Combine(root, "workspaces"));
        var logger = new RecordingLogger();
        var clock = new FakeTimeProvider();
        var worker = CreateWorker(root, clock, cleanupIntervalMinutes: 60, logger);
        File.SetUnixFileMode(parent, UnixFileMode.None);

        try
        {
            await worker.StartAsync(CancellationToken.None);
            await WaitUntilAsync(() => logger.Entries.Any(entry => entry.Level == LogLevel.Warning));
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.True(Directory.Exists(expired));

            clock.Advance(TimeSpan.FromMinutes(60));
            await WaitUntilAsync(() => !Directory.Exists(expired));
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
            TryDeleteRoot(parent);
        }
    }

    /// <summary>A host that has prepared no workspace has no workspace root, and the sweep does not create one.</summary>
    [Fact]
    public async Task SweepOnceAsync_LeavesAMissingWorkspaceRootUncreated()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        var worker = CreateWorker(root, new FakeTimeProvider(), cleanupIntervalMinutes: 60);

        await worker.SweepOnceAsync(CancellationToken.None);

        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void AddReviewWorkspaceCleanupWorker_RegistersTheWorkerAsAHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<ReviewWorkspaceOptions>();
        services.AddSingleton<ReviewWorkspaceCleanupService>();

        services.AddReviewWorkspaceCleanupWorker();

        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is ReviewWorkspaceCleanupWorker);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(24 * 60 + 1)]
    public void CleanupIntervalMinutes_OutsideTheAcceptedRange_FailsValidation(int minutes)
    {
        var options = new ReviewWorkspaceOptions { CleanupIntervalMinutes = minutes };

        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        var valid = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options,
            new System.ComponentModel.DataAnnotations.ValidationContext(options),
            results,
            validateAllProperties: true);

        Assert.False(valid);
        Assert.Contains(results, result => result.MemberNames.Contains(nameof(ReviewWorkspaceOptions.CleanupIntervalMinutes)));
    }

    private static ReviewWorkspaceCleanupWorker CreateWorker(
        string root,
        TimeProvider clock,
        int cleanupIntervalMinutes,
        ILogger<ReviewWorkspaceCleanupWorker>? logger = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(
            new ReviewWorkspaceOptions
            {
                RootPath = root,
                MirrorRetentionDays = 7,
                CleanupIntervalMinutes = cleanupIntervalMinutes,
            });
        return new ReviewWorkspaceCleanupWorker(
            new ReviewWorkspaceCleanupService(options, NullLogger<ReviewWorkspaceCleanupService>.Instance),
            options,
            clock,
            logger ?? NullLogger<ReviewWorkspaceCleanupWorker>.Instance);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(20);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "mirrors"));
        Directory.CreateDirectory(Path.Combine(root, "workspaces"));
        return root;
    }

    private static string CreateMirror(string root, string name, DateTime lastWriteTimeUtc)
    {
        var mirror = Path.Combine(root, "mirrors", name);
        var packDirectory = Path.Combine(mirror, "objects", "pack");
        Directory.CreateDirectory(packDirectory);
        File.WriteAllText(Path.Combine(packDirectory, "pack-1.pack"), new string('x', 512));
        Directory.SetLastWriteTimeUtc(mirror, lastWriteTimeUtc);
        return mirror;
    }

    /// <summary>Records the level and exception of every log entry.</summary>
    private sealed class RecordingLogger : ILogger<ReviewWorkspaceCleanupWorker>
    {
        private readonly List<(LogLevel Level, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, Exception? Exception)> Entries
        {
            get
            {
                lock (this._entries)
                {
                    return [.. this._entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (this._entries)
            {
                this._entries.Add((logLevel, exception));
            }
        }
    }

    private static void TryDeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }
}
