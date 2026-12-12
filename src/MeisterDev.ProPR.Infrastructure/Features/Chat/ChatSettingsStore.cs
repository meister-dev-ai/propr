// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Data;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>Keeps the chat settings of the clients and the chat permission of tenant connections in PostgreSQL.</summary>
/// <remarks>
///     A replacement takes a transaction lock per client, so two replacements of the same client run one after the other
///     and the unique index on the default model of a client and use is not reached by a race. It checks the chat policy
///     of the tenant again under a share lock on the tenant row. Each change writes its entry into the audit history of the
///     tenant in the same transaction.
/// </remarks>
public sealed class ChatSettingsStore(MeisterProPRDbContext db, TimeProvider? time = null) : IChatSettingsStore
{
    /// <inheritdoc />
    public Task<ChatClientContext?> GetClientAsync(Guid clientId, CancellationToken ct = default) =>
        db.Clients.AsNoTracking()
            .Where(client => client.Id == clientId)
            .Select(client => new ChatClientContext(
                client.Id,
                client.DisplayName,
                client.TenantId,
                client.Tenant!.ChatPolicy,
                client.Tenant.ChatRetentionDays))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    ///     A replacement deletes and inserts the models, the settings row and the scope entries in one transaction. The
    ///     three reads run in one repeatable-read transaction, so they see the same snapshot, and one answer does not
    ///     combine the models of one replacement with the scope of another.
    /// </remarks>
    public async Task<ChatStoredSettings> GetSettingsAsync(Guid clientId, CancellationToken ct = default)
    {
        await using var snapshot = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false)
            : null;
        var stored = await this.ReadSettingsAsync(clientId, ct).ConfigureAwait(false);
        if (snapshot is not null)
        {
            await snapshot.CommitAsync(ct).ConfigureAwait(false);
        }

