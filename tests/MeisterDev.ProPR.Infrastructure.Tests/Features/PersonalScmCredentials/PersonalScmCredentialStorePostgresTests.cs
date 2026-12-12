// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PersonalScmCredentials;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PersonalScmCredentials;

[Collection("PostgresIntegration3")]
public sealed class PersonalScmCredentialStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private DbContextOptions<MeisterProPRDbContext> _options = null!;
    private Guid _userId;
    private string _host = null!;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;

        // Every test works on its own host, so targets of other tests in the shared database never appear.
        this._host = $"https://git-{Guid.NewGuid():N}.example.com";
        this._userId = Guid.NewGuid();
        await using var db = this.NewContext();
        db.Set<AppUserRecord>().Add(
            new AppUserRecord
            {
                Id = this._userId,
                Username = $"scm-user-{this._userId:N}",
                GlobalRole = AppUserRole.User,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AddAsync_ThenGetAsync_ReturnsTheTokenWithItsSelection()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.Selected, new PersonalScmRepository("7", "acme/shop", "shop"));
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);

        Assert.NotNull(stored);
        Assert.Equal("protected", stored.ProtectedToken);
        Assert.Equal(PersonalScmRepositorySelection.Selected, stored.Credential.RepositorySelection);
        Assert.Equal("acme/shop", Assert.Single(stored.Credential.Repositories).ProjectPath);
    }

    [Fact]
    public async Task GetAsync_TokenOfAnotherUser_ReturnsNull()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.All);
        await using var db = this.NewContext();
        var store = new PersonalScmCredentialStore(db);
        await store.AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);

        Assert.Null(await store.GetAsync(Guid.NewGuid(), credential.Id, default));
        Assert.False(await store.DeleteAsync(Guid.NewGuid(), credential.Id, default));
    }

    [Fact]
    public async Task UpdateAsync_ReplacesTheSelectionAndKeepsTheTokenWhenNoneIsGiven()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.Selected, new PersonalScmRepository("7", "acme/shop", "shop"));
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        await using (var db = this.NewContext())
        {
            var updated = credential with
            {
                DisplayName = "Renamed",
                Repositories = [new PersonalScmRepository("8", "acme/billing", "billing"), new PersonalScmRepository("9", "acme/docs", "docs")],
            };
            Assert.Equal(
                PersonalScmCredentialUpdateResult.Updated,
                await new PersonalScmCredentialStore(db).UpdateAsync(this._userId, updated, "protected", null, default));
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Equal("Renamed", stored.Credential.DisplayName);
        Assert.Equal("protected", stored.ProtectedToken);
        Assert.Equal(["acme/billing", "acme/docs"], stored.Credential.Repositories.Select(repository => repository.ProjectPath));
    }

    [Fact]
    public async Task UpdateAsync_TokenReplacedSinceTheCheck_WritesNothing()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.All);
        await using (var db = this.NewContext())
        {
            var store = new PersonalScmCredentialStore(db);
            await store.AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
            Assert.Equal(
                PersonalScmCredentialUpdateResult.Updated,
                await store.UpdateAsync(this._userId, credential, "protected", "replacement", default));
        }

        var described = credential with
        {
            DisplayName = "Described with the old token",
            RepositorySelection = PersonalScmRepositorySelection.Selected,
            Repositories = [new PersonalScmRepository("8", "acme/billing", "billing")],
        };
        await using (var db = this.NewContext())
        {
            var store = new PersonalScmCredentialStore(db);
            Assert.Equal(
                PersonalScmCredentialUpdateResult.TokenChanged,
                await store.UpdateAsync(this._userId, described, "protected", null, default));
            Assert.Equal(
                PersonalScmCredentialUpdateResult.NotFound,
                await store.UpdateAsync(Guid.NewGuid(), described, "replacement", null, default));
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Equal("replacement", stored.ProtectedToken);
        Assert.Equal("Token", stored.Credential.DisplayName);
        Assert.Empty(stored.Credential.Repositories);
    }

    // The second update reads the record while the first one, which replaces the token, has not committed yet. It
    // waits for the row lock of the first update and then finds the replacement.
    [Fact]
    public async Task UpdateAsync_TokenReplacedByAConcurrentUpdate_WritesNothing()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.All);
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        await using var replacingDb = this.NewContext();
        await using var replacing = await replacingDb.Database.BeginTransactionAsync();
        Assert.Equal(
            PersonalScmCredentialUpdateResult.Updated,
            await new PersonalScmCredentialStore(replacingDb).UpdateAsync(this._userId, credential, "protected", "replacement", default));

        await using var describingDb = this.NewContext();
        var described = credential with { DisplayName = "Described with the old token" };
        var describing = new PersonalScmCredentialStore(describingDb).UpdateAsync(this._userId, described, "protected", null, default);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await replacing.CommitAsync();

        Assert.Equal(PersonalScmCredentialUpdateResult.TokenChanged, await describing);
        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Equal("replacement", stored.ProtectedToken);
        Assert.Equal("Token", stored.Credential.DisplayName);
    }

    [Fact]
    public async Task RecordVerificationAsync_KeepsTheLabelAndSelectionSavedWhileTheCheckRan()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.Selected, new PersonalScmRepository("7", "acme/shop", "shop"));
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        // The verification starts here; another request saves a new label and selection before it records its result.
        await using (var db = this.NewContext())
        {
            var edited = credential with
            {
                DisplayName = "Renamed during the check",
                Repositories = [new PersonalScmRepository("8", "acme/billing", "billing")],
            };
            Assert.Equal(
                PersonalScmCredentialUpdateResult.Updated,
                await new PersonalScmCredentialStore(db).UpdateAsync(this._userId, edited, "protected", null, default));
        }

        var verifiedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        await using (var db = this.NewContext())
        {
            Assert.True(
                await new PersonalScmCredentialStore(db).RecordVerificationAsync(
                    this._userId, credential.Id, "protected", PersonalScmVerificationResult.Accepted("alice-renamed", verifiedAt), default));
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Equal("Renamed during the check", stored.Credential.DisplayName);
        Assert.Equal("acme/billing", Assert.Single(stored.Credential.Repositories).ProjectPath);
        Assert.Equal("alice-renamed", stored.Credential.AccountLogin);
        Assert.Equal(verifiedAt.ToUnixTimeMilliseconds(), stored.Credential.LastVerifiedAt?.ToUnixTimeMilliseconds());
        Assert.Null(stored.Credential.LastVerificationError);
    }

    [Fact]
    public async Task RecordVerificationAsync_RefusedToken_WritesOnlyTheError()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.All);
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        await using (var db = this.NewContext())
        {
            Assert.True(
                await new PersonalScmCredentialStore(db).RecordVerificationAsync(
                    this._userId, credential.Id, "protected", PersonalScmVerificationResult.Refused("unauthorized"), default));
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Equal("unauthorized", stored.Credential.LastVerificationError);
        Assert.Equal("alice", stored.Credential.AccountLogin);
        Assert.Equal(credential.LastVerifiedAt?.ToUnixTimeMilliseconds(), stored.Credential.LastVerifiedAt?.ToUnixTimeMilliseconds());
        Assert.Equal("Token", stored.Credential.DisplayName);
    }

    [Fact]
    public async Task RecordVerificationAsync_TokenReplacedWhileTheCheckRan_WritesNothing()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.All);
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
        }

        await using (var db = this.NewContext())
        {
            Assert.Equal(
                PersonalScmCredentialUpdateResult.Updated,
                await new PersonalScmCredentialStore(db).UpdateAsync(this._userId, credential, "protected", "replacement", default));
        }

        await using (var db = this.NewContext())
        {
            var store = new PersonalScmCredentialStore(db);
            Assert.False(
                await store.RecordVerificationAsync(this._userId, credential.Id, "protected", PersonalScmVerificationResult.Refused("unauthorized"), default));
            Assert.False(
                await store.RecordVerificationAsync(
                    Guid.NewGuid(), credential.Id, "replacement", PersonalScmVerificationResult.Refused("unauthorized"), default));
        }

        await using var readDb = this.NewContext();
        var stored = await new PersonalScmCredentialStore(readDb).GetAsync(this._userId, credential.Id, default);
        Assert.NotNull(stored);
        Assert.Null(stored.Credential.LastVerificationError);
    }

    [Fact]
    public async Task DeletingTheUser_DeletesTheTokensAndTheirRepositories()
    {
        var credential = this.Credential(PersonalScmRepositorySelection.Selected, new PersonalScmRepository("7", "acme/shop", "shop"));
        await using (var db = this.NewContext())
        {
            await new PersonalScmCredentialStore(db).AddAsync(new StoredPersonalScmCredential(this._userId, credential, "protected"), default);
            await db.Set<AppUserRecord>().Where(user => user.Id == this._userId).ExecuteDeleteAsync();
        }

        await using var readDb = this.NewContext();
        Assert.False(await readDb.UserScmCredentials.AnyAsync(candidate => candidate.Id == credential.Id));
        Assert.False(await readDb.UserScmCredentialRepositories.AnyAsync(candidate => candidate.CredentialId == credential.Id));
    }

    [Fact]
    public async Task ListTargetsAsync_ListsOrganizationScopesOfActiveConnectionsInPermittingTenants()
    {
        var permitting = await this.SeedTenantAsync(personalTokensEnabled: true);
        var forbidding = await this.SeedTenantAsync(personalTokensEnabled: false);
        var client = await this.SeedClientAsync(permitting);
        var forbiddenClient = await this.SeedClientAsync(forbidding);
        var connection = await this.SeedConnectionAsync(client, isActive: true);
        var inactiveConnection = await this.SeedConnectionAsync(client, isActive: false);
        var forbiddenConnection = await this.SeedConnectionAsync(forbiddenClient, isActive: true);
        await this.SeedScopeAsync(client, connection, "acme", isEnabled: true);
        await this.SeedScopeAsync(client, connection, "disabled", isEnabled: false);
        await this.SeedScopeAsync(client, inactiveConnection, "inactive", isEnabled: true);
        await this.SeedScopeAsync(forbiddenClient, forbiddenConnection, "forbidden", isEnabled: true);

        await using var db = this.NewContext();
        var options = await new PersonalScmCredentialStore(db).ListTargetsAsync([client, forbiddenClient], default);

        Assert.True(options.PersonalTokensPermitted);
        var target = Assert.Single(options.Targets);
        Assert.Equal(this._host, target.HostBaseUrl);
        Assert.Equal($"{this._host}/acme", Assert.Single(target.Scopes).ScopePath);
    }

    [Fact]
    public async Task ListTargetsAsync_OnlyClientsInForbiddingTenants_IsNotPermitted()
    {
        var forbidding = await this.SeedTenantAsync(personalTokensEnabled: false);
        var client = await this.SeedClientAsync(forbidding);
        var connection = await this.SeedConnectionAsync(client, isActive: true);
        await this.SeedScopeAsync(client, connection, "acme", isEnabled: true);

        await using var db = this.NewContext();
        var options = await new PersonalScmCredentialStore(db).ListTargetsAsync([client], default);

        Assert.False(options.PersonalTokensPermitted);
        Assert.Empty(options.Targets);
    }

    // The store receives the clients of the user and has no notion of users; the controller tests cover which clients
    // a user reaches.
    [Fact]
    public async Task ListTargetsAsync_ClientsOutsideTheGivenSet_AreNotListed()
    {
        var tenant = await this.SeedTenantAsync(personalTokensEnabled: true);
        var mine = await this.SeedClientAsync(tenant);
        var other = await this.SeedClientAsync(tenant);
        await this.SeedScopeAsync(mine, await this.SeedConnectionAsync(mine, isActive: true), "mine", isEnabled: true);
        await this.SeedScopeAsync(other, await this.SeedConnectionAsync(other, isActive: true), "other", isEnabled: true);

        await using var db = this.NewContext();
        var options = await new PersonalScmCredentialStore(db).ListTargetsAsync([mine], default);

        var scopes = options.Targets.Where(target => target.HostBaseUrl == this._host).SelectMany(target => target.Scopes).ToList();
        Assert.Equal($"{this._host}/mine", Assert.Single(scopes).ScopePath);
    }

    private PersonalScmCredentialDto Credential(PersonalScmRepositorySelection selection, params PersonalScmRepository[] repositories) =>
        new(
            Guid.NewGuid(),
            ScmProvider.Forgejo,
            this._host,
            $"{this._host}/acme",
            "Token",
            "alice",
            selection,
            repositories,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null);

    private async Task<Guid> SeedTenantAsync(bool personalTokensEnabled)
    {
        var id = Guid.NewGuid();
        await using var db = this.NewContext();
        db.Tenants.Add(
            new TenantRecord
            {
                Id = id,
                Slug = $"tenant-{id:N}",
                DisplayName = "Tenant",
                PersonalScmTokensEnabled = personalTokensEnabled,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedClientAsync(Guid tenantId)
    {
        var id = Guid.NewGuid();
        await using var db = this.NewContext();
        db.Clients.Add(
            new ClientRecord
            {
                Id = id,
                TenantId = tenantId,
                DisplayName = "Client",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> SeedConnectionAsync(Guid clientId, bool isActive)
    {
        var id = Guid.NewGuid();
        await using var db = this.NewContext();
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = id,
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = this._host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Forgejo",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = isActive,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SeedScopeAsync(Guid clientId, Guid connectionId, string owner, bool isEnabled)
    {
        await using var db = this.NewContext();
        db.ClientScmScopes.Add(
            new ClientScmScopeRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                ConnectionId = connectionId,
                ScopeType = "organization",
                ExternalScopeId = owner,
                ScopePath = $"{this._host}/{owner}",
                DisplayName = owner,
                VerificationStatus = "verified",
                IsEnabled = isEnabled,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    private MeisterProPRDbContext NewContext() => new(this._options);
}
