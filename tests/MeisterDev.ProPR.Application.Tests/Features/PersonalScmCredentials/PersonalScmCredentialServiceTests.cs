// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PersonalScmCredentials;

public sealed class PersonalScmCredentialServiceTests
{
    private const string Host = "https://git.example.com";
    private const string Scope = "https://git.example.com/acme";
    private const string ValidToken = "valid-token";

    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid[] Clients = [Guid.Parse("00000000-0000-0000-0000-0000000000c1")];

    private readonly FakeStore _store = new();
    private readonly FakeProbe _probe = new();
    private readonly FakeCodec _codec = new();
    private readonly IUserAccountAuditLog _audit = Substitute.For<IUserAccountAuditLog>();

    private PersonalScmCredentialService CreateService() =>
        new(this._store, [this._probe], this._codec, this._audit, TimeProvider.System);

    [Fact]
    public async Task CreateAsync_AcceptedToken_StoresTokenProtectedForTheUser()
    {
        var created = await this.CreateService().CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);

        var stored = Assert.Single(this._store.Credentials.Values);
        Assert.Equal(UserId, stored.UserId);
        Assert.Equal($"{PersonalScmCredentialService.ProtectionPurpose(UserId)}|{ValidToken}", stored.ProtectedToken);
        Assert.Equal("alice", created.AccountLogin);
        Assert.Equal(Scope, created.ScopePath);
        Assert.Empty(created.Repositories);
        this._audit.Received(1).PersonalScmTokenStored(UserId, created.Id, "Forgejo", Host, Scope, false);
    }

    [Fact]
    public async Task CreateAsync_SelectedRepositories_StoresOnlyTheSelection()
    {
        var created = await this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest(PersonalScmRepositorySelection.Selected, ["2"]),
            CancellationToken.None);

        var repository = Assert.Single(created.Repositories);
        Assert.Equal("acme/billing", repository.ProjectPath);
    }

    [Fact]
    public async Task CreateAsync_SelectionOutsideTheTokensReach_IsRefused()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest(PersonalScmRepositorySelection.Selected, ["2", "99"]),
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.InvalidRequest, error.Failure);
        Assert.Empty(this._store.Credentials);
    }

    [Fact]
    public async Task CreateAsync_EmptySelection_IsRefused()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest(PersonalScmRepositorySelection.Selected, []),
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.InvalidRequest, error.Failure);
    }

    [Fact]
    public async Task CreateAsync_RefusedToken_IsNotStored()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest() with { Token = "wrong" },
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.TokenRejected, error.Failure);
        Assert.Empty(this._store.Credentials);
        this._audit.DidNotReceiveWithAnyArgs().PersonalScmTokenStored(default, default, default!, default!, default!, default);
    }

    [Fact]
    public async Task CreateAsync_TenantForbidsPersonalTokens_IsRefusedBeforeTheProviderIsAsked()
    {
        this._store.Options = new PersonalScmCredentialOptions(false, []);

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            this.CreateService().CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.NotPermitted, error.Failure);
        Assert.Equal(0, this._probe.Calls);
    }

    [Fact]
    public async Task CreateAsync_OrganizationNoClientCovers_IsRefusedBeforeTheProviderIsAsked()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest() with { ScopePath = "https://git.example.com/other" },
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.UnknownTarget, error.Failure);
        Assert.Equal(0, this._probe.Calls);
    }

    [Fact]
    public async Task CreateAsync_HostNoClientConnectsTo_IsRefusedBeforeTheProviderIsAsked()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => this.CreateService().CreateAsync(
            UserId,
            Clients,
            CreateRequest() with { HostBaseUrl = "http://169.254.169.254", ScopePath = "http://169.254.169.254/acme" },
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.UnknownTarget, error.Failure);
        Assert.Equal(0, this._probe.Calls);
    }

    [Fact]
    public async Task UpdateAsync_WithoutReplacementToken_ChecksTheSelectionWithTheStoredToken()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        this._probe.Tokens.Clear();

        var updated = await service.UpdateAsync(
            UserId,
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Renamed", PersonalScmRepositorySelection.Selected, ["1"], null),
            CancellationToken.None);

        Assert.Equal("Renamed", updated.DisplayName);
        Assert.Equal("acme/shop", Assert.Single(updated.Repositories).ProjectPath);

        // The update itself asks the provider once, with the token restored from the store.
        Assert.Equal(ValidToken, Assert.Single(this._probe.Tokens));
        Assert.Equal($"{PersonalScmCredentialService.ProtectionPurpose(UserId)}|{ValidToken}", this._store.Credentials[created.Id].ProtectedToken);
    }

    [Fact]
    public async Task UpdateAsync_ReplacementToken_ProtectsTheNewTokenAndRecordsTheReplacement()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        this._probe.AcceptedTokens.Add("second-token");

        await service.UpdateAsync(
            UserId,
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Label", PersonalScmRepositorySelection.All, [], "second-token"),
            CancellationToken.None);

        Assert.Equal(
            $"{PersonalScmCredentialService.ProtectionPurpose(UserId)}|second-token",
            this._store.Credentials[created.Id].ProtectedToken);
        this._audit.Received(1).PersonalScmTokenStored(UserId, created.Id, "Forgejo", Host, Scope, true);
    }

    [Fact]
    public async Task UpdateAsync_AnotherUsersToken_IsNotFound()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => service.UpdateAsync(
            Guid.NewGuid(),
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Label", PersonalScmRepositorySelection.All, [], null),
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.NotFound, error.Failure);
    }

    // The account and the repositories of the update were read with the stored token. A token that another request
    // stored while the check ran would otherwise keep a description that belongs to the old token.
    [Fact]
    public async Task UpdateAsync_TokenReplacedWhileTheCheckRan_IsAConflictAndKeepsTheReplacement()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        this._probe.DuringCheck = () => this._store.Credentials[created.Id] = this._store.Credentials[created.Id] with
        {
            ProtectedToken = "protected:replaced-token",
            Credential = this._store.Credentials[created.Id].Credential with { DisplayName = "Replaced" },
        };

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => service.UpdateAsync(
            UserId,
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Renamed", PersonalScmRepositorySelection.Selected, ["1"], null),
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.Conflict, error.Failure);
        Assert.Contains("Check the token again", error.Message, StringComparison.Ordinal);
        var stored = this._store.Credentials[created.Id];
        Assert.Equal("protected:replaced-token", stored.ProtectedToken);
        Assert.Equal("Replaced", stored.Credential.DisplayName);
        Assert.Equal(PersonalScmRepositorySelection.All, stored.Credential.RepositorySelection);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task CreateAndUpdate_UndefinedRepositorySelection_AreRefusedWithoutAskingTheProvider(int value)
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        var calls = this._probe.Calls;
        var selection = (PersonalScmRepositorySelection)value;

        var create = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            service.CreateAsync(UserId, Clients, CreateRequest(selection, ["1"]), CancellationToken.None));
        var update = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => service.UpdateAsync(
            UserId,
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Renamed", selection, ["1"], null),
            CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.InvalidRequest, create.Failure);
        Assert.Equal(PersonalScmCredentialFailure.InvalidRequest, update.Failure);
        Assert.Equal(calls, this._probe.Calls);
        Assert.Equal(PersonalScmRepositorySelection.All, this._store.Credentials[created.Id].Credential.RepositorySelection);
    }

    [Fact]
    public async Task VerifyAsync_TokenRevokedAtTheProvider_RecordsTheErrorAndKeepsTheToken()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        this._probe.AcceptedTokens.Clear();

        var verified = await service.VerifyAsync(UserId, Clients, created.Id, CancellationToken.None);

        Assert.NotNull(verified.LastVerificationError);
        Assert.Contains(created.Id, this._store.Credentials.Keys);
        Assert.Equal(verified.LastVerificationError, this._store.Credentials[created.Id].Credential.LastVerificationError);
    }

    [Fact]
    public async Task VerifyAsync_LabelAndSelectionSavedWhileTheCheckRan_AreKept()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(PersonalScmRepositorySelection.Selected, ["1"]), CancellationToken.None);
        this._probe.DuringCheck = () => this._store.Credentials[created.Id] = this._store.Credentials[created.Id] with
        {
            Credential = this._store.Credentials[created.Id].Credential with
            {
                DisplayName = "Saved during the check",
                Repositories = [new PersonalScmRepository("2", "acme/billing", "billing")],
            },
        };

        var verified = await service.VerifyAsync(UserId, Clients, created.Id, CancellationToken.None);

        var stored = this._store.Credentials[created.Id].Credential;
        Assert.Equal("Saved during the check", stored.DisplayName);
        Assert.Equal("acme/billing", Assert.Single(stored.Repositories).ProjectPath);
        Assert.NotNull(stored.LastVerifiedAt);
        Assert.Equal(stored, verified);
    }

    [Fact]
    public async Task VerifyAsync_HostUnreachable_ReportsItAndLeavesTheStoredTokenAsItIs()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        var before = this._store.Credentials[created.Id];
        this._probe.Failure = new HttpRequestException("Connection refused (git.example.com:443)");

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            service.VerifyAsync(UserId, Clients, created.Id, CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.HostUnreachable, error.Failure);
        Assert.Contains($"could not reach {Host}", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, this._store.Credentials[created.Id]);
        Assert.Equal(0, this._store.RecordedVerifications);
    }

    [Fact]
    public async Task CheckAsync_RequestTimedOut_IsReportedAsAnUnreachableHost()
    {
        this._probe.Failure = new TaskCanceledException("The request timed out.", new TimeoutException());

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            this.CreateService().CheckAsync(Clients, ScmProvider.Forgejo, Host, Scope, ValidToken, CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.HostUnreachable, error.Failure);
    }

    [Fact]
    public async Task CheckAsync_ConnectionFailureWrappedByTheAdapter_IsReportedAsAnUnreachableHost()
    {
        this._probe.Failure = new InvalidOperationException(
            "Azure DevOps refused the request.", new HttpRequestException("Name or service not known (dev.example.com:443)"));

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            this.CreateService().CheckAsync(Clients, ScmProvider.Forgejo, Host, Scope, ValidToken, CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.HostUnreachable, error.Failure);
    }

    [Fact]
    public async Task CheckAsync_HostAnsweredWithAnErrorStatus_IsReportedAsARefusedToken()
    {
        this._probe.Failure = new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized);

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            this.CreateService().CheckAsync(Clients, ScmProvider.Forgejo, Host, Scope, ValidToken, CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.TokenRejected, error.Failure);
    }

    [Fact]
    public async Task StoredToken_AfterTheTenantTurnedPersonalTokensOff_IsNotSentToTheHostButCanBeDeleted()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        var callsAfterCreate = this._probe.Calls;
        this._store.Options = new PersonalScmCredentialOptions(false, []);

        var verify = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            service.VerifyAsync(UserId, Clients, created.Id, CancellationToken.None));
        var list = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            service.ListRepositoriesAsync(UserId, Clients, created.Id, CancellationToken.None));
        var update = await Assert.ThrowsAsync<PersonalScmCredentialException>(() => service.UpdateAsync(
            UserId,
            Clients,
            created.Id,
            new PersonalScmCredentialUpdateRequest("Label", PersonalScmRepositorySelection.All, [], null),
            CancellationToken.None));

        Assert.All([verify, list, update], error => Assert.Equal(PersonalScmCredentialFailure.NotPermitted, error.Failure));
        Assert.Equal(callsAfterCreate, this._probe.Calls);
        await service.DeleteAsync(UserId, created.Id, CancellationToken.None);
        Assert.Empty(this._store.Credentials);
    }

    [Fact]
    public async Task StoredToken_WhoseOrganizationNoClientCoversAnyMore_IsNotSentToTheHost()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);
        var callsAfterCreate = this._probe.Calls;
        this._store.Options = new PersonalScmCredentialOptions(
            true,
            [new PersonalScmTarget(ScmProvider.Forgejo, Host, [new PersonalScmTargetScope(Host + "/other", "other")])]);

        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            service.VerifyAsync(UserId, Clients, created.Id, CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.UnknownTarget, error.Failure);
        Assert.Equal(callsAfterCreate, this._probe.Calls);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheTokenAndRecordsTheDeletion()
    {
        var service = this.CreateService();
        var created = await service.CreateAsync(UserId, Clients, CreateRequest(), CancellationToken.None);

        await service.DeleteAsync(UserId, created.Id, CancellationToken.None);

        Assert.Empty(this._store.Credentials);
        this._audit.Received(1).PersonalScmTokenDeleted(UserId, created.Id);
    }

    [Fact]
    public async Task DeleteAsync_UnknownToken_IsNotFound()
    {
        var error = await Assert.ThrowsAsync<PersonalScmCredentialException>(() =>
            this.CreateService().DeleteAsync(UserId, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(PersonalScmCredentialFailure.NotFound, error.Failure);
    }

    private static PersonalScmCredentialCreateRequest CreateRequest(
        PersonalScmRepositorySelection selection = PersonalScmRepositorySelection.All,
        IReadOnlyList<string>? repositoryIds = null) =>
        new(ScmProvider.Forgejo, Host, Scope + "/", " My Forgejo token ", ValidToken, selection, repositoryIds ?? []);

    private sealed class FakeProbe : IPersonalScmTokenProbe
    {
        public HashSet<string> AcceptedTokens { get; } = [ValidToken];

        public int Calls { get; private set; }

        public List<string> Tokens { get; } = [];

        public Exception? Failure { get; set; }

        public Action? DuringCheck { get; set; }

        public ScmProvider Provider => ScmProvider.Forgejo;

        public Task<PersonalScmTokenCheck> CheckAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct)
        {
            this.Calls++;
            this.Tokens.Add(token);
            this.DuringCheck?.Invoke();
            if (this.Failure is not null)
            {
                throw this.Failure;
            }

            if (!this.AcceptedTokens.Contains(token))
            {
                throw new InvalidOperationException("Forgejo connection authentication failed.");
            }

            return Task.FromResult(
                new PersonalScmTokenCheck(
                    "alice",
                    [new PersonalScmRepository("2", "acme/billing", "billing"), new PersonalScmRepository("1", "acme/shop", "shop")]));
        }
    }

    private sealed class FakeCodec : ISecretProtectionCodec
    {
        public string Protect(string plaintext, string purpose) => $"{purpose}|{plaintext}";

        public string Unprotect(string value, string purpose) =>
            value.StartsWith(purpose + "|", StringComparison.Ordinal)
                ? value[(purpose.Length + 1)..]
                : throw new InvalidOperationException("The value was protected for another purpose.");

        public bool IsProtected(string value) => value.Contains('|', StringComparison.Ordinal);
    }

    private sealed class FakeStore : IPersonalScmCredentialStore
    {
        public Dictionary<Guid, StoredPersonalScmCredential> Credentials { get; } = [];

        public PersonalScmCredentialOptions Options { get; set; } = new(
            true,
            [new PersonalScmTarget(ScmProvider.Forgejo, Host, [new PersonalScmTargetScope(Scope, "Acme")])]);

        public Task<IReadOnlyList<PersonalScmCredentialDto>> ListAsync(Guid userId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PersonalScmCredentialDto>>(
                this.Credentials.Values.Where(stored => stored.UserId == userId).Select(stored => stored.Credential).ToList());

        public Task<StoredPersonalScmCredential?> GetAsync(Guid userId, Guid credentialId, CancellationToken ct) =>
            Task.FromResult(this.Credentials.TryGetValue(credentialId, out var stored) && stored.UserId == userId ? stored : null);

        public Task AddAsync(StoredPersonalScmCredential credential, CancellationToken ct)
        {
            this.Credentials.Add(credential.Credential.Id, credential);
            return Task.CompletedTask;
        }

        public Task<PersonalScmCredentialUpdateResult> UpdateAsync(
            Guid userId, PersonalScmCredentialDto credential, string checkedProtectedToken, string? protectedToken, CancellationToken ct)
        {
            if (!this.Credentials.TryGetValue(credential.Id, out var stored) || stored.UserId != userId)
            {
                return Task.FromResult(PersonalScmCredentialUpdateResult.NotFound);
            }

            if (stored.ProtectedToken != checkedProtectedToken)
            {
                return Task.FromResult(PersonalScmCredentialUpdateResult.TokenChanged);
            }

            this.Credentials[credential.Id] = new StoredPersonalScmCredential(userId, credential, protectedToken ?? stored.ProtectedToken);
            return Task.FromResult(PersonalScmCredentialUpdateResult.Updated);
        }

        public int RecordedVerifications { get; private set; }

        public Task<bool> RecordVerificationAsync(
            Guid userId, Guid credentialId, string checkedProtectedToken, PersonalScmVerificationResult result, CancellationToken ct)
        {
            if (!this.Credentials.TryGetValue(credentialId, out var stored) || stored.UserId != userId ||
                stored.ProtectedToken != checkedProtectedToken)
            {
                return Task.FromResult(false);
            }

            this.RecordedVerifications++;
            var credential = result.AccountLogin is { } accountLogin
                ? stored.Credential with { AccountLogin = accountLogin, LastVerifiedAt = result.VerifiedAt, LastVerificationError = null }
                : stored.Credential with { LastVerificationError = result.Error };
            this.Credentials[credentialId] = stored with { Credential = credential };
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(Guid userId, Guid credentialId, CancellationToken ct) =>
            Task.FromResult(
                this.Credentials.TryGetValue(credentialId, out var stored) && stored.UserId == userId &&
                this.Credentials.Remove(credentialId));

        public Task<PersonalScmCredentialOptions> ListTargetsAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct) =>
            Task.FromResult(this.Options);
    }
}
