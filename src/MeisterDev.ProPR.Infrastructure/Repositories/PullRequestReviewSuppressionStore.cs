// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>
///     Stores the suppressions of automatic reviews in PostgreSQL. Each call opens its own context, because the shared
///     synchronization path reads a suppression in the middle of a pass that uses the scoped context for other work.
/// </summary>
public sealed class PullRequestReviewSuppressionStore(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestReviewSuppressionStore
{
    /// <inheritdoc />
    public async Task<PullRequestReviewSuppression?> GetAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var normalized = key.Normalize();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await Matching(db, normalized).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return record is null ? null : ToSuppression(record);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestReviewSuppression>> ListAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        if (clientIds.Count == 0)
        {
            return [];
        }

        var ids = clientIds.ToList();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PullRequestReviewSuppressions.AsNoTracking()
            .Where(suppression => ids.Contains(suppression.ClientId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.Select(ToSuppression).ToList();
    }

    /// <inheritdoc />
    public async Task SuppressAsync(PullRequestReviewSuppression suppression, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(suppression);
        var key = suppression.Key.Normalize();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        // One statement, so two stops of the same pull request at once leave one row with the values of the later one.
        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO pull_request_review_suppressions
                     (id, client_id, provider_scope_path, provider_project_key, repository_id, pull_request_id, head_sha, suppressed_by_user_id, suppressed_at)
                 VALUES
                     ({Guid.NewGuid()}, {key.ClientId}, {key.ProviderScopePath}, {key.ProviderProjectKey}, {key.RepositoryId}, {key.PullRequestId},
                      {suppression.HeadSha}, {suppression.SuppressedByUserId}, {suppression.SuppressedAt})
                 ON CONFLICT (client_id, provider_scope_path, provider_project_key, repository_id, pull_request_id) DO UPDATE SET
                     head_sha = EXCLUDED.head_sha,
                     suppressed_by_user_id = EXCLUDED.suppressed_by_user_id,
                     suppressed_at = EXCLUDED.suppressed_at
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RecordHeadAsync(PullRequestReviewSuppression read, string headSha, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);
        var normalized = read.Key.Normalize();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var updated = await Matching(db, normalized)
            .Where(suppression => suppression.HeadSha == null && suppression.SuppressedAt == read.SuppressedAt)
            .ExecuteUpdateAsync(update => update.SetProperty(suppression => suppression.HeadSha, headSha), ct)
            .ConfigureAwait(false);
        return updated > 0;
    }

    /// <inheritdoc />
    public async Task<bool> ClearAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var normalized = key.Normalize();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await Matching(db, normalized).ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async Task<bool> ClearIfUnchangedAsync(PullRequestReviewSuppression read, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        var normalized = read.Key.Normalize();
        var headSha = read.HeadSha;
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await Matching(db, normalized)
            .Where(suppression => suppression.HeadSha == headSha && suppression.SuppressedAt == read.SuppressedAt)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async Task<int> ClearPullRequestAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.RepositoryId);
        var normalized = key.Normalize();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var matching = db.PullRequestReviewSuppressions
            .Where(suppression => suppression.ClientId == normalized.ClientId &&
                                  suppression.ProviderScopePath == normalized.ProviderScopePath &&
                                  suppression.RepositoryId == normalized.RepositoryId &&
                                  suppression.PullRequestId == normalized.PullRequestId);
        if (!normalized.NamesOneRepositoryOnItsHost)
        {
            matching = matching.Where(suppression => suppression.ProviderProjectKey == normalized.ProviderProjectKey);
        }

        return await matching.ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    private static IQueryable<PullRequestReviewSuppressionRecord> Matching(MeisterProPRDbContext db, PullRequestReviewSuppressionKey key) =>
        db.PullRequestReviewSuppressions.Where(suppression =>
            suppression.ClientId == key.ClientId &&
            suppression.ProviderScopePath == key.ProviderScopePath &&
            suppression.ProviderProjectKey == key.ProviderProjectKey &&
            suppression.RepositoryId == key.RepositoryId &&
            suppression.PullRequestId == key.PullRequestId);

    private static PullRequestReviewSuppression ToSuppression(PullRequestReviewSuppressionRecord record) =>
        new(
            new PullRequestReviewSuppressionKey(
                record.ClientId, record.ProviderScopePath, record.ProviderProjectKey, record.RepositoryId, record.PullRequestId),
            record.HeadSha,
            record.SuppressedByUserId,
            record.SuppressedAt);
}
