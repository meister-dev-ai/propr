// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;

/// <summary>Keeps the filter sets of the Pull Requests tab in PostgreSQL.</summary>
/// <remarks>
///     A change takes a transaction lock per user, so two requests of the same user cannot both pass the limit of sets.
///     The unique index on the user and the name in upper case refuses a second set with the same name.
/// </remarks>
public sealed class PullRequestFilterSetStore(IDbContextFactory<MeisterProPRDbContext> contexts) : IPullRequestFilterSetStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <inheritdoc />
    public async Task<IReadOnlyList<PullRequestFilterSet>> ListAsync(Guid userId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PullRequestFilterSets.AsNoTracking()
            .Where(set => set.UserId == userId)
            .OrderBy(set => set.NameKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return records.Select(ToSet).ToList();
    }

    /// <inheritdoc />
    public async Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> CreateAsync(
        Guid userId,
        string name,
        PullRequestFilterSetFilters filters,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(filters);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockUserAsync(db, userId, ct).ConfigureAwait(false);
        if (await db.PullRequestFilterSets.CountAsync(set => set.UserId == userId, ct).ConfigureAwait(false) >= PullRequestFilterSets.MaxSetsPerUser)
        {
            return (PullRequestFilterSetChange.TooMany, null);
        }

        var key = name.ToUpperInvariant();
        if (await db.PullRequestFilterSets.AnyAsync(set => set.UserId == userId && set.NameKey == key, ct).ConfigureAwait(false))
        {
            return (PullRequestFilterSetChange.NameTaken, null);
        }

        var record = new PullRequestFilterSetRecord { Id = Guid.NewGuid(), UserId = userId, CreatedAt = now };
        Apply(record, name, filters, now);
        db.PullRequestFilterSets.Add(record);
        if (!await TrySaveAsync(db, ct).ConfigureAwait(false))
        {
            return (PullRequestFilterSetChange.NameTaken, null);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (PullRequestFilterSetChange.Stored, ToSet(record));
    }

    /// <inheritdoc />
    public async Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> UpdateAsync(
        Guid userId,
        Guid id,
        string name,
        PullRequestFilterSetFilters filters,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(filters);
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockUserAsync(db, userId, ct).ConfigureAwait(false);
        var record = await db.PullRequestFilterSets.SingleOrDefaultAsync(set => set.Id == id && set.UserId == userId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return (PullRequestFilterSetChange.NotFound, null);
        }

        var key = name.ToUpperInvariant();
        if (await db.PullRequestFilterSets.AnyAsync(set => set.UserId == userId && set.NameKey == key && set.Id != id, ct).ConfigureAwait(false))
        {
            return (PullRequestFilterSetChange.NameTaken, null);
        }

        Apply(record, name, filters, now);
        if (!await TrySaveAsync(db, ct).ConfigureAwait(false))
        {
            return (PullRequestFilterSetChange.NameTaken, null);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (PullRequestFilterSetChange.Stored, ToSet(record));
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PullRequestFilterSets
            .Where(set => set.Id == id && set.UserId == userId)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false) == 1;
    }

    private static Task LockUserAsync(MeisterProPRDbContext db, Guid userId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({userId.ToString("D")} || ':pull-request-filter-sets', 0))",
            ct);

    private static async Task<bool> TrySaveAsync(MeisterProPRDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static void Apply(PullRequestFilterSetRecord record, string name, PullRequestFilterSetFilters filters, DateTimeOffset now)
    {
        record.Name = name;
        record.NameKey = name.ToUpperInvariant();
        record.ClientId = filters.ClientId;
        record.Filters = JsonSerializer.Serialize(filters, JsonOptions);
        record.UpdatedAt = now;
    }

    // A set that was stored with one repository or one author holds it as a text under "repository" or "author".
    private static PullRequestFilterSetFilters ReadFilters(string json)
    {
        var filters = JsonSerializer.Deserialize<PullRequestFilterSetFilters>(json, JsonOptions)
                      ?? new PullRequestFilterSetFilters(null, null, null, null, null, null, null, null, null, null);
        var single = JsonSerializer.Deserialize<SingleValueFilters>(json, JsonOptions);
        return filters with
        {
            Repositories = filters.Repositories ?? (single?.Repository is { } repository ? [repository] : null),
            Authors = filters.Authors ?? (single?.Author is { } author ? [author] : null),
        };
    }

    private static PullRequestFilterSet ToSet(PullRequestFilterSetRecord record) =>
        new(
            record.Id,
            record.Name,
            ReadFilters(record.Filters),
            record.CreatedAt,
            record.UpdatedAt);

    private sealed record SingleValueFilters(string? Repository, string? Author);
}
