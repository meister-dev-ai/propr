// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Data;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Keeps the instructions, skills and agents of the tenants and clients in PostgreSQL.</summary>
/// <remarks>
///     Every change takes a transaction lock per tenant or client, so two changes of the same owner run one after the other,
///     and the second one sees the version, the names and the order that the first one stored. Each change writes its entry
///     into the audit history of the tenant in the same transaction.
/// </remarks>
public sealed class AiDefinitionStore(MeisterProPRDbContext db, TimeProvider? time = null) : IAiDefinitionStore
{
    /// <inheritdoc />
    public Task<AiDefinitionOwner?> FindTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        db.Tenants.AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => new AiDefinitionOwner(tenant.Id, null, tenant.DisplayName))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public Task<AiDefinitionOwner?> FindClientAsync(Guid clientId, CancellationToken ct = default) =>
        db.Clients.AsNoTracking()
            .Where(client => client.Id == clientId)
            .Select(client => new AiDefinitionOwner(client.TenantId, client.Id, client.DisplayName))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiDefinitionSummary>> ListAsync(AiDefinitionOwner owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var summaries = await this.Summaries(owner, null).ToListAsync(ct).ConfigureAwait(false);
        return
        [
            .. summaries.OrderBy(row => AiDefinitionMapping.ToKind(row.Definition.Kind))
                .ThenBy(row => row.Definition.ClientId is not null)
                .ThenBy(row => row.Definition.SortOrder)
                .ThenBy(row => row.Definition.Id)
                .Select(ToSummary),
        ];
    }

    /// <inheritdoc />
    public async Task<AiDefinition?> FindAsync(AiDefinitionOwner owner, Guid definitionId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var row = await this.Summaries(owner, definitionId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var content = await this.FindVersionAsync(definitionId, row.Definition.CurrentVersion, ct).ConfigureAwait(false);
        return content is null ? null : new AiDefinition(ToSummary(row), content);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiDefinitionVersionSummary>> ListVersionsAsync(Guid definitionId, CancellationToken ct = default) =>
        await db.AiDefinitionVersions.AsNoTracking()
            .Where(version => version.DefinitionId == definitionId)
            .OrderByDescending(version => version.Version)
            .Select(version => new AiDefinitionVersionSummary(
                version.Version,
                version.Name,
                version.EstimatedTokens,
                version.CreatedAt,
                version.CreatedByUserId,
                db.AppUsers.Where(user => user.Id == version.CreatedByUserId).Select(user => user.Username).FirstOrDefault()))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<AiDefinitionContent?> FindVersionAsync(Guid definitionId, int version, CancellationToken ct = default)
    {
        var stored = await db.AiDefinitionVersions.AsNoTracking()
            .Include(row => row.Files)
            .FirstOrDefaultAsync(row => row.DefinitionId == definitionId && row.Version == version, ct)
            .ConfigureAwait(false);
        return stored is null ? null : AiDefinitionMapping.ToContent(stored);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> ListExcludedAsync(Guid clientId, CancellationToken ct = default) =>
        (await db.ClientAiDefinitionExclusions.AsNoTracking()
            .Where(row => row.ClientId == clientId)
            .Select(row => row.DefinitionId)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiDefinitionVersion>> ReadVersionsAsync(
        IReadOnlyList<AiDefinitionVersionReference> references,
        bool withText,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count == 0)
        {
            return [];
        }

        // The query matches the identifiers and the numbers separately, so it can also return another version of a listed
        // definition, which the filter below removes.
        var ids = references.Select(reference => reference.Id).Distinct().ToList();
        var versions = references.Select(reference => reference.Version).Distinct().ToList();
        var rows = await db.AiDefinitionVersions.AsNoTracking()
            .Where(row => ids.Contains(row.DefinitionId) && versions.Contains(row.Version))
            .Select(row => new
            {
                row.DefinitionId,
                row.Version,
                row.Definition!.ClientId,
                row.Name,
                row.Description,
                Text = withText ? row.Text : string.Empty,
                row.SettingsJson,
                FileCount = row.Files.Count,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var wanted = references.ToHashSet();
        return
        [
            .. from row in rows
            let reference = new AiDefinitionVersionReference(row.DefinitionId, row.Version)
            where wanted.Contains(reference)
            select new AiDefinitionVersion(
                reference,
                row.ClientId is null ? AiDefinitionOwnerKind.Tenant : AiDefinitionOwnerKind.Client,
                AiDefinitionMapping.ToContent(
                    new AiDefinitionVersionRecord { Name = row.Name, Description = row.Description, Text = row.Text, SettingsJson = row.SettingsJson }),
                row.FileCount),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListFilePathsAsync(AiDefinitionVersionReference reference, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var paths = await db.AiDefinitionVersions.AsNoTracking()
            .Where(row => row.DefinitionId == reference.Id && row.Version == reference.Version)
            .SelectMany(row => row.Files.Select(file => file.Path))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. paths.Order(StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public Task<string?> ReadFileAsync(AiDefinitionVersionReference reference, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return db.AiDefinitionVersions.AsNoTracking()
            .Where(row => row.DefinitionId == reference.Id && row.Version == reference.Version)
            .SelectMany(row => row.Files.Where(file => file.Path == path).Select(file => file.Text))
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<(AiDefinitionWriteOutcome Outcome, Guid? DefinitionId)> CreateAsync(AiDefinitionWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var transaction = await this.LockAsync(write.Owner, ct).ConfigureAwait(false);
        if (await this.NameTakenAsync(write, null, ct).ConfigureAwait(false))
        {
            return (AiDefinitionWriteOutcome.NameTaken, null);
        }

        // The time is read after the lock, so a later change never carries an earlier time.
        var now = this.Now();
        var last = await this.Owned(write.Owner, write.Kind).MaxAsync(row => (int?)row.SortOrder, ct).ConfigureAwait(false);
        var definition = new AiDefinitionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = write.Owner.TenantId,
            ClientId = write.Owner.ClientId,
            Kind = AiDefinitionMapping.ToStored(write.Kind),
            Name = write.Content.Name,
            NormalizedName = AiDefinitionMapping.Normalize(write.Content.Name),
            Enabled = write.Enabled ?? true,
            SortOrder = (last ?? -1) + 1,
            CurrentVersion = 1,
            CreatedAt = now,
            CreatedByUserId = write.ActorUserId,
            UpdatedAt = now,
            UpdatedByUserId = write.ActorUserId,
        };
        db.AiDefinitions.Add(definition);
        db.AiDefinitionVersions.Add(AiDefinitionMapping.ToVersion(definition.Id, 1, write.Content, write.EstimatedTokens, write.ActorUserId, now));
        db.TenantAuditEntries.Add(CreationAudit(write.Owner, definition, write.ActorUserId, now));
        await this.CommitAsync(transaction, ct).ConfigureAwait(false);
        return (AiDefinitionWriteOutcome.Saved, definition.Id);
    }

    /// <inheritdoc />
    public async Task<AiDefinitionWriteOutcome> ReplaceAsync(
        Guid definitionId,
        int baseVersion,
        AiDefinitionWrite write,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var transaction = await this.LockAsync(write.Owner, ct).ConfigureAwait(false);
        var definition = await this.Owned(write.Owner, write.Kind).FirstOrDefaultAsync(row => row.Id == definitionId, ct).ConfigureAwait(false);
        if (definition is null)
        {
            return AiDefinitionWriteOutcome.NotFound;
        }

        if (definition.CurrentVersion != baseVersion)
        {
            return AiDefinitionWriteOutcome.Changed;
        }

        if (await this.NameTakenAsync(write, definitionId, ct).ConfigureAwait(false))
        {
            return AiDefinitionWriteOutcome.NameTaken;
        }

        var stored = await this.FindVersionAsync(definitionId, baseVersion, ct).ConfigureAwait(false);
        var sameContent = stored is not null && AiDefinitionMapping.SameContent(stored, write.Content);
        var enabled = write.Enabled ?? definition.Enabled;
        if (sameContent && definition.Enabled == enabled)
        {
            return AiDefinitionWriteOutcome.Saved;
        }

        var now = this.Now();
        if (!sameContent)
        {
            definition.CurrentVersion = baseVersion + 1;
            definition.Name = write.Content.Name;
            definition.NormalizedName = AiDefinitionMapping.Normalize(write.Content.Name);
            db.AiDefinitionVersions.Add(
                AiDefinitionMapping.ToVersion(definitionId, definition.CurrentVersion, write.Content, write.EstimatedTokens, write.ActorUserId, now));
        }

        definition.Enabled = enabled;
        definition.UpdatedAt = now;
        definition.UpdatedByUserId = write.ActorUserId;
        db.TenantAuditEntries.Add(DefinitionAudit(write.Owner, "ai.definition.updated", "Updated", definition, write.ActorUserId, now));
        await this.CommitAsync(transaction, ct).ConfigureAwait(false);
        return AiDefinitionWriteOutcome.Saved;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(AiDefinitionOwner owner, Guid definitionId, Guid? actorUserId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        await using var transaction = await this.LockAsync(owner, ct).ConfigureAwait(false);
        var definition = await this.Owned(owner).FirstOrDefaultAsync(row => row.Id == definitionId, ct).ConfigureAwait(false);
        if (definition is null)
        {
            return false;
        }

        // The exclusions have no foreign key to the definitions, because they also list built-in skills.
        db.ClientAiDefinitionExclusions.RemoveRange(
            await db.ClientAiDefinitionExclusions.Where(row => row.DefinitionId == definitionId).ToListAsync(ct).ConfigureAwait(false));
        db.AiDefinitions.Remove(definition);
        db.TenantAuditEntries.Add(DefinitionAudit(owner, "ai.definition.deleted", "Deleted", definition, actorUserId, this.Now()));
        await this.CommitAsync(transaction, ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> SetOrderAsync(
        AiDefinitionOwner owner,
        AiDefinitionKind kind,
        IReadOnlyList<Guid> definitionIds,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definitionIds);
        await using var transaction = await this.LockAsync(owner, ct).ConfigureAwait(false);
        var definitions = await this.Owned(owner, kind).ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        if (definitionIds.Count != definitions.Count || !definitions.Keys.ToHashSet().SetEquals(definitionIds))
        {
            return false;
        }

        foreach (var (position, definitionId) in definitionIds.Index())
        {
            definitions[definitionId].SortOrder = position;
        }

        if (db.ChangeTracker.HasChanges())
        {
            var kindName = AiDefinitionMapping.ToStored(kind);
            db.TenantAuditEntries.Add(
                AuditEntry(
                    owner,
                    "ai.definition.order_updated",
                    $"Changed the order of the {kindName}s",
                    $"{OwnerDetail(owner)}; kind={kindName}; order={string.Join(", ", definitionIds.Select(id => definitions[id].Name))}",
                    actorUserId,
                    this.Now()));
        }

        await this.CommitAsync(transaction, ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> SetAvailabilityAsync(
        AiDefinitionOwner client,
        AiDefinitionSummary definition,
        bool available,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(definition);

        // The deletion of the definition takes the lock of the tenant, so the definition stays until this change is stored.
        await using var transaction = await this.LockAsync(client with { ClientId = null }, ct).ConfigureAwait(false);
        await LockOwnerAsync(db, client, ct).ConfigureAwait(false);
        if (definition.Owner != AiDefinitionOwnerKind.BuiltIn
            && !await this.Owned(client with { ClientId = null }).AnyAsync(row => row.Id == definition.Id, ct).ConfigureAwait(false))
        {
            return false;
        }

        var exclusion = await db.ClientAiDefinitionExclusions
            .FirstOrDefaultAsync(row => row.ClientId == client.ClientId && row.DefinitionId == definition.Id, ct)
            .ConfigureAwait(false);
        if (available == (exclusion is null))
        {
            return true;
        }

        var now = this.Now();
        if (exclusion is null)
        {
            db.ClientAiDefinitionExclusions.Add(
                new ClientAiDefinitionExclusionRecord
                {
                    ClientId = client.ClientId!.Value,
                    DefinitionId = definition.Id,
                    CreatedAt = now,
                    CreatedByUserId = actorUserId,
                });
        }
        else
        {
            db.ClientAiDefinitionExclusions.Remove(exclusion);
        }

        db.TenantAuditEntries.Add(
            AvailabilityAudit(
                client,
                definition.Id,
                AiDefinitionMapping.ToStored(definition.Kind),
                definition.Name,
                definition.Owner == AiDefinitionOwnerKind.BuiltIn,
                available,
                actorUserId,
                now));
        await this.CommitAsync(transaction, ct).ConfigureAwait(false);
        return true;
    }

    // The definitions of the owner and, for a client, those of its tenant, each with the facts of its newest version. The
    // text and the files stay in the database.
    private IQueryable<SummaryRow> Summaries(AiDefinitionOwner owner, Guid? definitionId) =>
        from definition in db.AiDefinitions.AsNoTracking()
        join version in db.AiDefinitionVersions.AsNoTracking()
            on new { definition.Id, Version = definition.CurrentVersion } equals new { Id = version.DefinitionId, version.Version }
        where definition.TenantId == owner.TenantId && (definition.ClientId == null || definition.ClientId == owner.ClientId)
                                                    && (definitionId == null || definition.Id == definitionId)
        select new SummaryRow(
            definition,
            version.Description,
            version.EstimatedTokens,
            version.Files.Count,
            db.ClientAiDefinitionExclusions.Any(row => row.ClientId == owner.ClientId && row.DefinitionId == definition.Id));

    private IQueryable<AiDefinitionRecord> Owned(AiDefinitionOwner owner) =>
        db.AiDefinitions.Where(row => row.TenantId == owner.TenantId && row.ClientId == owner.ClientId);

    private IQueryable<AiDefinitionRecord> Owned(AiDefinitionOwner owner, AiDefinitionKind kind)
    {
        var stored = AiDefinitionMapping.ToStored(kind);
        return this.Owned(owner).Where(row => row.Kind == stored);
    }

    private Task<bool> NameTakenAsync(AiDefinitionWrite write, Guid? except, CancellationToken ct)
    {
        var name = AiDefinitionMapping.Normalize(write.Content.Name);
        return this.Owned(write.Owner, write.Kind).AnyAsync(row => row.NormalizedName == name && row.Id != except, ct);
    }

    private async Task<IDbContextTransaction?> LockAsync(AiDefinitionOwner owner, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return null;
        }

        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await LockOwnerAsync(db, owner, ct).ConfigureAwait(false);
        return transaction;
    }

    /// <summary>Takes the lock of the owner's definitions until the end of the current transaction.</summary>
    internal static async Task LockOwnerAsync(MeisterProPRDbContext db, AiDefinitionOwner owner, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var key = (owner.ClientId ?? owner.TenantId).ToString("D");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key} || ':ai-definitions', 0))", ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The audit entry of a definition that the owner creates.</summary>
    internal static TenantAuditEntryRecord CreationAudit(AiDefinitionOwner owner, AiDefinitionRecord definition, Guid? actorUserId, DateTimeOffset now) =>
        DefinitionAudit(owner, "ai.definition.created", "Created", definition, actorUserId, now);

    /// <summary>The audit entry of a skill or an agent of the tenant that is switched on or off for the client.</summary>
    internal static TenantAuditEntryRecord AvailabilityAudit(
        AiDefinitionOwner client,
        Guid definitionId,
        string kind,
        string name,
        bool builtIn,
        bool available,
        Guid? actorUserId,
        DateTimeOffset now) =>
        AuditEntry(
            client,
            "ai.definition.availability_updated",
            $"Switched the {kind} '{name}' of {(builtIn ? "ProPR" : "the tenant")} {(available ? "on" : "off")}",
            $"{OwnerDetail(client)}; definitionId={definitionId:D}; kind={kind}; available={(available ? "true" : "false")}",
            actorUserId,
            now);

    private async Task CommitAsync(IDbContextTransaction? transaction, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private static TenantAuditEntryRecord DefinitionAudit(
        AiDefinitionOwner owner,
        string eventType,
        string verb,
        AiDefinitionRecord definition,
        Guid? actorUserId,
        DateTimeOffset now) =>
        AuditEntry(
            owner,
            eventType,
            $"{verb} the {definition.Kind} '{definition.Name}'",
            $"{OwnerDetail(owner)}; definitionId={definition.Id:D}; kind={definition.Kind}; version={definition.CurrentVersion}; "
            + $"enabled={(definition.Enabled ? "true" : "false")}",
            actorUserId,
            now);

    private static TenantAuditEntryRecord AuditEntry(
        AiDefinitionOwner owner,
        string eventType,
        string action,
        string detail,
        Guid? actorUserId,
        DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = owner.TenantId,
            ActorUserId = actorUserId,
            EventType = eventType,
            Summary = ChatAuditText.Shorten(
                owner.ClientId is null ? $"{action}." : $"{action} for client '{owner.DisplayName}'.", ChatAuditText.MaxSummaryLength),
            Detail = ChatAuditText.Shorten(detail, ChatAuditText.MaxDetailLength),
            OccurredAt = now,
        };

    private static string OwnerDetail(AiDefinitionOwner owner) => owner.ClientId is { } clientId ? $"clientId={clientId:D}" : $"tenantId={owner.TenantId:D}";

    private DateTimeOffset Now() => (time ?? TimeProvider.System).GetUtcNow();

    private static AiDefinitionSummary ToSummary(SummaryRow row) =>
        new(
            row.Definition.Id,
            row.Definition.ClientId is null ? AiDefinitionOwnerKind.Tenant : AiDefinitionOwnerKind.Client,
            AiDefinitionMapping.ToKind(row.Definition.Kind),
            row.Definition.Name,
            row.Description,
            row.Definition.Enabled,
            !row.Excluded,
            row.Definition.CurrentVersion,
            row.EstimatedTokens,
            row.FileCount,
            row.Definition.UpdatedAt,
            row.Definition.UpdatedByUserId);

    private sealed record SummaryRow(AiDefinitionRecord Definition, string Description, int EstimatedTokens, int FileCount, bool Excluded);
}
