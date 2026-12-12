// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using System.Text;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>
///     Stores the temporary copies of the PR view in PostgreSQL, with the content encrypted under the purpose
///     <see cref="Purpose" />.
/// </summary>
/// <remarks>
///     Every change of a copy runs in a transaction under an advisory lock on the key of the copy, so two instances that
///     claim the same copy at the same time create it once and hand out its lease once, and the purge never deletes a copy
///     while a claim or a completion works on it. The parts follow their copy through the cascading foreign key. A part
///     counts as read at the time its lease began. The size limits count the content in plain text: a copy holds at most
///     <see cref="PullRequestViewCopyOptions.MaxCopyBytes" /> and a diff at most
///     <see cref="PullRequestViewCopyOptions.MaxDiffBytes" />; a part above a limit keeps its read time without content.
/// </remarks>
public sealed class PullRequestViewCopyStore(
    IDbContextFactory<MeisterProPRDbContext> contexts,
    ISecretProtectionCodec codec,
    TimeProvider clock,
    IOptions<PullRequestViewCopyOptions>? options = null) : IPullRequestViewCopyStore
{
    /// <summary>The purpose under which the content of a copy is encrypted.</summary>
    public const string Purpose = "pull-request-view-copy";

    private readonly PullRequestViewCopyOptions _options = options?.Value ?? new PullRequestViewCopyOptions();

    /// <inheritdoc />
    public async Task<PullRequestViewCopyClaim> ClaimAsync(
        PullRequestViewCopyKey key,
        PullRequestViewCopyPart part,
        DateTimeOffset staleBefore,
        bool withContent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(part);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(db, key, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var copy = await FindAsync(db, key, ct).ConfigureAwait(false) ?? Create(db, key, now);
        this.Viewed(copy, now);

        var stored = await Part(db.PullRequestViewCopyParts.AsNoTracking(), copy.Id, part).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var current = stored is not null && stored.ReadAt >= staleBefore && (copy.ForcedAt is null || stored.ReadAt >= copy.ForcedAt);

        // A part that cannot be decrypted, because its protection prefix, its encoding or its ciphertext is damaged or its
        // key is gone, counts as stale, so the request takes the lease and replaces it with a provider read.
        string? content = null;
        if (current && withContent && stored!.Content is { } encrypted && !this.TryDecrypt(encrypted, out content))
        {
            current = false;
        }

        PullRequestViewCopyClaim claim;
        if (current)
        {
            claim = new PullRequestViewCopyClaim(
                PullRequestViewCopyClaimOutcome.Current, null, content, stored!.Content is not null, stored.ReadAt, Summary(copy));
        }
        else if (copy.LeaseOwner is not null && copy.LeaseUntil > now)
        {
            claim = new PullRequestViewCopyClaim(PullRequestViewCopyClaimOutcome.Busy, null, null, false, stored?.ReadAt, Summary(copy));
        }
        else
        {
            copy.LeaseOwner = Guid.NewGuid();
            copy.LeaseUntil = now + PullRequestViewCopyOptions.LeaseDuration;
            claim = new PullRequestViewCopyClaim(PullRequestViewCopyClaimOutcome.Leased, copy.LeaseOwner, null, false, stored?.ReadAt, Summary(copy));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return claim;
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(
        PullRequestViewCopyKey key,
        Guid leaseOwner,
        PullRequestViewCopyPart part,
        PullRequestViewCopyWrite write,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(db, key, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var copy = await FindAsync(db, key, ct).ConfigureAwait(false);
        if (copy is null || copy.LeaseOwner != leaseOwner)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return false;
        }

        // The part counts as read when its lease began. A forced refresh during the read sets a later time, so the part
        // is stale for the refresh, which then reads the provider again.
        var readAt = copy.LeaseUntil is { } leaseUntil ? leaseUntil - PullRequestViewCopyOptions.LeaseDuration : now;

        if (write.Revision is { } revision)
        {
            // A new head or base makes the file lists, the diffs, the revision list, the commit list and the changes of the
            // commits of the earlier revision useless. When a file list finds the new revision before an overview read does,
            // the stored overview shows the earlier revision and goes as well.
            if (copy.HeadSha != revision.HeadSha || copy.BaseSha != revision.BaseSha || copy.Iteration != revision.Iteration)
            {
                var revisionKey = revision.Key;
                var dropsOverview = part.Kind != PullRequestViewCopyParts.Overview;
                var revisionParts = PullRequestViewCopyParts.OfRevision.ToList();
                await db.PullRequestViewCopyParts
                    .Where(candidate => candidate.CopyId == copy.Id &&
                                        ((revisionParts.Contains(candidate.Kind) && candidate.RevisionKey != revisionKey) ||
                                         (dropsOverview && candidate.Kind == PullRequestViewCopyParts.Overview)))
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);
            }

            copy.HeadSha = revision.HeadSha;
            copy.BaseSha = revision.BaseSha;
            copy.Iteration = revision.Iteration;
        }

        if (part.Kind == PullRequestViewCopyParts.Overview)
        {
            copy.OverviewStamp = write.OverviewStamp;
            copy.OverviewReadAt = readAt;
        }

        if (part.Kind == PullRequestViewCopyParts.Threads && write.Threads is { } threads)
        {
            copy.ThreadCount = threads.ThreadCount;
            copy.CommentCount = threads.CommentCount;
            // The provider can give the newest activity with any offset, and a timestamptz column accepts only UTC.
            copy.NewestActivityAt = threads.NewestActivityAt?.ToUniversalTime();
            copy.ThreadStamp = threads.Stamp;
            copy.ThreadsReadAt = readAt;
        }

        // The diffs of a file list replace the stored diffs of the same files in its revision and comparison, and the diffs
        // of the files of a commit those of the same files in its revision and commit. A path longer than the column is left
        // out, and the service reads its diff live.
        var diffKind = PullRequestViewCopyParts.DiffOf(part.Kind);
        var diffs = (write.Diffs ?? [])
            .Where(diff => diff.FilePath.Length is > 0 and <= PullRequestViewCopyOptions.MaxFilePathLength)
            .DistinctBy(diff => diff.FilePath, StringComparer.Ordinal)
            .ToList();
        if (diffs.Count > 0)
        {
            var paths = diffs.Select(diff => diff.FilePath).ToList();
            await db.PullRequestViewCopyParts
                .Where(candidate => candidate.CopyId == copy.Id &&
                                    candidate.Kind == diffKind &&
                                    candidate.RevisionKey == part.RevisionKey &&
                                    candidate.CompareTo == part.CompareTo &&
                                    paths.Contains(candidate.FilePath))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        var record = await Part(db.PullRequestViewCopyParts, copy.Id, part).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (record is null)
        {
            record = new PullRequestViewCopyPartRecord
            {
                Id = Guid.NewGuid(),
                CopyId = copy.Id,
                Kind = part.Kind,
                RevisionKey = part.RevisionKey,
                CompareTo = part.CompareTo,
                FilePath = part.FilePath,
            };
            db.PullRequestViewCopyParts.Add(record);
        }

        // The size limits count the content that the copy holds after this write: the other parts first, then the part
        // itself, then its diffs in the order of the listing. A part beyond a limit keeps its size without content.
        var stored = await db.PullRequestViewCopyParts
            .Where(candidate => candidate.CopyId == copy.Id && candidate.Id != record.Id && candidate.Content != null)
            .SumAsync(candidate => candidate.SizeBytes, ct)
            .ConfigureAwait(false);
        stored += this.Fill(record, write.Content, readAt, stored);
        foreach (var diff in diffs)
        {
            var diffRecord = new PullRequestViewCopyPartRecord
            {
                Id = Guid.NewGuid(),
                CopyId = copy.Id,
                Kind = diffKind,
                RevisionKey = part.RevisionKey,
                CompareTo = part.CompareTo,
                FilePath = diff.FilePath,
            };
            db.PullRequestViewCopyParts.Add(diffRecord);
            stored += this.Fill(diffRecord, diff.Content, readAt, stored);
        }

        copy.LeaseOwner = null;
        copy.LeaseUntil = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(PullRequestViewCopyKey key, Guid leaseOwner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await Matching(db, key)
            .Where(copy => copy.LeaseOwner == leaseOwner)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(copy => copy.LeaseOwner, (Guid?)null)
                    .SetProperty(copy => copy.LeaseUntil, (DateTimeOffset?)null),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PullRequestViewCopySummary?> ReadSummaryAsync(PullRequestViewCopyKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var copy = await Matching(db, key).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return copy is null ? null : Summary(copy);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> ForceAsync(PullRequestViewCopyKey key, DateTimeOffset notBefore, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(db, key, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var copy = await FindAsync(db, key, ct).ConfigureAwait(false) ?? Create(db, key, now);
        this.Viewed(copy, now);
        DateTimeOffset? forced = null;
        if (copy.ForcedAt is null || copy.ForcedAt < notBefore)
        {
            copy.ForcedAt = forced = now;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return forced;
    }

    /// <inheritdoc />
    public async Task MarkStaleAsync(PullRequestViewCopyKey key, PullRequestViewCopyPart part, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(part);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(db, key, ct).ConfigureAwait(false);
        var copy = await FindAsync(db, key, ct).ConfigureAwait(false);
        if (copy is not null)
        {
            await Part(db.PullRequestViewCopyParts, copy.Id, part).ExecuteDeleteAsync(ct).ConfigureAwait(false);

            // A read that holds the lease may have read the provider before the change. Without the lease, its completion
            // stores nothing, and the next claim reads the provider again.
            copy.LeaseOwner = null;
            copy.LeaseUntil = null;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task TouchAsync(PullRequestViewCopyKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var writeBefore = now - this._options.ViewedWriteInterval;
        await Matching(db, key)
            .Where(copy => copy.LastViewedAt < writeBefore)
            .ExecuteUpdateAsync(update => update.SetProperty(copy => copy.LastViewedAt, now), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The purge deletes each copy in its own transaction under the lock of the copy and checks the condition again
    ///     under the lock. A claim that counted a view while the purge waited for the lock therefore keeps its copy.
    /// </remarks>
    public async Task<int> PurgeAsync(DateTimeOffset idleBefore, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var candidates = await Idle(db.PullRequestViewCopies, idleBefore)
            .AsNoTracking()
            .Select(copy => new { copy.ClientId, copy.ConnectionId, copy.Provider, copy.HostBaseUrl, copy.RepositoryId, copy.Number })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var deleted = 0;
        foreach (var candidate in candidates)
        {
            var key = new PullRequestViewCopyKey(
                candidate.ClientId, candidate.ConnectionId, candidate.Provider, candidate.HostBaseUrl, candidate.RepositoryId, candidate.Number);
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await LockAsync(db, key, ct).ConfigureAwait(false);
            deleted += await Idle(Matching(db, key), idleBefore).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return deleted;
    }

    // Encrypts the content into the record when it fits the size limits, and returns the size the copy holds for it.
    private long Fill(PullRequestViewCopyPartRecord record, string content, DateTimeOffset readAt, long storedElsewhere)
    {
        var size = Encoding.UTF8.GetByteCount(content);
        var fits = PullRequestViewCopyOptions.Fits(record.Kind, size, storedElsewhere);
        record.Content = fits ? codec.Protect(content, Purpose) : null;
        record.SizeBytes = size;
        record.ReadAt = readAt;
        return fits ? size : 0;
    }

    private static IQueryable<PullRequestViewCopyPartRecord> Part(
        IQueryable<PullRequestViewCopyPartRecord> parts,
        Guid copyId,
        PullRequestViewCopyPart part) =>
        parts.Where(candidate => candidate.CopyId == copyId &&
                                 candidate.Kind == part.Kind &&
                                 candidate.RevisionKey == part.RevisionKey &&
                                 candidate.CompareTo == part.CompareTo &&
                                 candidate.FilePath == part.FilePath);

    /// <summary>The key of the advisory lock that guards every change of the copy.</summary>
    internal static string LockKey(PullRequestViewCopyKey key) =>
        $"pull-request-view-copy:{key.ClientId:N}:{key.ConnectionId:N}:{(int)key.Provider}:{key.HostKey}:{key.RepositoryKey}:{key.Number}";

    private static IQueryable<PullRequestViewCopyRecord> Idle(IQueryable<PullRequestViewCopyRecord> copies, DateTimeOffset idleBefore) =>
        copies.Where(copy => copy.LastViewedAt < idleBefore || !copy.Connection!.IsActive);

    private static IQueryable<PullRequestViewCopyRecord> Matching(MeisterProPRDbContext db, PullRequestViewCopyKey key) =>
        db.PullRequestViewCopies.Where(copy => copy.ClientId == key.ClientId &&
                                               copy.ConnectionId == key.ConnectionId &&
                                               copy.Provider == key.Provider &&
                                               copy.HostBaseUrl == key.HostKey &&
                                               copy.RepositoryId == key.RepositoryKey &&
                                               copy.Number == key.Number);

    private static Task<PullRequestViewCopyRecord?> FindAsync(MeisterProPRDbContext db, PullRequestViewCopyKey key, CancellationToken ct) =>
        Matching(db, key).SingleOrDefaultAsync(ct);

    private static PullRequestViewCopyRecord Create(MeisterProPRDbContext db, PullRequestViewCopyKey key, DateTimeOffset now)
    {
        var copy = new PullRequestViewCopyRecord
        {
            Id = Guid.NewGuid(),
            ClientId = key.ClientId,
            ConnectionId = key.ConnectionId,
            Provider = key.Provider,
            HostBaseUrl = key.HostKey,
            RepositoryId = key.RepositoryKey,
            Number = key.Number,
            LastViewedAt = now,
            CreatedAt = now,
        };
        db.PullRequestViewCopies.Add(copy);
        return copy;
    }

    // The store writes every nonempty part with the protection prefix. The codec returns a value without the prefix
    // unchanged, because other stores keep plaintext from before their protection, but this store has no such parts, so
    // nonempty content without the prefix is damaged.
    private bool TryDecrypt(string stored, out string? content)
    {
        if (stored.Length > 0 && !codec.IsProtected(stored))
        {
            content = null;
            return false;
        }

        try
        {
            content = codec.Unprotect(stored, Purpose);
            return true;
        }
        // Data Protection reports a payload that is no valid Base64 as a CryptographicException that wraps the
        // FormatException of the decoder. A FormatException is caught as well, so the part also counts as damaged when a
        // codec raises it directly.
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            content = null;
            return false;
        }
    }

    // A busy page reads the copy several times a minute, so the view time is written only when it is older than the
    // write interval.
    private void Viewed(PullRequestViewCopyRecord copy, DateTimeOffset now)
    {
        if (copy.LastViewedAt < now - this._options.ViewedWriteInterval)
        {
            copy.LastViewedAt = now;
        }
    }

    private static PullRequestViewCopySummary Summary(PullRequestViewCopyRecord copy) =>
        new(
            new PullRequestViewRevision(copy.HeadSha, copy.BaseSha, copy.Iteration),
            copy.OverviewReadAt,
            copy.ThreadsReadAt,
            copy.ThreadStamp is null
                ? null
                : new PullRequestViewThreadSummary(copy.ThreadCount ?? 0, copy.CommentCount ?? 0, copy.NewestActivityAt, copy.ThreadStamp),
            copy.OverviewStamp);

    private static Task LockAsync(MeisterProPRDbContext db, PullRequestViewCopyKey key, CancellationToken ct) =>
        PostgresAdvisoryLocks.AcquireTransactionAsync(db, LockKey(key), ct);
}
