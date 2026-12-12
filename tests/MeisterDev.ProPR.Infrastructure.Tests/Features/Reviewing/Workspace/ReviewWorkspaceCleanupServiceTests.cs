// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.ComponentModel.DataAnnotations;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Workspace;

public sealed class ReviewWorkspaceCleanupServiceTests
{
    [Fact]
    public async Task RunCleanupAsync_DeletesReleasedExpiredWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var workspacesRoot = Path.Combine(root, "workspaces");
        Directory.CreateDirectory(workspacesRoot);
        var expiredWorkspace = Path.Combine(workspacesRoot, "expired");
        Directory.CreateDirectory(expiredWorkspace);
        Directory.SetLastWriteTimeUtc(expiredWorkspace, DateTime.UtcNow.AddHours(-4));

        var sut = new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = root, RetentionMinutes = 1 }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.False(Directory.Exists(expiredWorkspace));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    /// <summary>
    ///     Mirror sizes are measured with a cache now, keyed on each directory's own timestamp, so a sweep
    ///     has to keep working after the first one has populated it — including for mirrors that appeared,
    ///     grew or were removed in between.
    /// </summary>
    [Fact]
    public async Task RunCleanupAsync_RepeatedSweeps_KeepMeasuringAChangingMirrorSet()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        var mirrorsRoot = Path.Combine(root, "mirrors");
        var packDirectory = Path.Combine(mirrorsRoot, "mirror-a", "objects", "pack");
        Directory.CreateDirectory(packDirectory);
        await File.WriteAllTextAsync(Path.Combine(packDirectory, "pack-1.pack"), new string('x', 512));

        var workspacesRoot = Path.Combine(root, "workspaces");
        Directory.CreateDirectory(workspacesRoot);

        var sut = new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = root, RetentionMinutes = 1 }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);

            // A second mirror, another packfile in the first, and one expired workspace: the sweep after
            // this has to see all three.
            await File.WriteAllTextAsync(Path.Combine(packDirectory, "pack-2.pack"), new string('x', 512));
            Directory.CreateDirectory(Path.Combine(mirrorsRoot, "mirror-b"));
            var expiredWorkspace = Path.Combine(workspacesRoot, "expired");
            Directory.CreateDirectory(expiredWorkspace);
            Directory.SetLastWriteTimeUtc(expiredWorkspace, DateTime.UtcNow.AddHours(-4));

            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.False(Directory.Exists(expiredWorkspace));
            Assert.True(Directory.Exists(packDirectory));

            // A mirror that disappears between sweeps is measured no more and fails nothing.
            Directory.Delete(Path.Combine(mirrorsRoot, "mirror-b"), true);
            await sut.RunCleanupAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    /// <summary>
    ///     A mirror nobody has fetched into within the retention period is removed even though the cache is
    ///     far inside its size budget, which the size rule alone would never do.
    /// </summary>
    [Fact]
    public async Task RunCleanupAsync_DeletesAMirrorOlderThanTheRetentionPeriod()
    {
        var root = CreateRoot();
        var mirror = CreateMirror(root, "stale", DateTime.UtcNow.AddDays(-9));

        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.False(Directory.Exists(mirror));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    [Fact]
    public async Task RunCleanupAsync_KeepsAMirrorYoungerThanTheRetentionPeriod()
    {
        var root = CreateRoot();
        var mirror = CreateMirror(root, "recent", DateTime.UtcNow.AddDays(-2));

        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.True(Directory.Exists(mirror));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    // A review is reading the mirror, and removing it would fail that review with a git error naming a
    // repository that is gone. The sweep after the review releases it weighs its age again.
    [Fact]
    public async Task RunCleanupAsync_KeepsAnOldMirrorARunningReviewHolds()
    {
        var root = CreateRoot();
        var mirror = CreateMirror(root, "held", DateTime.UtcNow.AddDays(-9));

        var sut = CreateService(root, mirrorRetentionDays: 7);
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.NewGuid(),
            "workspace-key",
            mirror,
            Path.Combine(root, "workspaces", "active", "source"),
            "head-sha",
            "base-sha",
            "merge-base",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Active");

        try
        {
            sut.RegisterLease(lease);
            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.True(Directory.Exists(mirror));
        }
        finally
        {
            sut.ReleaseLease(lease);
            TryDeleteRoot(root);
        }
    }

    /// <summary>
    ///     A preparation holds its mirror before its lease does. A sweep during the preparation keeps the expired
    ///     mirror, and the sweep after the hold ended removes it.
    /// </summary>
    [Fact]
    public async Task RunCleanupAsync_KeepsAnExpiredMirrorWhileAPreparationHoldsIt()
    {
        var root = CreateRoot();
        var mirror = CreateMirror(root, "preparing", DateTime.UtcNow.AddDays(-9));
        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            using (sut.HoldForPreparation(mirror))
            {
                await sut.RunCleanupAsync(CancellationToken.None);
                Assert.True(Directory.Exists(mirror));
            }

            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.False(Directory.Exists(mirror));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    /// <summary>
    ///     A preparation holds its workspace before it creates the checkout. A checkout that takes longer than the
    ///     retention of released workspaces stays while the preparation holds it.
    /// </summary>
    [Fact]
    public async Task RunCleanupAsync_KeepsAnExpiredWorkspaceWhileAPreparationHoldsIt()
    {
        var root = CreateRoot();
        var workspace = Path.Combine(root, "workspaces", "preparing");
        Directory.CreateDirectory(Path.Combine(workspace, "source"));
        Directory.SetLastWriteTimeUtc(workspace, DateTime.UtcNow.AddHours(-1));
        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            using (sut.HoldForPreparation(workspace))
            {
                await sut.RunCleanupAsync(CancellationToken.None);
                Assert.True(Directory.Exists(workspace));
            }

            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.False(Directory.Exists(workspace));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    /// <summary>A relative workspace root names the same mirror for the hold and for the sweep.</summary>
    [Fact]
    public async Task RunCleanupAsync_UnderARelativeRoot_KeepsAHeldMirror()
    {
        var root = CreateRoot();
        var relativeRoot = Path.GetRelativePath(Environment.CurrentDirectory, root);
        CreateMirror(root, "preparing", DateTime.UtcNow.AddDays(-9));
        var sut = CreateService(relativeRoot, mirrorRetentionDays: 7);

        try
        {
            using (sut.HoldForPreparation(Path.Combine(relativeRoot, "mirrors", "preparing")))
            {
                await sut.RunCleanupAsync(CancellationToken.None);
                Assert.True(Directory.Exists(Path.Combine(root, "mirrors", "preparing")));
            }
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    [Fact]
    public async Task RunCleanupAsync_DeletesTheExpiredMirrorItMovedOutOfTheMirrorsDirectory()
    {
        var root = CreateRoot();
        var mirror = CreateMirror(root, "stale", DateTime.UtcNow.AddDays(-9));
        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.False(Directory.Exists(mirror));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, ReviewWorkspaceCleanupService.RemovedDirectoryName)));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    [Fact]
    public async Task RunCleanupAsync_DeletesARemovedMirrorThatAnEarlierSweepLeft()
    {
        var root = CreateRoot();
        var leftover = Path.Combine(root, ReviewWorkspaceCleanupService.RemovedDirectoryName, "leftover");
        Directory.CreateDirectory(Path.Combine(leftover, "objects"));
        await File.WriteAllTextAsync(Path.Combine(leftover, "objects", "pack-1.pack"), "x");
        var sut = CreateService(root, mirrorRetentionDays: 7);

        try
        {
            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.False(Directory.Exists(leftover));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    // Git writes the files of a checkout in place, which leaves the write time of their directory as it was.
    [Fact]
    public async Task RunCleanupAsync_AfterAPreparation_MeasuresTheFilesThatGrewDuringIt()
    {
        const int megabyte = 1024 * 1024;
        var root = CreateRoot();
        var checkout = CreateCheckout(root, "prepared", megabyte, DateTime.UtcNow.AddMinutes(-20));
        var sut = new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = root, MaxCacheSizeMegabytes = 128 }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);

        try
        {
            using (sut.HoldForPreparation(checkout))
            {
                await sut.RunCleanupAsync(CancellationToken.None);
                SetLength(Assert.Single(Directory.EnumerateFiles(checkout, "*", SearchOption.AllDirectories)), 200 * megabyte);
            }

            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.False(Directory.Exists(checkout));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    // The mirror has 60 MB and the checkouts have 40, 40, 20 and 1 MB, which exceeds the budget of 128 MB.
    [Fact]
    public async Task RunCleanupAsync_AboveTheBudget_RemovesTheLeastRecentlyUsedIdleCheckoutsBeforeAMirror()
    {
        const int megabyte = 1024 * 1024;
        var root = CreateRoot();
        var mirror = CreateMirror(root, "mirror", DateTime.UtcNow.AddDays(-3));
        SetLength(Path.Combine(mirror, "objects", "pack", "pack-1.pack"), 60 * megabyte);
        Directory.SetLastWriteTimeUtc(mirror, DateTime.UtcNow.AddDays(-3));
        var oldest = CreateCheckout(root, "oldest", 40 * megabyte, DateTime.UtcNow.AddMinutes(-40));
        var held = CreateCheckout(root, "held", 40 * megabyte, DateTime.UtcNow.AddMinutes(-30));
        var prepared = CreateCheckout(root, "prepared", 20 * megabyte, DateTime.UtcNow.AddMinutes(-20));
        var recent = CreateCheckout(root, "recent", 1 * megabyte, DateTime.UtcNow.AddMinutes(-10));
        Directory.CreateSymbolicLink(Path.Combine(recent, "source", "link"), root);
        Directory.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddMinutes(-10));
        var sut = new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = root, MaxCacheSizeMegabytes = 128 }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.Empty, "held", mirror, Path.Combine(held, "source"), "head", "head", "head", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Active");

        try
        {
            sut.RegisterLease(lease);
            using (sut.HoldForPreparation(prepared))
            {
                await sut.RunCleanupAsync(CancellationToken.None);
            }

            Assert.Equal(
                (false, true, true, true, true),
                (Directory.Exists(oldest), Directory.Exists(held), Directory.Exists(prepared), Directory.Exists(recent), Directory.Exists(mirror)));

            // The checkout of the reader grew, so the total exceeds the budget with the other checkouts removed.
            SetLength(Path.Combine(held, "source", "more.dat"), 60 * megabyte);
            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.Equal(
                (true, false, false, true),
                (Directory.Exists(held), Directory.Exists(prepared), Directory.Exists(recent), Directory.Exists(mirror)));

            // Without a reader, the checkout goes before the mirror, although the mirror was used earlier.
            sut.ReleaseLease(lease);
            await sut.RunCleanupAsync(CancellationToken.None);

            Assert.Equal((false, true), (Directory.Exists(held), Directory.Exists(mirror)));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public void MirrorRetentionDays_OutsideItsRange_FailsValidation(int days)
    {
        var options = new ReviewWorkspaceOptions { MirrorRetentionDays = days };
        var results = new List<ValidationResult>();

        var valid = Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);

        Assert.False(valid);
        Assert.Contains(results, result => result.MemberNames.Contains(nameof(ReviewWorkspaceOptions.MirrorRetentionDays)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(365)]
    public void MirrorRetentionDays_InsideItsRange_PassesValidation(int days)
    {
        var options = new ReviewWorkspaceOptions { MirrorRetentionDays = days };
        var results = new List<ValidationResult>();

        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);

        Assert.DoesNotContain(results, result => result.MemberNames.Contains(nameof(ReviewWorkspaceOptions.MirrorRetentionDays)));
    }

    [Fact]
    public async Task RunCleanupAsync_DoesNotDeleteReferencedWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(root, "workspaces", "active");
        var headPath = Path.Combine(workspaceRoot, "source");
        Directory.CreateDirectory(headPath);
        Directory.SetLastWriteTimeUtc(workspaceRoot, DateTime.UtcNow.AddHours(-4));

        var sut = new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions { RootPath = root, RetentionMinutes = 1 }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.NewGuid(),
            "workspace-key",
            Path.Combine(root, "mirrors", "mirror"),
            headPath,
            "head-sha",
            "base-sha",
            "merge-base",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Active");

        try
        {
            sut.RegisterLease(lease);
            await sut.RunCleanupAsync(CancellationToken.None);
            Assert.True(Directory.Exists(workspaceRoot));
        }
        finally
        {
            sut.ReleaseLease(lease);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    // git writes temporary files into a mirror while it fetches and removes them when the fetch ends. A sweep
    // during the fetch of another review can therefore list a file that is removed before its size is read.
    [Fact]
    public void SumFileBytes_CountsAFileRemovedAfterTheListingAsZero()
    {
        var root = CreateRoot();
        var present = Path.Combine(root, "mirrors", "pack-1.pack");
        File.WriteAllText(present, new string('x', 512));
        var removedPath = Path.Combine(root, "mirrors", "tmp_pack_removed");
        File.WriteAllText(removedPath, new string('x', 256));
        var removed = new FileInfo(removedPath);
        File.Delete(removedPath);

        try
        {
            Assert.Equal(512, ReviewWorkspaceCleanupService.SumFileBytes([new FileInfo(present), removed]));
        }
        finally
        {
            TryDeleteRoot(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "review-workspace-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "mirrors"));
        Directory.CreateDirectory(Path.Combine(root, "workspaces"));
        return root;
    }

    /// <summary>
    ///     A mirror directory holding one packfile, dated as a fetch of that age would have left it.
    /// </summary>
    /// <param name="root">The workspace root.</param>
    /// <param name="name">The mirror directory's name.</param>
    /// <param name="lastWriteTimeUtc">When the last fetch into it wrote.</param>
    private static string CreateMirror(string root, string name, DateTime lastWriteTimeUtc)
    {
        var mirror = Path.Combine(root, "mirrors", name);
        var packDirectory = Path.Combine(mirror, "objects", "pack");
        Directory.CreateDirectory(packDirectory);
        File.WriteAllText(Path.Combine(packDirectory, "pack-1.pack"), new string('x', 512));
        Directory.SetLastWriteTimeUtc(mirror, lastWriteTimeUtc);
        return mirror;
    }

    private static string CreateCheckout(string root, string name, int bytes, DateTime lastUseUtc)
    {
        var checkout = Path.Combine(root, ReviewWorkspaceCleanupService.CheckoutsDirectoryName, name);
        Directory.CreateDirectory(Path.Combine(checkout, "source"));
        SetLength(Path.Combine(checkout, "source", "bulk.dat"), bytes);
        Directory.SetLastWriteTimeUtc(checkout, lastUseUtc);
        return checkout;
    }

    /// <summary>Writes a sparse file, which has the size and occupies no space on the disk.</summary>
    private static void SetLength(string path, int bytes)
    {
        using var file = File.OpenWrite(path);
        file.SetLength(bytes);
    }

    private static ReviewWorkspaceCleanupService CreateService(string root, int mirrorRetentionDays)
    {
        return new ReviewWorkspaceCleanupService(
            Microsoft.Extensions.Options.Options.Create(
                new ReviewWorkspaceOptions
                {
                    RootPath = root,
                    RetentionMinutes = 1,
                    MirrorRetentionDays = mirrorRetentionDays,
                }),
            NullLogger<ReviewWorkspaceCleanupService>.Instance);
    }

    private static void TryDeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }
}
