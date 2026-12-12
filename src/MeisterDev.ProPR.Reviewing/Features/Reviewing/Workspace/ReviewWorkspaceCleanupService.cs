// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;

internal sealed class ReviewWorkspaceCleanupService(
    IOptions<ReviewWorkspaceOptions> options,
    ILogger<ReviewWorkspaceCleanupService> logger)
{
    /// <summary>The directory under the workspace root that holds removed mirrors and workspaces until they are deleted.</summary>
    internal const string RemovedDirectoryName = "removed";

    /// <summary>The directory under the workspace root that holds the checkouts of single commits that several readers share.</summary>
    internal const string CheckoutsDirectoryName = "checkouts";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _mirrorReferenceCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _preparationHolds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _workspaceReferenceCounts = new(StringComparer.Ordinal);
    private readonly Lock _sizeCacheLock = new();
    private readonly Dictionary<string, DirectoryFileBytes> _directoryFileBytes = new(StringComparer.Ordinal);
    private int _sweepInProgress;

    public string RootPath => options.Value.RootPath;

    public void RegisterLease(ReviewRepositoryWorkspaceLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        lock (this._lock)
        {
            Increment(this._mirrorReferenceCounts, Path.GetFullPath(lease.MirrorPath));
            Increment(this._workspaceReferenceCounts, GetWorkspaceRoot(lease));
        }
    }

    public void ReleaseLease(ReviewRepositoryWorkspaceLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        lock (this._lock)
        {
            Decrement(this._mirrorReferenceCounts, Path.GetFullPath(lease.MirrorPath));
            Decrement(this._workspaceReferenceCounts, GetWorkspaceRoot(lease));
        }
    }

    /// <summary>
    ///     True while any review still holds a lease on this mirror. Callers that need the mirror to
    ///     themselves — repacking it, for instance — have to see this false before they start.
    /// </summary>
    public bool IsMirrorReferenced(string mirrorPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mirrorPath);

        lock (this._lock)
        {
            return IsReferenced(this._mirrorReferenceCounts, Path.GetFullPath(mirrorPath));
        }
    }

    /// <summary>
    ///     Counts a mirror or a workspace directory as held by a preparation until the returned handle is disposed. A
    ///     preparation holds its mirror and its workspace before it fetches into the mirror or creates the workspace,
    ///     and releases the holds after its lease holds both, so a sweep that runs during the preparation leaves them
    ///     in place.
    /// </summary>
    /// <remarks>
    ///     <see cref="IsMirrorReferenced" /> does not count this hold. The preparation itself asks it whether a running
    ///     review uses the mirror before it repacks or removes the mirror.
    /// </remarks>
    public IDisposable HoldForPreparation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        lock (this._lock)
        {
            Increment(this._preparationHolds, fullPath);
        }

        return new PreparationHold(this, fullPath);
    }

    /// <summary>Records the use of a shared checkout, so its retention period starts again.</summary>
    public void MarkUsed(string checkoutPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkoutPath);

        try
        {
            Directory.SetLastWriteTimeUtc(checkoutPath, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The sweep then removes the checkout earlier, and the next reader writes it again.
            logger.LogDebug(ex, "Could not record the use of the checkout {Path}.", checkoutPath);
        }
    }

    public Task RunCleanupAsync(CancellationToken ct)
    {
        logger.LogDebug("Review workspace cleanup requested for root {RootPath}.", options.Value.RootPath);

        Directory.CreateDirectory(this.RootPath);

        // Cleanup runs on every workspace preparation and is not required to run on any particular one, so a
        // caller that arrives while a sweep is in flight returns without starting a second. That also keeps
        // two sweeps from walking and deleting the same directories at the same time.
        if (Interlocked.CompareExchange(ref this._sweepInProgress, 1, 0) == 1)
        {
            return Task.CompletedTask;
        }

        try
        {
            this.LogReferenceCounts();
            this.DeleteRemovedDirectories();
            this.CleanupReleasedWorkspaces("workspaces", options.Value.RetentionMinutes);
            this.CleanupReleasedWorkspaces(CheckoutsDirectoryName, options.Value.CheckoutRetentionMinutes);
            this.CleanupCache();
        }
        catch (Exception ex)
        {
            // The sweep removes what earlier reviews left behind, and the preparation that triggered it does not
            // need it. A failed sweep is therefore logged and does not fail that preparation. The next
            // preparation runs the sweep again.
            logger.LogWarning(ex, "The review workspace cleanup under {RootPath} failed.", options.Value.RootPath);
        }
        finally
        {
            Interlocked.Exchange(ref this._sweepInProgress, 0);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     How many mirrors and workspaces are currently leased. On an instance whose review queue has
    ///     drained both return to zero; a count that stays above zero on an idle instance is a leaked lease,
    ///     which pins its mirror and checkout against cleanup until the process restarts.
    /// </summary>
    private void LogReferenceCounts()
    {
        if (!logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        int mirrorCount;
        int workspaceCount;
        lock (this._lock)
        {
            mirrorCount = this._mirrorReferenceCounts.Count;
            workspaceCount = this._workspaceReferenceCounts.Count;
        }

        logger.LogDebug(
            "Review workspace leases held: {MirrorCount} mirror(s), {WorkspaceCount} workspace(s).",
            mirrorCount,
            workspaceCount);
    }

    private void CleanupReleasedWorkspaces(string directoryName, int retentionMinutes)
    {
        var workspacesRoot = Path.Combine(this.RootPath, directoryName);
        if (!Directory.Exists(workspacesRoot))
        {
            return;
        }

        var cutoff = DateTime.UtcNow.AddMinutes(-Math.Max(1, retentionMinutes));
        foreach (var workspaceDirectory in Directory.EnumerateDirectories(workspacesRoot))
        {
            this.TryRemoveUnusedDirectory(workspaceDirectory, this._workspaceReferenceCounts, cutoff);
        }
    }

    /// <summary>
    ///     Removes the mirrors that passed their retention period, and then shared checkouts and mirrors until their total
    ///     size is within the budget.
    /// </summary>
    /// <remarks>
    ///     Every fetch writes into the mirror directory, so its last write time is when a review last used
    ///     it. The age rule removes a mirror nobody has fetched into within the retention period whatever the
    ///     cache holds in total. The size rule removes the least recently used checkouts first, because a reader can write a
    ///     checkout again from its mirror without another transfer, and then the least recently used mirrors. Both rules skip
    ///     what a running review or another reader holds, and the next sweep weighs it again after its release.
    /// </remarks>
    private void CleanupCache()
    {
        var budgetBytes = Math.Max(128, options.Value.MaxCacheSizeMegabytes) * 1024L * 1024L;
        var retentionCutoff = DateTime.UtcNow.AddDays(-Math.Max(1, options.Value.MirrorRetentionDays));
        var measured = new HashSet<string>(StringComparer.Ordinal);
        var checkouts = this.MeasureEntries(CheckoutsDirectoryName, this._workspaceReferenceCounts, measured);
        var mirrors = this.MeasureEntries("mirrors", this._mirrorReferenceCounts, measured);
        this.ForgetUnmeasuredDirectories(measured);

        var kept = new List<CacheEntry>(checkouts);
        foreach (var mirror in mirrors)
        {
            if (mirror.LastWriteTimeUtc > retentionCutoff ||
                !this.TryRemoveUnusedDirectory(mirror.Directory.FullName, mirror.References, retentionCutoff))
            {
                kept.Add(mirror);
                continue;
            }

            logger.LogInformation(
                "Removed mirror {MirrorPath}: the last fetch into it was at {LastWriteTimeUtc} and the retention period has passed.",
                mirror.Directory.FullName,
                mirror.LastWriteTimeUtc);
        }

        var totalBytes = kept.Sum(entry => entry.SizeBytes);
        foreach (var entry in kept)
        {
            if (totalBytes <= budgetBytes)
            {
                return;
            }

            // A directory that was used after it was measured is no longer the least recently used one.
            if (this.TryRemoveUnusedDirectory(entry.Directory.FullName, entry.References, entry.LastWriteTimeUtc))
            {
                totalBytes -= entry.SizeBytes;
            }
        }
    }

    /// <summary>Measures the directories of one kind and returns them with the least recently used one first.</summary>
    private List<CacheEntry> MeasureEntries(string directoryName, Dictionary<string, int> references, HashSet<string> measured)
    {
        // Git writes the files of a checkout in place, so the size of a file can still change while a preparation runs.
        var isCheckout = directoryName == CheckoutsDirectoryName;
        var root = new DirectoryInfo(Path.Combine(this.RootPath, directoryName));
        return root.Exists
            ?
            [
                .. root.EnumerateDirectories()
                    .Select(directory =>
                        new CacheEntry(
                            directory,
                            references,
                            this.GetDirectorySize(directory.FullName, measured, !isCheckout || !this.IsHeldForPreparation(directory.FullName)),
                            directory.LastWriteTimeUtc))
                    .OrderBy(entry => entry.LastWriteTimeUtc),
            ]
            : [];
    }

    /// <summary>
    ///     Moves a mirror or a workspace directory that no review holds and that nothing wrote into after
    ///     <paramref name="notWrittenAfter" /> to the removed directory, and deletes it there.
    /// </summary>
    /// <remarks>
    ///     The checks and the move run under the lock that <see cref="HoldForPreparation" /> and
    ///     <see cref="RegisterLease" /> take. A preparation that holds the directory before the checks keeps it; a
    ///     preparation that holds it after the move finds no directory and creates a new one. The write time is read
    ///     again under the lock, so a directory that a review used after the sweep read its age stays. The deletion runs
    ///     outside the lock, and <see cref="DeleteRemovedDirectories" /> deletes in a later sweep what it left.
    /// </remarks>
    /// <returns>Whether the directory was moved out of its place.</returns>
    private bool TryRemoveUnusedDirectory(string path, Dictionary<string, int> references, DateTime notWrittenAfter)
    {
        var fullPath = Path.GetFullPath(path);
        var removedPath = Path.Combine(Path.GetFullPath(this.RootPath), RemovedDirectoryName, Guid.NewGuid().ToString("N"));
        lock (this._lock)
        {
            if (IsReferenced(references, fullPath) || IsReferenced(this._preparationHolds, fullPath))
            {
                return false;
            }

            try
            {
                if (!Directory.Exists(fullPath) || Directory.GetLastWriteTimeUtc(fullPath) > notWrittenAfter)
                {
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(removedPath)!);
                Directory.Move(fullPath, removedPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove {Path}; the next sweep tries again.", fullPath);
                return false;
            }
        }

        this.TryDeleteRemoved(removedPath);
        return true;
    }

    /// <summary>Deletes the removed directories that an earlier sweep could not delete.</summary>
    private void DeleteRemovedDirectories()
    {
        var removedRoot = Path.Combine(this.RootPath, RemovedDirectoryName);
        if (!Directory.Exists(removedRoot))
        {
            return;
        }

        foreach (var removed in Directory.EnumerateDirectories(removedRoot))
        {
            this.TryDeleteRemoved(removed);
        }
    }

    private void TryDeleteRemoved(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete the removed directory {Path}; the next sweep tries again.", path);
        }
    }

    /// <summary>
    ///     A directory's total size, with the per-file <c>stat</c> calls remembered per directory and repeated
    ///     only for directories whose own timestamp moved since the last sweep.
    /// </summary>
    /// <remarks>
    ///     Measuring every file in every mirror on every workspace preparation made preparation cost grow
    ///     with the size of the cache: a mirror accumulates a packfile per fetch, and the walk was paid even
    ///     when the cache was far below its budget. Directory timestamps move when entries are added or
    ///     removed, so a fetch re-measures the pack directory it wrote to and nothing else. A file whose
    ///     content is rewritten in place without its directory changing keeps its previous size here, which
    ///     is acceptable for a cache-budget decision: git's object files are written once and never edited,
    ///     and the files that are rewritten (refs, FETCH_HEAD) are negligible next to a budget in megabytes.
    /// </remarks>
    private long GetDirectorySize(string path, HashSet<string> measured, bool remember)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            return 0;
        }

        // The same spelling the cache is keyed by, so a directory measured now is never pruned as unseen.
        measured.Add(directory.FullName);

        long totalBytes = 0;
        try
        {
            // A checkout can hold symbolic links to directories. Their targets occupy no space in the checkout.
            foreach (var subdirectory in directory.EnumerateDirectories().Where(entry => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                totalBytes += this.GetDirectorySize(subdirectory.FullName, measured, remember);
            }

            totalBytes += this.GetFileBytes(directory, remember);
        }
        catch (DirectoryNotFoundException)
        {
            // Another sweep or a dispose removed the directory while it was being measured. Whatever is
            // gone is no longer occupying the cache budget.
        }

        return totalBytes;
    }

    private bool IsHeldForPreparation(string path)
    {
        lock (this._lock)
        {
            return IsReferenced(this._preparationHolds, Path.GetFullPath(path));
        }
    }

    private long GetFileBytes(DirectoryInfo directory, bool remember)
    {
        var lastWriteTimeUtc = directory.LastWriteTimeUtc;
        lock (this._sizeCacheLock)
        {
            if (this._directoryFileBytes.TryGetValue(directory.FullName, out var cached)
                && cached.LastWriteTimeUtc == lastWriteTimeUtc)
            {
                return cached.Bytes;
            }
        }

        var bytes = SumFileBytes(directory.EnumerateFiles());
        if (!remember)
        {
            return bytes;
        }

        lock (this._sizeCacheLock)
        {
            this._directoryFileBytes[directory.FullName] = new DirectoryFileBytes(lastWriteTimeUtc, bytes);
        }

        return bytes;
    }

    /// <summary>Returns the sum of the file sizes. A file that no longer exists when its size is read counts as zero.</summary>
    /// <param name="files">The files of one directory, as listed.</param>
    /// <remarks>
    ///     While git fetches into a mirror, it writes temporary files there and renames or removes them when the
    ///     fetch ends. A sweep that measures the mirror during the fetch of another review can therefore list a
    ///     file that is gone when its size is read. The removal changes the timestamp of the directory, so the
    ///     next sweep measures the directory again.
    /// </remarks>
    internal static long SumFileBytes(IEnumerable<FileInfo> files)
    {
        long bytes = 0;
        foreach (var file in files)
        {
            try
            {
                bytes += file.Length;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // The file was renamed or removed between the listing and the read of its size. Any other error ends
                // the sweep, which logs it, so the cache keeps no size that leaves out a file that exists.
            }
        }

        return bytes;
    }

    /// <summary>Drops cache entries for directories that no longer exist, so a deleted mirror is not remembered.</summary>
    private void ForgetUnmeasuredDirectories(HashSet<string> measured)
    {
        lock (this._sizeCacheLock)
        {
            foreach (var path in this._directoryFileBytes.Keys.Where(path => !measured.Contains(path)).ToList())
            {
                this._directoryFileBytes.Remove(path);
            }
        }
    }

    private static string GetWorkspaceRoot(ReviewRepositoryWorkspaceLease lease)
    {
        return Path.GetFullPath(Path.GetDirectoryName(lease.HeadWorkspacePath) ?? lease.HeadWorkspacePath);
    }

    private static void Increment(IDictionary<string, int> lookup, string key)
    {
        lookup[key] = lookup.TryGetValue(key, out var current) ? current + 1 : 1;
    }

    private static void Decrement(IDictionary<string, int> lookup, string key)
    {
        if (!lookup.TryGetValue(key, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            lookup.Remove(key);
            return;
        }

        lookup[key] = current - 1;
    }

    private static bool IsReferenced(IReadOnlyDictionary<string, int> lookup, string key)
    {
        return lookup.TryGetValue(key, out var count) && count > 0;
    }

    /// <summary>A hold of a preparation, which <see cref="HoldForPreparation" /> counts until it is disposed once.</summary>
    private sealed class PreparationHold(ReviewWorkspaceCleanupService owner, string fullPath) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._released, 1) == 1)
            {
                return;
            }

            lock (owner._lock)
            {
                Decrement(owner._preparationHolds, fullPath);
            }
        }
    }

    private sealed record CacheEntry(DirectoryInfo Directory, Dictionary<string, int> References, long SizeBytes, DateTime LastWriteTimeUtc);

    private sealed record DirectoryFileBytes(DateTime LastWriteTimeUtc, long Bytes);
}
