// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>Stores the repositories that administrators selected for the pull request list in PostgreSQL.</summary>
public sealed class PullRequestListRepositoryStore(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestListRepositoryStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestListSelection>> ListAsync(Guid clientId, Guid? connectionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.PullRequestListRepositories.AsNoTracking()
            .Where(repository => repository.ClientId == clientId && repository.Scope!.ClientId == clientId);
        if (connectionId is { } connection)
        {
            query = query.Where(repository => repository.Scope!.ConnectionId == connection);
        }

        var rows = await query
            .OrderBy(repository => repository.DisplayPath)
            .ThenBy(repository => repository.Id)
            .Select(repository => new { Record = repository, repository.Scope!.ConnectionId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.Select(row => new PullRequestListSelection(row.Record.Id, row.ConnectionId, ToRepository(row.Record))).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, int>> CountAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clientIds);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PullRequestListRepositories.AsNoTracking()
            .Where(repository => clientIds.Contains(repository.ClientId))
            .GroupBy(repository => repository.ClientId)
            .Select(group => new { ClientId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.ClientId, row => row.Count, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceAsync(
        Guid clientId,
        Guid scopeId,
        string providerProjectKey,
        IReadOnlyList<PullRequestListRepository> repositories,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repositories);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var existing = await db.PullRequestListRepositories
            .Where(repository => repository.ClientId == clientId && repository.ScopeId == scopeId &&
                                 repository.ProviderProjectKey == providerProjectKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var wanted = repositories.DistinctBy(repository => repository.RepositoryId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(repository => repository.RepositoryId, StringComparer.OrdinalIgnoreCase);

        // A repository that stays selected keeps its row and takes the names that the discovery gave now.
        foreach (var record in existing)
        {
            if (wanted.Remove(record.RepositoryId, out var repository))
            {
                Apply(record, repository);
            }
            else
            {
                db.PullRequestListRepositories.Remove(record);
            }
        }

        foreach (var repository in wanted.Values)
        {
            var record = new PullRequestListRepositoryRecord { Id = Guid.NewGuid(), ClientId = clientId, ScopeId = scopeId, CreatedAt = now };
            Apply(record, repository);
            db.PullRequestListRepositories.Add(record);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await EnumerateSoonAsync(db, clientId, now, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(Guid clientId, Guid connectionId, Guid selectionId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var removed = await db.PullRequestListRepositories
            .Where(repository => repository.Id == selectionId && repository.ClientId == clientId && repository.Scope!.ConnectionId == connectionId)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await EnumerateSoonAsync(db, clientId, now, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removed == 1;
    }

    // The next request of the pull request list enumerates the repositories of the client again, so a selected
    // repository gets its source and a removed one loses it. The enumeration reads the stored selection and makes no
    // provider request; the sources keep their own refresh times.
    private static Task<int> EnumerateSoonAsync(MeisterProPRDbContext db, Guid clientId, DateTimeOffset now, CancellationToken ct) =>
        db.PullRequestIndexClients
            .Where(client => client.ClientId == clientId && client.NextSourcesRefreshAt > now)
            .ExecuteUpdateAsync(update => update.SetProperty(client => client.NextSourcesRefreshAt, now), ct);

    private static void Apply(PullRequestListRepositoryRecord record, PullRequestListRepository repository)
    {
        record.ProviderScopePath = repository.ProviderScopePath;
        record.ProviderProjectKey = repository.ProviderProjectKey;
        record.RepositoryId = repository.RepositoryId;
        record.RepositoryOwner = repository.RepositoryOwner;
        record.RepositoryPath = repository.RepositoryPath;
        record.RepositoryName = repository.RepositoryName;
        record.OwnerDisplayName = repository.OwnerDisplayName;
        record.DisplayPath = repository.DisplayPath;
    }

    private static PullRequestListRepository ToRepository(PullRequestListRepositoryRecord record) =>
        new(
            record.ScopeId,
            record.ProviderScopePath,
            record.ProviderProjectKey,
            record.RepositoryId,
            record.RepositoryOwner,
            record.RepositoryPath,
            record.RepositoryName,
            record.OwnerDisplayName,
            record.DisplayPath);
}