        return stored;
    }

    private async Task<ChatStoredSettings> ReadSettingsAsync(Guid clientId, CancellationToken ct)
    {
        var models = await db.ClientAiModelUses.AsNoTracking()
            .Where(row => row.ClientId == clientId && row.Use == ClientAiModelUse.Chat)
            .OrderByDescending(row => row.IsDefault)
            .ThenBy(row => row.UpdatedAt)
            .Select(row => new ChatModelUseRow(row.ConfiguredModelId, row.ConnectionId, row.IsDefault, row.ReasoningLevel))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var settings = await db.ClientChatSettings.AsNoTracking()
            .FirstOrDefaultAsync(row => row.ClientId == clientId, ct)
            .ConfigureAwait(false);
        if (settings is null)
        {
            return new ChatStoredSettings(models, ChatScopeSelection.Default, null, null);
        }

        var entries = await db.ClientChatScopeEntries.AsNoTracking()
            .Where(entry => entry.ClientId == clientId)
            .OrderBy(entry => entry.CreatedAt)
            .ThenBy(entry => entry.DisplayPath)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var scopes = entries
            .Where(entry => entry.Kind == ClientChatScopeEntryRecord.ScmScopeKind)
            .Select(entry => new ChatScmScopeSelection(
                entry.ScmScopeId!.Value,
                [
                    .. entries
                        .Where(repository => repository.Kind == ClientChatScopeEntryRecord.RepositoryKind
                                             && repository.ScmScopeId == entry.ScmScopeId)
                        .Select(repository => new ChatRepository(
                            repository.ProviderScopePath!,
                            repository.ProviderProjectKey!,
                            repository.RepositoryId!,
                            repository.DisplayPath!)),
                ]))
            .ToList();
        var sources = entries
            .Where(entry => entry.Kind == ClientChatScopeEntryRecord.ProCursorSourceKind)
            .Select(entry => entry.ProCursorSourceId!.Value)
            .ToList();
        return new ChatStoredSettings(
            models,
            new ChatScopeSelection(settings.ScmScopeMode, scopes, settings.ProCursorSourceMode, sources),
            settings.UpdatedAt,
            settings.UpdatedByUserId);
    }

    /// <inheritdoc />
    public Task<ChatModelUseRow?> GetModelUseAsync(
        Guid clientId,
        Guid configuredModelId,
        ClientAiModelUse use,
        CancellationToken ct = default) =>
        db.ClientAiModelUses.AsNoTracking()
            .Where(row => row.ClientId == clientId && row.ConfiguredModelId == configuredModelId && row.Use == use)
            .Select(row => new ChatModelUseRow(row.ConfiguredModelId, row.ConnectionId, row.IsDefault, row.ReasoningLevel))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChatScopeCandidate>> ListScopeCandidatesAsync(Guid clientId, CancellationToken ct = default)
    {
        var scopes = await (
                from scope in db.ClientScmScopes.AsNoTracking()
                join connection in db.ClientScmConnections.AsNoTracking() on scope.ConnectionId equals connection.Id
                where scope.ClientId == clientId && scope.IsEnabled && connection.ClientId == clientId && connection.IsActive
                orderby connection.DisplayName, scope.DisplayName
                select new
                {
                    scope.Id,
                    scope.ConnectionId,
                    ConnectionName = connection.DisplayName,
                    connection.Provider,
                    scope.ScopeType,
                    scope.ScopePath,
                    scope.DisplayName,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (scopes.Count == 0)
        {
            return [];
        }

        var sources = await db.PullRequestIndexSources.AsNoTracking()
            .Where(source => source.ClientId == clientId)
            .Select(source => new
            {
                source.ConnectionId,
                source.ProviderScopePath,
                source.ProviderProjectKey,
                source.RepositoryId,
                source.DisplayPath,
                source.ScopeIds,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. scopes.Select(scope => new ChatScopeCandidate(
                scope.Id,
                scope.ConnectionId,
                scope.ConnectionName,
                scope.Provider,
                scope.ScopeType,
                scope.ScopePath,
                scope.DisplayName,
                [
                    .. sources
                        .Where(source => source.ConnectionId == scope.ConnectionId && source.ScopeIds.Contains(scope.Id))
                        .OrderBy(source => source.DisplayPath, StringComparer.OrdinalIgnoreCase)
                        .Select(source => new ChatRepository(
                            source.ProviderScopePath,
                            source.ProviderProjectKey,
                            source.RepositoryId,
                            source.DisplayPath)),
                ])),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChatProCursorSourceCandidate>> ListProCursorSourcesAsync(Guid clientId, CancellationToken ct = default) =>
        await db.ProCursorKnowledgeSources.AsNoTracking()
            .Where(source => source.ClientId == clientId && source.IsEnabled)
            .OrderBy(source => source.DisplayName)
            .Select(source => new ChatProCursorSourceCandidate(source.Id, source.DisplayName, source.SourceKind))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ChatSettingsWriteOutcome> ReplaceAsync(ChatSettingsReplacement replacement, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        var clientId = replacement.Client.ClientId;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;
        if (transaction is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({clientId.ToString("D")} || ':client-chat-settings', 0))",
                    ct)
                .ConfigureAwait(false);
        }

        // The caller checked the policy before it validated the settings, and a tenant administrator can forbid chat in
        // the meantime. The policy is read again here. FOR SHARE holds the tenant row until the commit, and an update of
        // the tenant row waits for that lock, so a change of the policy either commits before this read or after the
        // replacement.
        var policy = await this.ReadPolicyForReplacementAsync(replacement.Client.TenantId, transaction is not null, ct).ConfigureAwait(false);
        if (policy is not { } current || !current.AllowsChat(replacement.InstallationAllowsChat))
        {
            return ChatSettingsWriteOutcome.ChatDisabled;
        }

        // The write time is read after the lock, so a replacement that commits later never carries an earlier time, and
        // the updated time and the audit history keep the order of the commits.
        var now = (time ?? TimeProvider.System).GetUtcNow();

        // The old rows are deleted in their own write, so the unique indexes never see an old and a new row of the same
        // model or default at once.
        db.ClientAiModelUses.RemoveRange(
            await db.ClientAiModelUses
                .Where(row => row.ClientId == clientId && row.Use == ClientAiModelUse.Chat)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        db.ClientChatScopeEntries.RemoveRange(await db.ClientChatScopeEntries.Where(entry => entry.ClientId == clientId).ToListAsync(ct).ConfigureAwait(false));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        foreach (var model in replacement.Models)
        {
            db.ClientAiModelUses.Add(
                new ClientAiModelUseRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = clientId,
                    ConnectionId = model.ConnectionId,
                    ConfiguredModelId = model.ConfiguredModelId,
                    Use = ClientAiModelUse.Chat,
                    IsDefault = model.IsDefault,
                    ReasoningLevel = model.ReasoningLevel,
                    UpdatedAt = now,
                    UpdatedByUserId = replacement.ActorUserId,
                });
        }

        var settings = await db.ClientChatSettings.FirstOrDefaultAsync(row => row.ClientId == clientId, ct).ConfigureAwait(false);
        if (settings is null)
        {
            settings = new ClientChatSettingsRecord { ClientId = clientId };
            db.ClientChatSettings.Add(settings);
        }

        settings.ScmScopeMode = replacement.Scope.ScmScopeMode;
        settings.ProCursorSourceMode = replacement.Scope.ProCursorSourceMode;
        settings.UpdatedAt = now;
        settings.UpdatedByUserId = replacement.ActorUserId;
        foreach (var entry in ToEntries(clientId, replacement.Scope, now))
        {
            db.ClientChatScopeEntries.Add(entry);
        }

        db.TenantAuditEntries.Add(
            new TenantAuditEntryRecord
            {
                Id = Guid.NewGuid(),
                TenantId = replacement.Client.TenantId,
                ActorUserId = replacement.ActorUserId,
                EventType = "client.chat_settings.updated",
                Summary = ChatAuditText.SettingsSummary(replacement.Client.ClientDisplayName),
                Detail = ChatAuditText.Shorten(replacement.AuditDetail, ChatAuditText.MaxDetailLength),
                OccurredAt = now,
            });
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
                                                  {
                                                      SqlState: PostgresErrorCodes.ForeignKeyViolation,
                                                  })
        {
            // The caller validated the models and the scope before the transaction. A model, a connection, an SCM scope
            // or a ProCursor source deleted since then fails the foreign key of its new row. The replacement is rolled
            // back and refused, and the stored settings stay as they were.
            if (transaction is not null)
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            return ChatSettingsWriteOutcome.Invalid;
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return ChatSettingsWriteOutcome.Saved;
    }

    /// <inheritdoc />
    public async Task<ConnectionChatUse?> SetConnectionChatUseAsync(
        Guid tenantId,
        Guid connectionId,
        bool allowed,
        Guid? actorUserId,
        CancellationToken ct = default)
    {
        var connection = await db.AiConnectionProfiles
            .FirstOrDefaultAsync(profile => profile.Id == connectionId && profile.TenantId == tenantId, ct)
            .ConfigureAwait(false);
        if (connection is null)
        {
            return null;
        }

        if (connection.ChatUseAllowed == allowed)
        {
            return new ConnectionChatUse(connectionId, allowed);
        }

        // The configuration revision and the change time stay: the permission changes neither the provider nor the
        // credential, so a review that runs on the connection keeps its configuration.
        connection.ChatUseAllowed = allowed;
        db.TenantAuditEntries.Add(
            new TenantAuditEntryRecord
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ActorUserId = actorUserId,
                EventType = "ai.connection.chat_use_updated",
                Summary = allowed
                    ? $"Allowed chat on AI connection '{connection.DisplayName}'."
                    : $"Forbade chat on AI connection '{connection.DisplayName}'.",
                Detail = $"connectionId={connectionId}; chatUseAllowed={allowed}",
                OccurredAt = (time ?? TimeProvider.System).GetUtcNow(),
            });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new ConnectionChatUse(connectionId, allowed);
    }

    // Returns the chat policy of the tenant, or null when the tenant no longer exists. In a transaction on PostgreSQL, the
    // read takes a share lock on the tenant row that lasts until the end of the transaction.
    private async Task<ChatPolicy?> ReadPolicyForReplacementAsync(Guid tenantId, bool locked, CancellationToken ct)
    {
        if (!locked)
        {
            return await db.Tenants.AsNoTracking()
                .Where(tenant => tenant.Id == tenantId)
                .Select(tenant => (ChatPolicy?)tenant.ChatPolicy)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        // The query is not composed further, so PostgreSQL receives the locking clause as written.
        var tenants = await db.Tenants
            .FromSqlInterpolated($"SELECT * FROM tenants WHERE id = {tenantId} FOR SHARE")
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return tenants.Count == 0 ? null : tenants[0].ChatPolicy;
    }

    private static IEnumerable<ClientChatScopeEntryRecord> ToEntries(Guid clientId, ChatScopeSelection scope, DateTimeOffset now)
    {
        foreach (var selection in scope.ScmScopes)
        {
            yield return new ClientChatScopeEntryRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Kind = ClientChatScopeEntryRecord.ScmScopeKind,
                ScmScopeId = selection.ScopeId,
                CreatedAt = now,
            };
            foreach (var repository in selection.Repositories)
            {
                yield return new ClientChatScopeEntryRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = clientId,
                    Kind = ClientChatScopeEntryRecord.RepositoryKind,
                    ScmScopeId = selection.ScopeId,
                    ProviderScopePath = repository.ProviderScopePath,
                    ProviderProjectKey = repository.ProviderProjectKey,
                    RepositoryId = repository.RepositoryId,
                    DisplayPath = repository.DisplayPath,
                    CreatedAt = now,
                };
            }
        }

        foreach (var sourceId in scope.ProCursorSourceIds)
        {
            yield return new ClientChatScopeEntryRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Kind = ClientChatScopeEntryRecord.ProCursorSourceKind,
                ProCursorSourceId = sourceId,
                CreatedAt = now,
            };
        }
    }
}
