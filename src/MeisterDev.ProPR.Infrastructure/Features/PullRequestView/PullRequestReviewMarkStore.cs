// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestView;

/// <summary>Keeps the reviewed marks of the PR view in PostgreSQL.</summary>
/// <remarks>
///     The store writes the host and the repository without case and the host without a trailing slash, as the copies of
///     the PR view do. The purge finds the pull request of a mark in the index of its client as the index finds an identity:
///     the repository without case, and the host without case with or without a trailing slash.
/// </remarks>
public sealed class PullRequestReviewMarkStore(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestReviewMarkStore
{
    // A request that loses a race for the same file against a concurrent request reads the rows again.
    private const int MaxAttempts = 3;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestReviewMark>> ReadAsync(Guid userId, Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await Marks(db, userId, clientId, identity)
            .AsNoTracking()
            .OrderBy(mark => mark.FilePath)
            .Select(mark => new PullRequestReviewMark(mark.FilePath, mark.HeadSha, mark.MarkedAt, mark.DiffVersion))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> SetAsync(
        Guid userId,
        Guid clientId,
        PullRequestIdentity identity,
        string headSha,
        IReadOnlyDictionary<string, string?> marked,
        IReadOnlyCollection<string> unmarked,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(headSha);
        ArgumentNullException.ThrowIfNull(marked);
        ArgumentNullException.ThrowIfNull(unmarked);
        for (var attempt = 1;; attempt++)
        {
            try
            {
                return await this.TrySetAsync(userId, clientId, identity, headSha, marked, unmarked, now, ct).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (attempt < MaxAttempts &&
                                                      exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // A concurrent request inserted a mark of one of the files between the read and the insert of this one.
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        var closed = await db.PullRequestReviewMarks.OfPullRequestsClosedBefore(db, before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var unlisted = await db.PullRequestReviewMarks
            .Where(mark => mark.MarkedAt < before)
            .OfUnlistedPullRequests(db)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        return closed + unlisted;
    }

    private static IQueryable<PullRequestReviewMarkRecord> Marks(MeisterProPRDbContext db, Guid userId, Guid clientId, PullRequestIdentity identity) =>
        db.PullRequestReviewMarks.Of(userId, clientId, identity);

    private async Task<bool> TrySetAsync(
        Guid userId,
        Guid clientId,
        PullRequestIdentity identity,
        string headSha,
        IReadOnlyDictionary<string, string?> marked,
        IReadOnlyCollection<string> unmarked,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var markedPaths = marked.Keys.ToList();
        var unmarkedPaths = unmarked.Distinct(StringComparer.Ordinal).ToList();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = Marks(db, userId, clientId, identity);
        var existing = await rows.Where(mark => markedPaths.Contains(mark.FilePath)).ToListAsync(ct).ConfigureAwait(false);
        var kept = await rows.CountAsync(mark => !unmarkedPaths.Contains(mark.FilePath), ct).ConfigureAwait(false);
        var added = markedPaths.Except(existing.Select(mark => mark.FilePath), StringComparer.Ordinal).ToList();
        if (kept + added.Count > PullRequestReviewMarks.MaxMarksPerPullRequest)
        {
            return false;
        }

        if (unmarkedPaths.Count > 0)
        {
            await rows.Where(mark => unmarkedPaths.Contains(mark.FilePath)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var mark in existing)
        {
            mark.HeadSha = headSha;
            mark.DiffVersion = marked[mark.FilePath];
            mark.MarkedAt = now;
        }

        db.PullRequestReviewMarks.AddRange(
            added.Select(path => new PullRequestReviewMarkRecord
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ClientId = clientId,
                Provider = identity.Provider,
                HostBaseUrl = identity.HostKey,
                RepositoryId = identity.RepositoryKey,
                Number = identity.Number,
                FilePath = path,
                HeadSha = headSha,
                DiffVersion = marked[path],
                MarkedAt = now,
            }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }
}
