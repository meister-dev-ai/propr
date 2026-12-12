// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Data.Common;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Tests.Features.TenantData;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Chat;

/// <summary>
///     The store of the chat settings against PostgreSQL: the cascades from the configured model, the connection, the SCM
///     scope and the ProCursor source, the unique default per client and use, and the fallback of the tenant policy. Every
///     test works with its own tenant and client.
/// </summary>
[Collection("PostgresIntegration3")]
public sealed class ChatSettingsStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private NpgsqlConnection _connection = null!;
    private SchemaRowSeeder _seeder = null!;
    private Guid _tenantId;
    private Guid _clientId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._connection = new NpgsqlConnection(fixture.ConnectionString);
        await this._connection.OpenAsync();
        this._seeder = new SchemaRowSeeder(this._connection);

        // The tenant row states no chat policy and no retention period, as a tenant that existed before the chat.
        this._tenantId = (Guid)(await this._seeder.InsertAsync(
            "tenants",
            new Dictionary<string, object> { ["slug"] = $"chat-{Guid.NewGuid():N}", ["display_name"] = "Chat tenant" }))!;
        this._clientId = (Guid)(await this._seeder.InsertAsync(
            "clients",
            new Dictionary<string, object> { ["tenant_id"] = this._tenantId, ["display_name"] = "Acme" }))!;
    }

    public async Task DisposeAsync()
    {
        if (this._connection is not null)
        {
            await this._connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task ATenantWithoutAStatedPolicyFallsBackToTheInstallationVariable_AndAnUnknownValueForbidsChat()
    {
        var client = await this.Store().GetClientAsync(this._clientId);

        Assert.NotNull(client);
        Assert.Equal(this._tenantId, client.TenantId);
        Assert.Equal(ChatPolicy.InstallationDefault, client.Policy);
        Assert.Null(client.RetentionDays);
        Assert.True(client.Policy.AllowsChat(installationDefault: true));
        Assert.False(client.Policy.AllowsChat(installationDefault: false));

        await this.ExecuteAsync($"UPDATE tenants SET chat_policy = 'paused' WHERE id = '{this._tenantId}'");
        var unknown = await this.Store().GetClientAsync(this._clientId);
        Assert.Equal(ChatPolicy.Forbidden, unknown!.Policy);
        Assert.False(unknown.Policy.AllowsChat(installationDefault: true));
    }

    [Fact]
    public async Task ADeletedConfiguredModelOrConnectionRemovesItsRows()
    {
        var (firstConnection, firstModel) = await this.ModelAsync();
        var (secondConnection, secondModel) = await this.ModelAsync();
        await this.ReplaceAsync(
            [new ChatModelUseWrite(firstModel, firstConnection, true, null), new ChatModelUseWrite(secondModel, secondConnection, false, "high")],
            ChatScopeSelection.Default);

        await this.ExecuteAsync($"DELETE FROM ai_configured_models WHERE id = '{firstModel}'");
        Assert.Equal(new[] { secondModel }, (await this.Store().GetSettingsAsync(this._clientId)).Models.Select(row => row.ConfiguredModelId));

        await this.ExecuteAsync($"DELETE FROM ai_connection_profiles WHERE id = '{secondConnection}'");
        Assert.Empty((await this.Store().GetSettingsAsync(this._clientId)).Models);
    }

    [Fact]
    public async Task ADeletedScopeOrProCursorSourceRemovesItsEntries()
    {
        var organization = await this.ScopeAsync("organization");
        var repository = await this.ScopeAsync("repository");
        var source = await this.ProCursorSourceAsync();
        await this.ReplaceAsync(
            [],
            new ChatScopeSelection(
                ChatScmScopeMode.Selected,
                [
                    new ChatScmScopeSelection(organization, [new ChatRepository("acme", "acme", "r-1", "acme/shop")]),
                    new ChatScmScopeSelection(repository, []),
                ],
                ChatProCursorSourceMode.Selected,
                [source]));

        var stored = (await this.Store().GetSettingsAsync(this._clientId)).Scope;
        Assert.Equal(ChatScmScopeMode.Selected, stored.ScmScopeMode);
        Assert.Equal("acme/shop", Assert.Single(Assert.Single(stored.ScmScopes, scope => scope.ScopeId == organization).Repositories).DisplayPath);
        Assert.Equal(new[] { source }, stored.ProCursorSourceIds);

        await this.ExecuteAsync($"DELETE FROM client_scm_scopes WHERE id = '{organization}'");
        await this.ExecuteAsync($"DELETE FROM procursor_knowledge_sources WHERE id = '{source}'");

        var after = (await this.Store().GetSettingsAsync(this._clientId)).Scope;
        Assert.Equal(new[] { repository }, after.ScmScopes.Select(scope => scope.ScopeId));
        Assert.Empty(after.ProCursorSourceIds);
        Assert.Equal(1L, await this.CountAsync($"SELECT count(*) FROM client_chat_scope_entries WHERE client_id = '{this._clientId}'"));
    }

    [Fact]
    public async Task TheUniqueIndexRefusesASecondDefaultPerClientAndUse()
    {
        var (connection, first) = await this.ModelAsync();
        var (_, second) = await this.ModelAsync();
        var (_, fix) = await this.ModelAsync();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ClientAiModelUses.Add(this.Row(connection, first, ClientAiModelUse.Chat));
        db.ClientAiModelUses.Add(this.Row(connection, fix, ClientAiModelUse.Fix));
        await db.SaveChangesAsync();

        db.ClientAiModelUses.Add(this.Row(connection, second, ClientAiModelUse.Chat));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    // A replacement changes the default from one model to another and leaves the models of the use fix.
    [Fact]
    public async Task AReplacementKeepsTheModelsOfOtherUses_MovesTheDefault_AndWritesTheAuditEntry()
    {
        var (connection, first) = await this.ModelAsync();
        var (_, second) = await this.ModelAsync();
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.ClientAiModelUses.Add(this.Row(connection, first, ClientAiModelUse.Fix));
            await db.SaveChangesAsync();
        }

        await this.ReplaceAsync(
            [new ChatModelUseWrite(first, connection, true, null), new ChatModelUseWrite(second, connection, false, null)], ChatScopeSelection.Default);
        await this.ReplaceAsync(
            [new ChatModelUseWrite(first, connection, false, null), new ChatModelUseWrite(second, connection, true, null)], ChatScopeSelection.Default);

        var settings = await this.Store().GetSettingsAsync(this._clientId);
        Assert.Equal(second, Assert.Single(settings.Models, row => row.IsDefault).ConfiguredModelId);
        Assert.Equal(ChatScopeSelection.Default.ScmScopeMode, settings.Scope.ScmScopeMode);
        Assert.NotNull(settings.UpdatedAt);
        Assert.Equal(
            1L,
            await this.CountAsync($"SELECT count(*) FROM client_ai_model_uses WHERE client_id = '{this._clientId}' AND use = 'fix'"));
        Assert.Equal(
            2L,
            await this.CountAsync(
                $"SELECT count(*) FROM tenant_audit_entries WHERE tenant_id = '{this._tenantId}' AND event_type = 'client.chat_settings.updated'"));
    }

    [Fact]
    public async Task TheScopeCandidatesAreTheEnabledScopesOfActiveConnectionsWithTheirIndexedRepositories()
    {
        var connection = (Guid)(await this._seeder.InsertAsync(
            "client_scm_connections",
            new Dictionary<string, object> { ["client_id"] = this._clientId, ["display_name"] = "Forgejo", ["is_active"] = true }))!;
        var inactive = (Guid)(await this._seeder.InsertAsync(
            "client_scm_connections",
            new Dictionary<string, object> { ["client_id"] = this._clientId, ["display_name"] = "Old", ["is_active"] = false }))!;
        var enabled = await this.ScopeAsync("organization", connection);
        var disabled = await this.ScopeAsync("organization", connection, enabled: false);
        await this.ScopeAsync("organization", inactive);
        await this._seeder.InsertAsync(
            "pull_request_index_sources",
            new Dictionary<string, object>
            {
                ["client_id"] = this._clientId,
                ["connection_id"] = connection,
                ["provider_scope_path"] = "acme",
                ["provider_project_key"] = "acme",
                ["repository_id"] = "r-1",
                ["display_path"] = "acme/shop",
                ["scope_ids"] = new[] { enabled, disabled },
            });

        var candidates = await this.Store().ListScopeCandidatesAsync(this._clientId);

        var candidate = Assert.Single(candidates);
        Assert.Equal(enabled, candidate.ScopeId);
        Assert.Equal(new ChatRepository("acme", "acme", "r-1", "acme/shop"), Assert.Single(candidate.Repositories));
    }

    private ChatSettingsStore Store() => new(new MeisterProPRDbContext(this._dbOptions));

    // After the first query of the read, a second connection replaces the settings as a client administrator does in
    // another request: another default model, the scope mode all and no scope entries. The models, the settings row and
    // the scope entries come from the snapshot of the first query, so the answer is the state before the write.
    [Fact]
    public async Task TheSettingsAreReadFromOneSnapshot()
    {
        var (connection, first) = await this.ModelAsync();
        var (secondConnection, second) = await this.ModelAsync();
        var scope = await this.ScopeAsync("organization");
        await this.ReplaceAsync(
            [new ChatModelUseWrite(first, connection, true, null)],
            new ChatScopeSelection(ChatScmScopeMode.Selected, [new ChatScmScopeSelection(scope, [])], ChatProCursorSourceMode.None, []));
        var writer = new WriterAfterFirstQuery(() => this.ExecuteOnOwnConnectionAsync(
            $"""
             DELETE FROM client_ai_model_uses WHERE client_id = '{this._clientId}';
             INSERT INTO client_ai_model_uses (id, client_id, connection_id, configured_model_id, use, is_default, updated_at)
             VALUES ('{Guid.NewGuid()}', '{this._clientId}', '{secondConnection}', '{second}', 'chat', true, now());
             UPDATE client_chat_settings SET scm_scope_mode = 'all', procursor_source_mode = 'all' WHERE client_id = '{this._clientId}';
             DELETE FROM client_chat_scope_entries WHERE client_id = '{this._clientId}';
             """));
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(writer)
            .Options;

        var stored = await new ChatSettingsStore(new MeisterProPRDbContext(options)).GetSettingsAsync(this._clientId);

        Assert.Equal(1, writer.Writes);
        Assert.Equal(first, Assert.Single(stored.Models).ConfiguredModelId);
        Assert.Equal(ChatScmScopeMode.Selected, stored.Scope.ScmScopeMode);
        Assert.Equal(ChatProCursorSourceMode.None, stored.Scope.ProCursorSourceMode);
        Assert.Equal(scope, Assert.Single(stored.Scope.ScmScopes).ScopeId);
        var after = await this.Store().GetSettingsAsync(this._clientId);
        Assert.Equal(second, Assert.Single(after.Models).ConfiguredModelId);
        Assert.Equal(ChatScmScopeMode.All, after.Scope.ScmScopeMode);
    }

    // The caller saw chat allowed, and the tenant forbids it before the replacement starts. The store reads the policy
    // again and writes nothing.
    [Fact]
    public async Task AReplacementAfterTheTenantForbadeChatWritesNothing()
    {
        var (connection, model) = await this.ModelAsync();
        await this.ExecuteAsync($"UPDATE tenants SET chat_policy = 'forbidden' WHERE id = '{this._tenantId}'");
        var audits = await this.AuditCountAsync();

        var outcome = await this.ReplaceAsync([new ChatModelUseWrite(model, connection, true, null)], ChatScopeSelection.Default);

        Assert.Equal(ChatSettingsWriteOutcome.ChatDisabled, outcome);
        Assert.Empty((await this.Store().GetSettingsAsync(this._clientId)).Models);
        Assert.Equal(audits, await this.AuditCountAsync());
    }

    // A tenant update that forbids chat holds the tenant row when the replacement starts. The replacement waits for the
    // share lock on the tenant row, reads the committed policy and writes nothing. Without the lock, the replacement would
    // read the policy before the update commits and store the settings.
    [Fact]
    public async Task AReplacementWaitsForATenantUpdateThatForbidsChat()
    {
        var (connection, model) = await this.ModelAsync();
        await using var tenantUpdate = new NpgsqlConnection(fixture.ConnectionString);
        await tenantUpdate.OpenAsync();
        await using var transaction = await tenantUpdate.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand($"UPDATE tenants SET chat_policy = 'forbidden' WHERE id = '{this._tenantId}'", tenantUpdate, transaction))
        {
            await update.ExecuteNonQueryAsync();
        }

        var replacement = this.ReplaceAsync([new ChatModelUseWrite(model, connection, true, null)], ChatScopeSelection.Default);
        await this.WaitUntilALockWaitAsync(replacement);
        await transaction.CommitAsync();

        Assert.Equal(ChatSettingsWriteOutcome.ChatDisabled, await replacement.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Empty((await this.Store().GetSettingsAsync(this._clientId)).Models);
    }

    // The audit entry is the last write of a replacement. When it fails, the transaction rolls back the deleted and the
    // inserted rows, so the stored settings stay as they were.
    [Fact]
    public async Task AReplacementThatFailsPartwayLeavesTheStoredSettings()
    {
        var (connection, first) = await this.ModelAsync();
        var (_, second) = await this.ModelAsync();
        var scope = await this.ScopeAsync("organization");
        await this.ReplaceAsync(
            [new ChatModelUseWrite(first, connection, true, null)],
            new ChatScopeSelection(ChatScmScopeMode.Selected, [new ChatScmScopeSelection(scope, [])], ChatProCursorSourceMode.None, []));
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(new FailingAuditInsert())
            .Options;
        var failing = new ChatSettingsStore(new MeisterProPRDbContext(options));

        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => failing.ReplaceAsync(
            this.Replacement([new ChatModelUseWrite(second, connection, true, null)], ChatScopeSelection.Default)));
        Assert.Equal("The audit entry could not be written.", failure.InnerException?.Message);

        var stored = await this.Store().GetSettingsAsync(this._clientId);
        Assert.Equal(first, Assert.Single(stored.Models).ConfiguredModelId);
        Assert.Equal(ChatScmScopeMode.Selected, stored.Scope.ScmScopeMode);
        Assert.Equal(scope, Assert.Single(stored.Scope.ScmScopes).ScopeId);
    }

    // A replacement with long names writes an audit entry that fits the summary and the detail columns.
    [Fact]
    public async Task TheAuditEntryOfALongClientNameAndALongDetailFitsTheColumns()
    {
        var (connection, model) = await this.ModelAsync();
        var replacement = this.Replacement([new ChatModelUseWrite(model, connection, true, null)], ChatScopeSelection.Default) with
        {
            Client = new ChatClientContext(this._clientId, new string('A', 400), this._tenantId, ChatPolicy.Allowed, null),
            AuditDetail = new string('d', 3000),
        };

        Assert.Equal(ChatSettingsWriteOutcome.Saved, await this.Store().ReplaceAsync(replacement));

        await using var command = new NpgsqlCommand(
            $"SELECT length(summary), length(detail), right(summary, 4) FROM tenant_audit_entries WHERE tenant_id = '{this._tenantId}' AND event_type = 'client.chat_settings.updated'",
            this._connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(ChatAuditText.MaxSummaryLength, reader.GetInt32(0));
        Assert.Equal(ChatAuditText.MaxDetailLength, reader.GetInt32(1));
        Assert.Equal("A…'.", reader.GetString(2));
    }

    // A replacement that waits for the lock of the client takes its write time after the lock. The clock moves while the
    // replacement waits, and the stored time and the time of the audit entry are the time after the lock. With a time
    // read before the lock, a replacement that commits later could carry an earlier time than the one before it.
    [Fact]
    public async Task AReplacementTakesItsWriteTimeAfterTheClientLock()
    {
        var (connection, model) = await this.ModelAsync();
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero));
        await using var holder = new NpgsqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await this.ClientLockAsync(holder, take: true);
        var store = new ChatSettingsStore(new MeisterProPRDbContext(this._dbOptions), clock);

        var replacement = store.ReplaceAsync(this.Replacement([new ChatModelUseWrite(model, connection, true, null)], ChatScopeSelection.Default));
        await this.WaitUntilALockWaitAsync(replacement, "pg_advisory_xact_lock");
        clock.Now = clock.Now.AddMinutes(5);
        await this.ClientLockAsync(holder, take: false);

        Assert.Equal(ChatSettingsWriteOutcome.Saved, await replacement.WaitAsync(TimeSpan.FromSeconds(30)));
        await using var command = new NpgsqlCommand(
            $"""
             SELECT (SELECT updated_at FROM client_chat_settings WHERE client_id = '{this._clientId}'),
                    (SELECT occurred_at FROM tenant_audit_entries WHERE tenant_id = '{this._tenantId}' AND event_type = 'client.chat_settings.updated')
             """,
            this._connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(clock.Now, reader.GetFieldValue<DateTimeOffset>(0));
        Assert.Equal(clock.Now, reader.GetFieldValue<DateTimeOffset>(1));
    }

    // The caller validated the scope, and an administrator deletes it while the replacement waits for the lock of the
    // client. The insert of its entry fails the foreign key. The store rolls the replacement back and refuses it, and the
    // stored settings and the audit history stay as they were.
    [Fact]
    public async Task AScopeDeletedBeforeTheInsertRefusesTheReplacementAndKeepsTheStoredSettings()
    {
        var (connection, model) = await this.ModelAsync();
        var kept = await this.ScopeAsync("organization");
        var deleted = await this.ScopeAsync("organization");
        await this.ReplaceAsync(
            [new ChatModelUseWrite(model, connection, true, null)],
            new ChatScopeSelection(ChatScmScopeMode.Selected, [new ChatScmScopeSelection(kept, [])], ChatProCursorSourceMode.None, []));
        var audits = await this.AuditCountAsync();
        await using var holder = new NpgsqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await this.ClientLockAsync(holder, take: true);

        var replacement = this.Store().ReplaceAsync(
            this.Replacement(
                [new ChatModelUseWrite(model, connection, true, null)],
                new ChatScopeSelection(ChatScmScopeMode.Selected, [new ChatScmScopeSelection(deleted, [])], ChatProCursorSourceMode.None, [])));
        await this.WaitUntilALockWaitAsync(replacement, "pg_advisory_xact_lock");
        await this.ExecuteAsync($"DELETE FROM client_scm_scopes WHERE id = '{deleted}'");
        await this.ClientLockAsync(holder, take: false);

        Assert.Equal(ChatSettingsWriteOutcome.Invalid, await replacement.WaitAsync(TimeSpan.FromSeconds(30)));
        var stored = await this.Store().GetSettingsAsync(this._clientId);
        Assert.Equal(model, Assert.Single(stored.Models).ConfiguredModelId);
        Assert.Equal(kept, Assert.Single(stored.Scope.ScmScopes).ScopeId);
        Assert.Equal(audits, await this.AuditCountAsync());
    }

    private Task<ChatSettingsWriteOutcome> ReplaceAsync(IReadOnlyList<ChatModelUseWrite> models, ChatScopeSelection scope) =>
        this.Store().ReplaceAsync(this.Replacement(models, scope));

    // The tenant row states no policy, so the installation value decides; it allows chat here.
    private ChatSettingsReplacement Replacement(IReadOnlyList<ChatModelUseWrite> models, ChatScopeSelection scope) =>
        new(
            new ChatClientContext(this._clientId, "Acme", this._tenantId, ChatPolicy.Allowed, null),
            models,
            scope,
            null,
            "chatModels=test",
            InstallationAllowsChat: true);

    private async Task<long> AuditCountAsync() =>
        await this.CountAsync($"SELECT count(*) FROM tenant_audit_entries WHERE tenant_id = '{this._tenantId}'");

    // Waits until a connection of the test database waits for a lock in a statement that contains the given text: the
    // replacement waiting for the share lock on the tenant row (FOR SHARE) or for the lock of the client
    // (pg_advisory_xact_lock). Fails when the replacement ends first.
    private async Task WaitUntilALockWaitAsync(Task replacement, string statement = "FOR SHARE")
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            Assert.False(replacement.IsCompleted, "The replacement did not wait for the lock.");
            var waiting = await this.CountAsync(
                $"SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE '%{statement}%' AND datname = current_database()");
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("The replacement did not reach the lock.");
    }

    // Takes or releases the lock of the client that a replacement takes, on a connection of the test.
    private async Task ClientLockAsync(NpgsqlConnection connection, bool take)
    {
        var function = take ? "pg_advisory_lock" : "pg_advisory_unlock";
        await using var command = new NpgsqlCommand(
            $"SELECT {function}(hashtextextended('{this._clientId:D}:client-chat-settings', 0))",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteOnOwnConnectionAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private ClientAiModelUseRecord Row(Guid connection, Guid model, ClientAiModelUse use) => new()
    {
        Id = Guid.NewGuid(),
        ClientId = this._clientId,
        ConnectionId = connection,
        ConfiguredModelId = model,
        Use = use,
        IsDefault = true,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private async Task<(Guid Connection, Guid Model)> ModelAsync()
    {
        var connection = (Guid)(await this._seeder.InsertAsync(
            "ai_connection_profiles",
            new Dictionary<string, object> { ["client_id"] = this._clientId, ["display_name"] = $"Connection {Guid.NewGuid():N}" }))!;
        var model = (Guid)(await this._seeder.InsertAsync(
            "ai_configured_models",
            new Dictionary<string, object> { ["connection_profile_id"] = connection }))!;
        return (connection, model);
    }

    private async Task<Guid> ScopeAsync(string type, Guid? connection = null, bool enabled = true)
    {
        var values = new Dictionary<string, object>
        {
            ["client_id"] = this._clientId,
            ["scope_type"] = type,
            ["is_enabled"] = enabled,
        };
        if (connection is { } id)
        {
            values["connection_id"] = id;
        }

        return (Guid)(await this._seeder.InsertAsync("client_scm_scopes", values))!;
    }

    private async Task<Guid> ProCursorSourceAsync() =>
        (Guid)(await this._seeder.InsertAsync(
            "procursor_knowledge_sources",
            new Dictionary<string, object> { ["client_id"] = this._clientId, ["is_enabled"] = true }))!;

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, this._connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Runs the write once, after the first query of the store, outside the transaction of the store. The write commits
    // before the next query of the store starts.
    private sealed class WriterAfterFirstQuery(Func<Task> write) : DbCommandInterceptor
    {
        public int Writes { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (this.Writes == 0 && command.CommandText.Contains("client_ai_model_uses", StringComparison.Ordinal))
            {
                this.Writes++;
                await write();
            }

            return result;
        }
    }

    // A clock that stands still until the test moves it.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => this.Now;
    }

    // Fails the insert of the audit entry, which is the last write of a replacement.
    private sealed class FailingAuditInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO tenant_audit_entries", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The audit entry could not be written.")
                : ValueTask.FromResult(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO tenant_audit_entries", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The audit entry could not be written.")
                : ValueTask.FromResult(result);
    }
}
