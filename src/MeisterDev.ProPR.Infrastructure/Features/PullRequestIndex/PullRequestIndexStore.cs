// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>
///     Stores the pull request index in PostgreSQL. A lease is taken with one conditional update, so two instances
///     that try to refresh the same client or source at once cannot both succeed.
/// </summary>
public sealed class PullRequestIndexStore(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestIndexStore
{
    private const int MaxFailureLength = 1024;

    // A pull request links at most a few dozen work items in practice; the limits keep a row bounded.
    private const int MaxClassificationValues = 100;
    private const int MaxAreaPathLength = 1024;
    private const int MaxListLimit = 1000;

    // The most sources that one transaction of the prune locks.
    private const int PruneBatchSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexClientState>> GetClientStatesAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ids = clientIds.ToList();
        return await db.PullRequestIndexClients.AsNoTracking()
            .Where(client => ids.Contains(client.ClientId))
            .Select(client => new PullRequestIndexClientState(
                client.ClientId, client.SourcesRefreshedAt, client.NextSourcesRefreshAt, client.ForcedAt, client.LastFailure, client.LeaseUntil))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> TryLeaseClientAsync(Guid clientId, Guid owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);

        // The first lease of a client creates its row; a concurrent creation by another instance loses on the key
        // and then competes for the lease below.
        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO pull_request_index_clients (client_id, next_sources_refresh_at)
                 SELECT {clientId}, {now} WHERE EXISTS (SELECT 1 FROM clients WHERE id = {clientId})
                 ON CONFLICT (client_id) DO NOTHING
                 """,
                ct)
            .ConfigureAwait(false);

        var leased = await db.PullRequestIndexClients
            .Where(client => client.ClientId == clientId && client.NextSourcesRefreshAt <= now &&
                             (client.LeaseOwner == null || client.LeaseUntil <= now))
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(client => client.LeaseOwner, owner)
                    .SetProperty(client => client.LeaseUntil, leaseUntil),
                ct)
            .ConfigureAwait(false);
        return leased == 1;
    }

    /// <inheritdoc />
    public async Task<PullRequestIndexCompletion> CompleteClientAsync(
        Guid clientId,
        Guid owner,
        PullRequestIndexEnumeration enumeration,
        DateTimeOffset leasedAt,
        DateTimeOffset now,
        DateTimeOffset nextRefreshAt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enumeration);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The row stays locked until the commit, so another instance cannot take an expired lease between the check of
        // the owner and the write, and a forced refresh waits for the commit.
        var state = (await db.PullRequestIndexClients
                .FromSql($"SELECT * FROM pull_request_index_clients WHERE client_id = {clientId} FOR UPDATE")
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .SingleOrDefault();
        if (state is null || state.LeaseOwner != owner)
        {
            return PullRequestIndexCompletion.LeaseLost;
        }

        var existing = await db.PullRequestIndexSources.Where(source => source.ClientId == clientId).ToListAsync(ct).ConfigureAwait(false);
        var byKey = existing.ToDictionary(SourceKey, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in enumeration.Repositories)
        {
            var key = SourceKey(repository);
            found.Add(key);
            if (byKey.TryGetValue(key, out var source))
            {
                // The connection, the path and the names can change while the coordinates stay the same.
                source.ConnectionId = repository.ConnectionId;
                source.RepositoryOwner = repository.RepositoryOwner;
                source.RepositoryPath = repository.RepositoryPath;
                source.RepositoryName = repository.RepositoryName;
                source.OwnerDisplayName = repository.OwnerDisplayName;
                source.DisplayPath = repository.DisplayPath;

                // An enumeration with a failure can miss a scope that still lists the repository, so it adds the scopes
                // it found to the stored ones; a complete enumeration replaces them.
                source.ScopeIds = enumeration.Failure is null
                    ? repository.ScopeIds?.ToList() ?? []
                    : source.ScopeIds.Union(repository.ScopeIds ?? []).ToList();
                continue;
            }

            var added = new PullRequestIndexSourceRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                ConnectionId = repository.ConnectionId,
                Provider = repository.Provider,
                HostBaseUrl = repository.HostBaseUrl,
                ProviderScopePath = repository.ProviderScopePath,
                ProviderProjectKey = repository.ProviderProjectKey,
                RepositoryId = repository.RepositoryId,
                RepositoryOwner = repository.RepositoryOwner,
                RepositoryPath = repository.RepositoryPath,
                RepositoryName = repository.RepositoryName,
                OwnerDisplayName = repository.OwnerDisplayName,
                DisplayPath = repository.DisplayPath,
                ScopeIds = repository.ScopeIds?.ToList() ?? [],
                CreatedAt = now,
                NextRefreshAt = now,
            };
            db.PullRequestIndexSources.Add(added);
            byKey[key] = added;
        }

        if (enumeration.Failure is null)
        {
            db.PullRequestIndexSources.RemoveRange(existing.Where(source => !found.Contains(SourceKey(source))));
        }

        // A forced refresh during the enumeration set the next enumeration to the time of the force, which is later
        // than the lease; the enumeration then stays due.
        var forced = state.NextSourcesRefreshAt > leasedAt;
        state.SourcesRefreshedAt = enumeration.Failure is null ? now : state.SourcesRefreshedAt;
        state.NextSourcesRefreshAt = forced ? state.NextSourcesRefreshAt : nextRefreshAt;
        state.LeaseOwner = null;
        state.LeaseUntil = null;
        state.LastFailure = Truncate(enumeration.Failure);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return forced ? PullRequestIndexCompletion.StoredAndForced : PullRequestIndexCompletion.Stored;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexSource>> ListSourcesAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.PullRequestIndexSources.AsNoTracking();
        if (clientIds is not null)
        {
            var ids = clientIds.ToList();
            query = query.Where(source => ids.Contains(source.ClientId));
        }

        var records = await query.ToListAsync(ct).ConfigureAwait(false);
        return records.Select(ToSource).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexSource>> FindSourcesAsync(Guid clientId, string repositoryId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        var normalized = repositoryId.Trim().ToLowerInvariant();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PullRequestIndexSources.AsNoTracking()
            .Where(source => source.ClientId == clientId && source.RepositoryId.ToLower() == normalized)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.Select(ToSource).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexMatch>> FindPullRequestAsync(
        IReadOnlyCollection<Guid> clientIds,
        ScmProvider provider,
        string hostBaseUrl,
        string repositoryId,
        int number,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryId);
        if (clientIds.Count == 0)
        {
            return [];
        }

        var ids = clientIds.ToList();
        var host = hostBaseUrl.Trim().TrimEnd('/').ToLowerInvariant();
        var repository = repositoryId.Trim().ToLowerInvariant();
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var sources = await db.PullRequestIndexSources.AsNoTracking()
            .Where(source => ids.Contains(source.ClientId) && source.Provider == provider &&
                             source.RepositoryId.ToLower() == repository &&
                             (source.HostBaseUrl.ToLower() == host || source.HostBaseUrl.ToLower() == host + "/"))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (sources.Count == 0)
        {
            return [];
        }

        var sourceIds = sources.Select(source => source.Id).ToList();
        var entries = await db.PullRequestIndexEntries.AsNoTracking()
            .Where(entry => sourceIds.Contains(entry.SourceId) && entry.Number == number)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var bySource = entries.ToDictionary(entry => entry.SourceId);
        return sources
            .Select(source => new PullRequestIndexMatch(ToSource(source), bySource.TryGetValue(source.Id, out var entry) ? ToEntry(entry) : null))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<bool> UpdateVotesAfterActionAsync(
        Guid sourceId,
        int number,
        IReadOnlyList<PullRequestIndexReviewer> reviewers,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reviewers);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.PullRequestIndexEntries
            .SingleOrDefaultAsync(entry => entry.SourceId == sourceId && entry.Number == number, ct)
            .ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        record.Reviewers = JsonSerializer.Serialize(
            reviewers.Select(reviewer => new StoredReviewer(reviewer.Person.Login, reviewer.Person.DisplayName, reviewer.Vote, reviewer.IsRequired)),
            JsonOptions);
        record.VoteSummary = PullRequestHubService.Summarize(reviewers);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> UpdateStateAfterActionAsync(
        Guid sourceId,
        int number,
        CodeReviewState state,
        string? title,
        DateTimeOffset at,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.PullRequestIndexEntries
            .SingleOrDefaultAsync(entry => entry.SourceId == sourceId && entry.Number == number, ct)
            .ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        record.State = state;
        if (!string.IsNullOrWhiteSpace(title))
        {
            record.Title = Limit(title, 1024)!;
        }

        record.ClosedAt = state is CodeReviewState.Merged or CodeReviewState.Closed ? at : null;
        if (record.UpdatedAt < at)
        {
            record.UpdatedAt = at;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<PullRequestIndexSource?> TryLeaseSourceAsync(
        Guid sourceId,
        Guid owner,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var leased = await db.PullRequestIndexSources
            .Where(source => source.Id == sourceId && source.NextRefreshAt <= now && (source.ThrottledUntil == null || source.ThrottledUntil <= now) &&
                             (source.LeaseOwner == null || source.LeaseUntil <= now))
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(source => source.LeaseOwner, owner)
                    .SetProperty(source => source.LeaseUntil, leaseUntil),
                ct)
            .ConfigureAwait(false);
        if (leased != 1)
        {
            return null;
        }

        var record = await db.PullRequestIndexSources.AsNoTracking().SingleAsync(source => source.Id == sourceId, ct).ConfigureAwait(false);
        return ToSource(record);
    }

    /// <inheritdoc />
    public async Task ThrottleConnectionAsync(Guid connectionId, DateTimeOffset until, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.PullRequestIndexSources
            .Where(source => source.ConnectionId == connectionId)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(
                        source => source.ThrottledUntil,
                        source => source.ThrottledUntil != null && source.ThrottledUntil > until ? source.ThrottledUntil : until)
                    .SetProperty(source => source.NextRefreshAt, source => source.NextRefreshAt > until ? source.NextRefreshAt : until),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, PullRequestIndexEntry>> GetEntriesAsync(
        Guid sourceId,
        IReadOnlyCollection<int> numbers,
        CancellationToken ct)
    {
        if (numbers.Count == 0)
        {
            return new Dictionary<int, PullRequestIndexEntry>();
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var wanted = numbers.ToList();
        var records = await db.PullRequestIndexEntries.AsNoTracking()
            .Where(entry => entry.SourceId == sourceId && wanted.Contains(entry.Number))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.ToDictionary(record => record.Number, ToEntry);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexEntry>> GetOpenEntriesAsync(Guid sourceId, DateTimeOffset changedSince, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PullRequestIndexEntries.AsNoTracking()
            .Where(entry => entry.SourceId == sourceId && (entry.State == CodeReviewState.Open || entry.State == CodeReviewState.Draft) &&
                            entry.UpdatedAt >= changedSince)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.Select(ToEntry).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestIndexEntry>> GetUnclassifiedClosedEntriesAsync(Guid sourceId, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PullRequestIndexEntries.AsNoTracking()
            .Where(entry => entry.SourceId == sourceId &&
                            (entry.State == CodeReviewState.Merged || entry.State == CodeReviewState.Closed) &&
                            entry.ClassifiedAt == null)
            .OrderBy(entry => entry.ClassificationAttemptedAt.HasValue)
            .ThenBy(entry => entry.ClassificationAttemptedAt)
            .ThenByDescending(entry => entry.UpdatedAt)
            .Take(Math.Max(0, limit))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.Select(ToEntry).ToList();
    }

    /// <inheritdoc />
    public async Task<PullRequestIndexCompletion> CompleteSourceAsync(
        Guid sourceId,
        Guid owner,
        IReadOnlyList<PullRequestIndexEntry> entries,
        DateTimeOffset? watermark,
        string? failure,
        string? detailsFailure,
        DateTimeOffset leasedAt,
        DateTimeOffset now,
        DateTimeOffset nextRefreshAt,
        DateTimeOffset pruneBefore,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The row stays locked until the commit, so another instance cannot take an expired lease between the check of
        // the owner and the write, and a forced refresh waits for the commit.
        var source = (await db.PullRequestIndexSources
                .FromSql($"SELECT * FROM pull_request_index_sources WHERE id = {sourceId} FOR UPDATE")
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .SingleOrDefault();
        if (source is null || source.LeaseOwner != owner)
        {
            return PullRequestIndexCompletion.LeaseLost;
        }

        var numbers = entries.Select(entry => entry.Item.Number).ToList();
        var stored = await db.PullRequestIndexEntries
            .Where(entry => entry.SourceId == sourceId && numbers.Contains(entry.Number))
            .ToDictionaryAsync(entry => entry.Number, ct)
            .ConfigureAwait(false);
        foreach (var entry in entries)
        {
            if (!stored.TryGetValue(entry.Item.Number, out var record))
            {
                record = new PullRequestIndexEntryRecord { SourceId = sourceId, Number = entry.Item.Number };
                db.PullRequestIndexEntries.Add(record);
            }

            Apply(record, entry);
        }

        // A forced refresh during this refresh set the next refresh to the time of the force, which is later than the
        // lease; the source then stays due.
        var forced = source.NextRefreshAt > leasedAt;
        source.Watermark = watermark;
        source.RefreshedAt = failure is null ? now : source.RefreshedAt;
        source.NextRefreshAt = forced ? source.NextRefreshAt : nextRefreshAt;
        source.LeaseOwner = null;
        source.LeaseUntil = null;
        source.LastFailure = Truncate(failure);
        source.DetailsFailure = Truncate(detailsFailure);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // A merged or closed pull request gets no further automatic review, so the pause that a stop recorded for it
        // is removed. Only the pull requests that this refresh listed as merged or closed count: an entry stored as
        // closed by an earlier refresh can belong to a pull request that was reopened since. A pause recorded after the
        // refresh started can belong to a stop after the listing, so it stays. The suppression store keeps the
        // coordinates in the normalized form of its key.
        var finished = entries
            .Where(entry => entry.Item.State is CodeReviewState.Merged or CodeReviewState.Closed)
            .Select(entry => entry.Item.Number)
            .Distinct()
            .ToList();
        if (finished.Count > 0)
        {
            var coordinates = new PullRequestReviewSuppressionKey(
                    source.ClientId, source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId, PullRequestId: 0)
                .Normalize();
            await db.PullRequestReviewSuppressions
                .Where(suppression => suppression.ClientId == coordinates.ClientId &&
                                      suppression.ProviderScopePath == coordinates.ProviderScopePath &&
                                      suppression.ProviderProjectKey == coordinates.ProviderProjectKey &&
                                      suppression.RepositoryId == coordinates.RepositoryId &&
                                      finished.Contains(suppression.PullRequestId) &&
                                      suppression.SuppressedAt < leasedAt)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        await db.PullRequestIndexEntries
            .Where(entry => entry.SourceId == sourceId && entry.UpdatedAt < pruneBefore)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return forced ? PullRequestIndexCompletion.StoredAndForced : PullRequestIndexCompletion.Stored;
    }

    /// <inheritdoc />
    public async Task<int> PruneAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct)
    {
        // PostgreSQL stores microseconds, so the cutoff is cut to microseconds, and the query and the decision below
        // agree on every source.
        before = new DateTimeOffset(before.Ticks - (before.Ticks % TimeSpan.TicksPerMicrosecond), before.Offset);

        // Each batch commits on its own, so a long backlog never holds the locks of all its sources at once. A pruned
        // source no longer matches, so every full batch is followed by one with other sources.
        var removed = 0;
        int selected;
        do
        {
            (selected, var batchRemoved) = await this.PruneBatchAsync(before, now, ct).ConfigureAwait(false);
            removed += batchRemoved;
        } while (selected == PruneBatchSize);

        return removed;
    }

    private async Task<(int Selected, int Removed)> PruneBatchAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The rows stay locked until the commit, so a lease or a completion of one of these sources waits for the
        // commit. A row that a completion or another instance holds is skipped and taken by the next run, as is a
        // source whose lease has not expired.
        var sources = await db.PullRequestIndexSources
            .FromSql(
                $"""
                 SELECT s.* FROM pull_request_index_sources s
                 WHERE (s.lease_until IS NULL OR s.lease_until <= {now})
                   AND ((COALESCE(s.refreshed_at, s.created_at) < {before}
                         AND (s.watermark IS NOT NULL OR s.lease_owner IS NOT NULL
                              OR EXISTS (SELECT 1 FROM pull_request_index_entries e WHERE e.source_id = s.id)))
                        OR EXISTS (SELECT 1 FROM pull_request_index_entries e
                                   WHERE e.source_id = s.id AND e.updated_at < {before}))
                 ORDER BY s.id
                 LIMIT {PruneBatchSize}
                 FOR UPDATE OF s SKIP LOCKED
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var stale = sources.Where(source => (source.RefreshedAt ?? source.CreatedAt) < before).ToList();
        var staleIds = stale.Select(source => source.Id).ToList();
        var currentIds = sources.Select(source => source.Id).Except(staleIds).ToList();
        var removed = 0;
        if (staleIds.Count > 0)
        {
            removed += await db.PullRequestIndexEntries
                .Where(entry => staleIds.Contains(entry.SourceId))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        if (currentIds.Count > 0)
        {
            removed += await db.PullRequestIndexEntries
                .Where(entry => currentIds.Contains(entry.SourceId) && entry.UpdatedAt < before)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        // An expired lease is released, so a refresh that still runs on the source stores nothing and cannot write a
        // pruned pull request back. Without the watermark, the next refresh of a stale source reads the open pull
        // requests and the history again, as the first refresh did; a refresh from the old watermark would not list the
        // open pull requests that did not change.
        foreach (var source in sources)
        {
            source.LeaseOwner = null;
            source.LeaseUntil = null;
        }

        foreach (var source in stale)
        {
            source.Watermark = null;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (sources.Count, removed);
    }

    /// <inheritdoc />
    public async Task<bool> TryForceAsync(Guid clientId, DateTimeOffset now, TimeSpan minimumInterval, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO pull_request_index_clients (client_id, next_sources_refresh_at)
                 SELECT {clientId}, {now} WHERE EXISTS (SELECT 1 FROM clients WHERE id = {clientId})
                 ON CONFLICT (client_id) DO NOTHING
                 """,
                ct)
            .ConfigureAwait(false);

        var threshold = now - minimumInterval;
        var forced = await db.PullRequestIndexClients
            .Where(client => client.ClientId == clientId && (client.ForcedAt == null || client.ForcedAt <= threshold))
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(client => client.ForcedAt, now)
                    .SetProperty(client => client.NextSourcesRefreshAt, now),
                ct)
            .ConfigureAwait(false);
        if (forced == 1)
        {
            await db.PullRequestIndexSources
                .Where(source => source.ClientId == clientId)
                .ExecuteUpdateAsync(update => update.SetProperty(source => source.NextRefreshAt, now), ct)
                .ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return forced == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     One query numbers the copies of each pull request among the given clients, newest change first, then the
    ///     newest details, then the source. The filters apply to the first copy, so the list matches the merged pull
    ///     request, and the total counts each pull request once. A second query reads the copies of the pull requests
    ///     of the page.
    /// </remarks>
    public async Task<PullRequestIndexListPage> QueryAsync(PullRequestIndexFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.ClientIds.Count == 0 || filter.SourceIds is { Count: 0 })
        {
            return new PullRequestIndexListPage([], 0);
        }

        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var clientIds = filter.ClientIds.ToArray();
        var sourceIds = (filter.SourceIds ?? []).ToArray();
        var providers = (filter.Providers ?? []).Select(provider => (int)provider).ToArray();
        var states = (filter.States ?? []).Select(state => (int)state).ToArray();
        var votes = (filter.Votes ?? []).Select(vote => (int)vote).ToArray();
        var owner = filter.Owner?.Trim() ?? string.Empty;
        var repositories = (filter.Repositories ?? []).ToArray();
        var authors = (filter.Authors ?? []).ToArray();
        var search = filter.Search?.Trim() ?? string.Empty;
        var pattern = search.Length == 0 ? string.Empty : $"%{EscapeLike(search)}%";
        var number = int.TryParse(search.TrimStart('#', '!'), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
        var limit = Math.Clamp(filter.Limit, 1, MaxListLimit);
        var areaPath = filter.AreaPath?.Trim() ?? string.Empty;
        var areaPattern = areaPath.Length == 0 ? string.Empty : $"{EscapeLike(areaPath + PullRequestIndexAreaPaths.Separator)}%";
        var team = filter.Team?.Trim() ?? string.Empty;
        var teamFilter = JsonSerializer.Serialize(new[] { new { id = team } });

        // The area path and the team match when any copy of the pull request carries them, because a client whose
        // connection cannot read the work items has no area paths and must not hide the pull request.
        var keys = await db.Database.SqlQuery<ListKey>(
                $"""
                 WITH rows AS (
                     SELECT e.source_id, e.number, e.state, e.updated_at, e.details_at, e.title, e.author_login, e.author_name,
                            e.source_branch, e.vote_summary, s.provider, lower(s.host_base_url) AS host_key, s.repository_id,
                            s.owner_display_name, s.display_path,
                            ({areaPath}::text = '' OR EXISTS (
                                SELECT 1 FROM unnest(e.area_paths) AS area(path)
                                WHERE lower(area.path) = lower({areaPath}::text) OR area.path ILIKE {areaPattern}::text ESCAPE '\')) AS area_hit,
                            ({team}::text = '' OR coalesce(e.teams @> {teamFilter}::jsonb, false)) AS team_hit
                     FROM pull_request_index_entries AS e
                     JOIN pull_request_index_sources AS s ON s.id = e.source_id
                     WHERE s.client_id = ANY({clientIds}::uuid[])
                       AND (cardinality({sourceIds}::uuid[]) = 0 OR s.id = ANY({sourceIds}::uuid[]))
                       AND (cardinality({providers}::integer[]) = 0 OR s.provider = ANY({providers}::integer[]))
                 ),
                 copies AS (
                     SELECT rows.*,
                            row_number() OVER identity_copies AS copy_rank,
                            bool_or(area_hit) OVER identity AS any_area,
                            bool_or(team_hit) OVER identity AS any_team
                     FROM rows
                     WINDOW identity AS (PARTITION BY provider, host_key, repository_id, number),
                            identity_copies AS (PARTITION BY provider, host_key, repository_id, number
                                                ORDER BY updated_at DESC, details_at DESC NULLS LAST, source_id)
                 ),
                 matching AS (
                     SELECT provider, host_key, repository_id, number, updated_at, source_id, count(*) OVER () AS total
                     FROM copies
                     WHERE copy_rank = 1
                       AND any_area
                       AND any_team
                       AND (cardinality({states}::integer[]) = 0 OR state = ANY({states}::integer[]))
                       AND ({owner}::text = '' OR lower(owner_display_name) = lower({owner}::text))
                       AND (cardinality({repositories}::text[]) = 0
                            OR lower(display_path) IN (SELECT lower(named.path) FROM unnest({repositories}::text[]) AS named(path)))
                       AND (cardinality({authors}::text[]) = 0
                            OR lower(author_login) IN (SELECT lower(named.login) FROM unnest({authors}::text[]) AS named(login)))
                       AND (cardinality({votes}::integer[]) = 0 OR vote_summary = ANY({votes}::integer[]))
                       AND ({pattern}::text = ''
                            OR title ILIKE {pattern}::text ESCAPE '\'
                            OR display_path ILIKE {pattern}::text ESCAPE '\'
                            OR author_login ILIKE {pattern}::text ESCAPE '\'
                            OR author_name ILIKE {pattern}::text ESCAPE '\'
                            OR source_branch ILIKE {pattern}::text ESCAPE '\'
                            OR number = {number})
                     ORDER BY updated_at DESC, source_id, number DESC
                     LIMIT {limit} OFFSET {filter.Offset}
                 )
                 SELECT c.source_id AS "SourceId", c.number AS "Number", m.source_id AS "FirstSourceId", m.total AS "Total"
                 FROM matching AS m
                 JOIN copies AS c
                   ON c.provider = m.provider AND c.host_key = m.host_key AND c.repository_id = m.repository_id AND c.number = m.number
                 ORDER BY m.updated_at DESC, m.source_id, m.number DESC, c.copy_rank
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (keys.Count == 0)
        {
            return new PullRequestIndexListPage([], 0);
        }

        // The copies are read by their exact pairs of source and number. A list of sources and a separate list of numbers
        // would also match every other pull request of these sources whose number is in the list.
        var pairSources = keys.Select(key => key.SourceId).ToArray();
        var pairNumbers = keys.Select(key => key.Number).ToArray();
        var records = await db.PullRequestIndexEntries
            .FromSql(
                $"""
                 SELECT e.*
                 FROM pull_request_index_entries AS e
                 JOIN unnest({pairSources}::uuid[], {pairNumbers}::integer[]) AS pair(source_id, number)
                   ON pair.source_id = e.source_id AND pair.number = e.number
                 """)
            .AsNoTracking()
            .Include(entry => entry.Source)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rows = records.ToDictionary(
            record => (record.SourceId, record.Number),
            record => new PullRequestIndexRow(ToSource(record.Source!), ToEntry(record)));

        // A refresh can prune an entry between the two queries; the copies that remain still form the pull request.
        var pullRequests = keys
            .GroupBy(key => (key.FirstSourceId, key.Number))
            .Select(group => (IReadOnlyList<PullRequestIndexRow>)group
                .Select(key => rows.GetValueOrDefault((key.SourceId, key.Number)))
                .OfType<PullRequestIndexRow>()
                .ToList())
            .Where(copies => copies.Count > 0)
            .ToList();
        return new PullRequestIndexListPage(pullRequests, (int)keys[0].Total);
    }

    /// <inheritdoc />
    public async Task<PullRequestHubFacets> GetFacetsAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<CodeReviewState>? states,
        IReadOnlyCollection<ScmProvider>? providers,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        if (clientIds.Count == 0)
        {
            return new PullRequestHubFacets([], [], []);
        }

        // The facets come from the same copy of each pull request that the list uses: the copy with the newest change.
        // An older copy of another client, still open in the index, would offer a choice that lists nothing.
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ids = clientIds.ToArray();
        var wantedStates = (states ?? []).Select(state => (int)state).ToArray();
        var wantedProviders = (providers ?? []).Select(provider => (int)provider).ToArray();
        var rows = await db.Database.SqlQuery<FacetRow>(
                $"""
                 WITH copies AS (
                     SELECT e.state, e.author_login, e.author_name, s.owner_display_name, s.display_path, e.area_paths, e.teams,
                            row_number() OVER identity_copies AS copy_rank,
                            first_value(e.state) OVER identity_copies AS shown_state
                     FROM pull_request_index_entries AS e
                     JOIN pull_request_index_sources AS s ON s.id = e.source_id
                     WHERE s.client_id = ANY({ids}::uuid[])
                       AND (cardinality({wantedProviders}::integer[]) = 0 OR s.provider = ANY({wantedProviders}::integer[]))
                     WINDOW identity_copies AS (PARTITION BY s.provider, lower(s.host_base_url), s.repository_id, e.number
                                                ORDER BY e.updated_at DESC, e.details_at DESC NULLS LAST, e.source_id)
                 )
                 SELECT DISTINCT copy_rank = 1 AS "Shown", owner_display_name AS "Owner", display_path AS "Repository",
                        author_login AS "AuthorLogin", author_name AS "AuthorName", area_paths AS "AreaPaths", teams::text AS "Teams"
                 FROM copies
                 WHERE (cardinality({wantedStates}::integer[]) = 0 OR shown_state = ANY({wantedStates}::integer[]))
                   AND (copy_rank = 1 OR area_paths IS NOT NULL)
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var shown = rows.Where(row => row.Shown).ToList();
        return new PullRequestHubFacets(
            shown.Select(row => row.Owner).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            shown.Select(row => row.Repository).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            shown
                .Where(row => row.AuthorLogin is not null)
                .Select(row => new PullRequestIndexPerson(row.AuthorLogin!, row.AuthorName ?? row.AuthorLogin!))
                .DistinctBy(person => person.Login, StringComparer.OrdinalIgnoreCase)
                .OrderBy(person => person.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            PullRequestIndexAreaPaths.WithParents(rows.SelectMany(row => row.AreaPaths ?? [])),
            rows.SelectMany(row => ReadTeams(row.Teams))
                .DistinctBy(team => team.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(team => team.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(team => team.Project, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    // Escapes the characters that LIKE treats as wildcards, so the search matches its text literally.
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string SourceKey(PullRequestIndexSourceRecord source) =>
        SourceKey(source.Provider, source.HostBaseUrl, source.ProviderScopePath, source.ProviderProjectKey, source.RepositoryId);

    private static string SourceKey(PullRequestIndexRepository repository) =>
        SourceKey(repository.Provider, repository.HostBaseUrl, repository.ProviderScopePath, repository.ProviderProjectKey, repository.RepositoryId);

    private static string SourceKey(ScmProvider provider, string host, string scopePath, string projectKey, string repositoryId) =>
        string.Join('|', provider, host, scopePath, projectKey, repositoryId);

    private static string? Truncate(string? failure) =>
        failure is null || failure.Length <= MaxFailureLength ? failure : failure[..MaxFailureLength];

    private static PullRequestIndexSource ToSource(PullRequestIndexSourceRecord record) =>
        new(
            record.Id,
            record.ClientId,
            record.ConnectionId,
            record.Provider,
            record.HostBaseUrl,
            record.ProviderScopePath,
            record.ProviderProjectKey,
            record.RepositoryId,
            record.RepositoryOwner,
            record.RepositoryPath,
            record.RepositoryName,
            record.OwnerDisplayName,
            record.DisplayPath,
            record.Watermark,
            record.RefreshedAt,
            record.NextRefreshAt,
            record.LastFailure,
            record.LeaseUntil,
            record.DetailsFailure,
            record.ScopeIds);

    private static PullRequestIndexEntry ToEntry(PullRequestIndexEntryRecord record)
    {
        var reviewers = JsonSerializer.Deserialize<List<StoredReviewer>>(record.Reviewers, JsonOptions) ?? [];
        var mapped = reviewers
            .Select(reviewer => new PullRequestIndexReviewer(
                new PullRequestIndexPerson(reviewer.Login, reviewer.DisplayName), reviewer.Vote, reviewer.IsRequired))
            .ToList();
        var item = new PullRequestIndexItem(
            record.Number,
            record.ExternalId,
            record.Title,
            record.State,
            record.AuthorLogin is null ? null : new PullRequestIndexPerson(record.AuthorLogin, record.AuthorName ?? record.AuthorLogin),
            record.CreatedAt,
            record.UpdatedAt,
            record.ClosedAt,
            record.SourceBranch,
            record.TargetBranch,
            record.HeadSha,
            record.ProviderRevisionId,
            record.WebUrl,
            record.ReviewersFromList ? mapped : null);
        var classification = record.ClassifiedAt is { } classifiedAt
            ? new PullRequestIndexClassification(
                record.AreaPaths ?? [],
                ReadTeams(record.Teams),
                classifiedAt,
                record.ClassifiedHeadSha,
                record.ClassifiedUpdatedAt ?? record.UpdatedAt)
            : null;
        return new PullRequestIndexEntry(
            record.SourceId,
            item,
            record.BuildStatus,
            mapped,
            record.DetailsAt,
            record.DetailsHeadSha,
            record.DetailsUpdatedAt,
            record.DetailsAttemptedAt,
            record.HeadSeenAt,
            classification,
            record.ClassificationAttemptedAt);
    }

    private static List<PullRequestIndexTeam> ReadTeams(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<List<PullRequestIndexTeam>>(json, JsonOptions) ?? [];

    private static void Apply(PullRequestIndexEntryRecord record, PullRequestIndexEntry entry)
    {
        var item = entry.Item;
        record.ExternalId = Limit(item.ExternalId, 256)!;
        record.Title = Limit(item.Title, 1024)!;
        record.State = item.State;
        record.AuthorLogin = Limit(item.Author?.Login, 256);
        record.AuthorName = Limit(item.Author?.DisplayName, 256);
        record.CreatedAt = item.CreatedAt;
        record.UpdatedAt = item.UpdatedAt;
        record.ClosedAt = item.ClosedAt;
        record.SourceBranch = Limit(item.SourceBranch, 512);
        record.TargetBranch = Limit(item.TargetBranch, 512);
        record.HeadSha = Limit(item.HeadSha, 128);
        record.ProviderRevisionId = Limit(item.ProviderRevisionId, 128);
        record.WebUrl = item.WebUrl is { Length: <= 1024 } url ? url : null;
        record.BuildStatus = entry.BuildStatus;
        record.ReviewersFromList = item.Reviewers is not null;
        record.Reviewers = JsonSerializer.Serialize(
            entry.Reviewers.Select(reviewer => new StoredReviewer(reviewer.Person.Login, reviewer.Person.DisplayName, reviewer.Vote, reviewer.IsRequired)),
            JsonOptions);
        record.VoteSummary = PullRequestHubService.Summarize(entry.Reviewers);
        record.DetailsAt = entry.DetailsAt;
        record.DetailsHeadSha = Limit(entry.DetailsHeadSha, 128);
        record.DetailsUpdatedAt = entry.DetailsUpdatedAt;
        record.DetailsAttemptedAt = entry.DetailsAttemptedAt;
        record.HeadSeenAt = entry.HeadSeenAt;
        record.ClassificationAttemptedAt = entry.ClassificationAttemptedAt;
        if (entry.Classification is { } classification)
        {
            record.AreaPaths = classification.AreaPaths.Select(path => Limit(path, MaxAreaPathLength)!).Take(MaxClassificationValues).ToList();
            record.Teams = JsonSerializer.Serialize(classification.Teams.Take(MaxClassificationValues), JsonOptions);
            record.ClassifiedAt = classification.ReadAt;
            record.ClassifiedHeadSha = Limit(classification.HeadSha, 128);
            record.ClassifiedUpdatedAt = classification.UpdatedAt;
        }
    }

    private static string? Limit(string? value, int length) =>
        value is null || value.Length <= length ? value : value[..length];

    private sealed record StoredReviewer(string Login, string DisplayName, PullRequestVote Vote, bool IsRequired);

    /// <summary>One copy of a pull request of the list page, in the order of the list.</summary>
    internal sealed class FacetRow
    {
        /// <summary>Whether the row is the copy that the list shows, which supplies the owner, the path and the author.</summary>
        public bool Shown { get; set; }

        public string[]? AreaPaths { get; set; }

        public string? Teams { get; set; }

        public string Owner { get; set; } = string.Empty;

        public string Repository { get; set; } = string.Empty;

        public string? AuthorLogin { get; set; }

        public string? AuthorName { get; set; }
    }

    internal sealed class ListKey
    {
        public Guid SourceId { get; set; }

        public int Number { get; set; }

        /// <summary>The source of the copy that the list shows first, which identifies the pull request together with the number.</summary>
        public Guid FirstSourceId { get; set; }

        public long Total { get; set; }
    }
}
