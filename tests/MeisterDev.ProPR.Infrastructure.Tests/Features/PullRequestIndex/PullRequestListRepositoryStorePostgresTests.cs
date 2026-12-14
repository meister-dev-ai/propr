// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestIndex;

[Collection("PostgresIntegration3")]
public sealed class PullRequestListRepositoryStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._tenantId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Tenants.Add(
            new TenantRecord
            {
                Id = this._tenantId,
                Slug = $"tenant-{this._tenantId:N}",
                DisplayName = "Tenant",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Replace_ChangesTheSelectionOfOneProject_AndKeepsTheOtherProjectsOfTheScope()
    {
        var (clientId, connectionId, scopeId) = await this.SeedAsync();
        var store = this.Store();
        await store.ReplaceAsync(
            clientId, scopeId, "project-a", [Repository(scopeId, "project-a", "1", "Alpha/shop"), Repository(scopeId, "project-a", "2", "Alpha/web")], Now,
            default);
        await store.ReplaceAsync(clientId, scopeId, "project-b", [Repository(scopeId, "project-b", "3", "Beta/api")], Now, default);
        var shop = (await store.ListAsync(clientId, connectionId, default)).Single(selection => selection.Repository.RepositoryId == "1");

        await store.ReplaceAsync(
            clientId, scopeId, "project-a", [Repository(scopeId, "project-a", "1", "Alpha/shop-renamed"), Repository(scopeId, "project-a", "4", "Alpha/docs")],
            Now, default);

        var selections = await store.ListAsync(clientId, connectionId, default);
        Assert.Equal(
            new[] { "Alpha/docs", "Alpha/shop-renamed", "Beta/api" },
            selections.Select(selection => selection.Repository.DisplayPath));
        Assert.Equal(shop.Id, selections.Single(selection => selection.Repository.RepositoryId == "1").Id);
        Assert.All(selections, selection => Assert.Equal(connectionId, selection.ConnectionId));
        Assert.Equal(3, (await store.CountAsync([clientId], default))[clientId]);
    }

    [Fact]
    public async Task AChangeOfTheSelection_MakesTheNextEnumerationOfTheClientDue()
    {
        var (clientId, _, scopeId) = await this.SeedAsync();
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.PullRequestIndexClients.Add(new PullRequestIndexClientRecord { ClientId = clientId, NextSourcesRefreshAt = Now.AddHours(1) });
            await db.SaveChangesAsync();
        }

        await this.Store().ReplaceAsync(clientId, scopeId, "acme", [Repository(scopeId, "acme", "1", "acme/shop")], Now, default);

        await using var check = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(Now, (await check.PullRequestIndexClients.SingleAsync(client => client.ClientId == clientId)).NextSourcesRefreshAt);
    }

    [Fact]
    public async Task Remove_TakesOnlyASelectionOfTheGivenConnection()
    {
        var (clientId, connectionId, scopeId) = await this.SeedAsync();
        var store = this.Store();
        await store.ReplaceAsync(clientId, scopeId, "acme", [Repository(scopeId, "acme", "1", "acme/shop")], Now, default);
        var selection = Assert.Single(await store.ListAsync(clientId, connectionId, default));

        Assert.False(await store.RemoveAsync(clientId, Guid.NewGuid(), selection.Id, Now, default));
        Assert.False(await store.RemoveAsync(Guid.NewGuid(), connectionId, selection.Id, Now, default));
        Assert.True(await store.RemoveAsync(clientId, connectionId, selection.Id, Now, default));

        Assert.Empty(await store.ListAsync(clientId, connectionId, default));
        Assert.False((await store.CountAsync([clientId], default)).ContainsKey(clientId));
    }

    [Fact]
    public async Task ADeletedScope_DropsItsSelection()
    {
        var (clientId, connectionId, scopeId) = await this.SeedAsync();
        await this.Store().ReplaceAsync(clientId, scopeId, "acme", [Repository(scopeId, "acme", "1", "acme/shop")], Now, default);

        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.ClientScmScopes.Where(scope => scope.Id == scopeId).ExecuteDeleteAsync();
        }

        Assert.Empty(await this.Store().ListAsync(clientId, connectionId, default));
    }

    private static PullRequestListRepository Repository(Guid scopeId, string projectKey, string repositoryId, string displayPath) =>
        new(
            scopeId, "https://dev.azure.com/acme", projectKey, repositoryId, projectKey, displayPath, displayPath.Split('/')[1], displayPath.Split('/')[0],
            displayPath);

    private PullRequestListRepositoryStore Store() => new(new ContextFactory(this._dbOptions));

    private async Task<(Guid ClientId, Guid ConnectionId, Guid ScopeId)> SeedAsync()
    {
        var (clientId, connectionId, scopeId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Clients.Add(
            new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.AzureDevOps,
                HostBaseUrl = "https://dev.azure.com",
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Azure DevOps",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        db.ClientScmScopes.Add(
            new ClientScmScopeRecord
            {
                Id = scopeId,
                ClientId = clientId,
                ConnectionId = connectionId,
                ScopeType = "organization",
                ExternalScopeId = $"acme-{scopeId:N}",
                ScopePath = "https://dev.azure.com/acme",
                DisplayName = "acme",
                IsEnabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return (clientId, connectionId, scopeId);
    }

    private sealed class ContextFactory(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
