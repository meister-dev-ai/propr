// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.Wiki.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     Unit tests for <see cref="AdoDiscoveryService" /> using a testable subclass
///     that replaces Azure DevOps SDK calls with in-memory results.
/// </summary>
public sealed class AdoDiscoveryServiceTests
{
    private const string SecretPurpose = "ClientScmConnectionSecret";
    private static readonly Guid ClientId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ScopeId = Guid.Parse("10000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task GuidedSource_ForwardsSelectedConnectionBeforeNativeRequests()
    {
        var connectionId = Guid.NewGuid();
        var scopes = Substitute.For<IClientScmScopeRepository>();
        var service = new AdoDiscoveryService(
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            Substitute.For<IClientScmConnectionRepository>(), scopes);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.ResolveGuidedSourceAsync(
            ClientId, ScopeId, "project",
            ProCursorSourceKind.Repository, new("azureDevOps", "repository"), connectionId: connectionId));

        await scopes.Received(1).GetByIdAsync(ClientId, connectionId, ScopeId, Arg.Any<CancellationToken>());
        await scopes.DidNotReceiveWithAnyArgs().GetByClientIdAsync(default, default, null!, default);
    }

    [Fact]
    public async Task GuidedSource_RejectsConflictingConnectionScopeBeforeNativeRequests()
    {
        var connectionId = Guid.NewGuid();
        var discovery = Substitute.For<IProviderAdminDiscoveryService>();
        discovery.GetScopeAsync(ClientId, ScopeId, Arg.Any<CancellationToken>(), connectionId)
            .Returns(
                new ClientScmScopeDto(
                    ScopeId, ClientId, Guid.NewGuid(), "organization", "org", "https://dev.azure.com/org",
                    "Organization", "verified", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        await Assert.ThrowsAsync<InvalidOperationException>(() => AdoGuidedDiscovery.ResolveSourceAsync(
            discovery, ClientId, ScopeId, "project",
            ProCursorSourceKind.Repository, new("azureDevOps", "repository"), CancellationToken.None, connectionId));

        await discovery.DidNotReceiveWithAnyArgs().ListSourceOptionsAsync(default, default, null!, default, default, default);
        await discovery.DidNotReceiveWithAnyArgs().ListBranchOptionsAsync(default, default, null!, default, null!, default, default);
    }

    [Fact]
    public async Task NeutralProjectOptionsPreserveNativeCompatibilityProjection()
    {
        var service = new TestableAdoDiscoveryService();
        var projectId = Guid.NewGuid();
        service.SetProjects(new TeamProjectReference { Id = projectId, Name = "Project" });

        var option = Assert.Single(await service.ListProjectOptionsAsync(ClientId, ScopeId));

        Assert.Equal(ScopeId, option.ScopeId);
        Assert.Equal(projectId.ToString(), option.ProjectId);
        Assert.Equal("Project", option.ProjectName);
        Assert.Equal(typeof(IProviderAdminDiscoveryService).Assembly, option.GetType().Assembly);
    }

    [Fact]
    public async Task ListProjectsAsync_ReturnsSortedProjectOptionsForEnabledScope()
    {
        var service = new TestableAdoDiscoveryService();
        service.SetProjects(
            new TeamProjectReference
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000010"),
                Name = "Zeta",
            },
            new TeamProjectReference
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000011"),
                Name = "Alpha",
            });

        var result = await service.ListProjectOptionsAsync(ClientId, ScopeId, CancellationToken.None);

        Assert.Collection(
            result,
            first =>
            {
                Assert.Equal(ScopeId, first.ScopeId);
                Assert.Equal("10000000-0000-0000-0000-000000000011", first.ProjectId);
                Assert.Equal("Alpha", first.ProjectName);
            },
            second =>
            {
                Assert.Equal(ScopeId, second.ScopeId);
                Assert.Equal("10000000-0000-0000-0000-000000000010", second.ProjectId);
                Assert.Equal("Zeta", second.ProjectName);
            });
    }

    [Fact]
    public async Task ListSourcesAsync_RepositoryKind_ReturnsSortedCanonicalRepositoryOptions()
    {
        var service = new TestableAdoDiscoveryService();
        service.SetRepositories(
            "project-1",
            new GitRepository
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000021"),
                Name = "Zeta Repo",
                DefaultBranch = "refs/heads/main",
            },
            new GitRepository
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000022"),
                Name = "Alpha Repo",
                DefaultBranch = "refs/heads/develop",
            });

        var result = await service.ListSourceOptionsAsync(
            ClientId,
            ScopeId,
            "project-1",
            ProCursorSourceKind.Repository,
            CancellationToken.None);

        Assert.Collection(
            result,
            first =>
            {
                Assert.Equal("Repository", first.SourceKind);
                Assert.Equal("azureDevOps", first.CanonicalSourceRef.Provider);
                Assert.Equal("10000000-0000-0000-0000-000000000022", first.CanonicalSourceRef.Value);
                Assert.Equal("Alpha Repo", first.DisplayName);
                Assert.Equal("develop", first.DefaultBranch);
            },
            second =>
            {
                Assert.Equal("Repository", second.SourceKind);
                Assert.Equal("10000000-0000-0000-0000-000000000021", second.CanonicalSourceRef.Value);
                Assert.Equal("Zeta Repo", second.DisplayName);
                Assert.Equal("main", second.DefaultBranch);
            });
    }

    [Fact]
    public async Task ListSourcesAsync_RepositoryKind_LeavesOutDisabledRepositories()
    {
        var service = new TestableAdoDiscoveryService();
        service.SetRepositories(
            "project-1",
            new GitRepository { Id = Guid.Parse("10000000-0000-0000-0000-000000000031"), Name = "Active Repo", IsDisabled = false },
            new GitRepository { Id = Guid.Parse("10000000-0000-0000-0000-000000000032"), Name = "Disabled Repo", IsDisabled = true },
            new GitRepository { Id = Guid.Parse("10000000-0000-0000-0000-000000000033"), Name = "Unflagged Repo" });

        var result = await service.ListSourceOptionsAsync(
            ClientId,
            ScopeId,
            "project-1",
            ProCursorSourceKind.Repository,
            CancellationToken.None);

        Assert.Equal(new[] { "Active Repo", "Unflagged Repo" }, result.Select(option => option.DisplayName));
    }

    [Fact]
    public async Task ListSourcesAsync_WikiKind_ReturnsSortedCanonicalWikiOptions()
    {
        var service = new TestableAdoDiscoveryService();
        service.SetWikis(
            "project-1",
            new WikiV2
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000031"),
                Name = "Zeta Wiki",
                RepositoryId = Guid.Parse("10000000-0000-0000-0000-000000000041"),
            },
            new WikiV2
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000032"),
                Name = "Alpha Wiki",
                RepositoryId = Guid.Parse("10000000-0000-0000-0000-000000000042"),
            });

        var result = await service.ListSourceOptionsAsync(
            ClientId,
            ScopeId,
            "project-1",
            ProCursorSourceKind.AdoWiki,
            CancellationToken.None);

        Assert.Collection(
            result,
            first =>
            {
                Assert.Equal("AdoWiki", first.SourceKind);
                Assert.Equal("azureDevOps", first.CanonicalSourceRef.Provider);
                Assert.Equal("10000000-0000-0000-0000-000000000032", first.CanonicalSourceRef.Value);
                Assert.Equal("Alpha Wiki", first.DisplayName);
                Assert.Null(first.DefaultBranch);
            },
            second =>
            {
                Assert.Equal("AdoWiki", second.SourceKind);
                Assert.Equal("10000000-0000-0000-0000-000000000031", second.CanonicalSourceRef.Value);
                Assert.Equal("Zeta Wiki", second.DisplayName);
                Assert.Null(second.DefaultBranch);
            });
    }

    [Fact]
    public async Task ListProjectsAsync_DisabledScope_ThrowsInvalidOperationException()
    {
        var service = new TestableAdoDiscoveryService();
        service.SetScopeAvailability(isEnabled: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ListProjectOptionsAsync(ClientId, ScopeId, CancellationToken.None));

        Assert.Contains("disabled", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListBranchesAsync_WikiKind_UsesBackingRepositoryToResolveBranchOptions()
    {
        var wikiId = Guid.Parse("10000000-0000-0000-0000-000000000051");
        var repositoryId = Guid.Parse("10000000-0000-0000-0000-000000000061");
        var service = new TestableAdoDiscoveryService();

        service.SetWikis(
            "project-1",
            new WikiV2
            {
                Id = wikiId,
                Name = "Engineering Wiki",
                RepositoryId = repositoryId,
            });

        service.SetRepository(
            "project-1",
            repositoryId.ToString(),
            new GitRepository
            {
                Id = repositoryId,
                Name = "Engineering Wiki Repo",
                DefaultBranch = "refs/heads/wiki-main",
            });

        service.SetBranches(
            "project-1",
            repositoryId.ToString(),
            new GitBranchStats { Name = "refs/heads/Guides" },
            new GitBranchStats { Name = "refs/heads/wiki-main" },
            new GitBranchStats { Name = "refs/heads/Guides" });

        var result = await service.ListBranchOptionsAsync(
            ClientId,
            ScopeId,
            "project-1",
            ProCursorSourceKind.AdoWiki,
            new CanonicalSourceReferenceDto("azureDevOps", wikiId.ToString()),
            CancellationToken.None);

        Assert.Collection(
            result,
            first =>
            {
                Assert.Equal("Guides", first.BranchName);
                Assert.False(first.IsDefault);
            },
            second =>
            {
                Assert.Equal("wiki-main", second.BranchName);
                Assert.True(second.IsDefault);
            });
    }

    [Fact]
    public async Task ListBranchesAsync_WikiKindWithoutBackingRepository_ReturnsEmptyList()
    {
        var wikiId = Guid.Parse("10000000-0000-0000-0000-000000000081");
        var service = new TestableAdoDiscoveryService();

        service.SetWikis(
            "project-1",
            new WikiV2
            {
                Id = wikiId,
                Name = "Broken Wiki",
                RepositoryId = Guid.Empty,
            });

        var result = await service.ListBranchOptionsAsync(
            ClientId,
            ScopeId,
            "project-1",
            ProCursorSourceKind.AdoWiki,
            new CanonicalSourceReferenceDto("azureDevOps", wikiId.ToString()),
            CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ListProjectsAsync_UsesProviderBackedConnectionAndScopeResolution()
    {
        await using var db = CreateContext();
        var codec = CreateCodec();
        var clientId = await SeedClientAsync(db);
        var connectionId = await SeedAzureConnectionAsync(db, clientId, codec, "contoso", "secret-abc");
        var scopeId = await SeedAzureOrganizationScopeAsync(db, clientId, connectionId, "https://dev.azure.com/org");
        var service = new TestableAdoDiscoveryService(
            new ClientScmConnectionRepository(db, codec, LocalScmPolicies.Policies),
            new ClientScmScopeRepository(db));

        service.SetProjects(
            new TeamProjectReference
            {
                Id = Guid.Parse("10000000-0000-0000-0000-000000000091"),
                Name = "Provider-backed Project",
            });

        var result = await service.ListProjectOptionsAsync(clientId, scopeId, CancellationToken.None);

        var project = Assert.Single(result);
        Assert.Equal(scopeId, project.ScopeId);
        Assert.Equal(scopeId, service.LastResolvedScope!.Id);
        Assert.Equal("https://dev.azure.com/org", service.LastResolvedScope.OrganizationUrl);
        Assert.NotNull(service.LastResolvedCredentials);
        Assert.Equal(ScmAuthenticationKind.OAuthClientCredentials, service.LastResolvedCredentials!.AuthenticationKind);
        Assert.Equal("contoso-tenant", service.LastResolvedCredentials.OAuthTenantId);
        Assert.Equal("contoso-client", service.LastResolvedCredentials.OAuthClientId);
        Assert.Equal("secret-abc", service.LastResolvedCredentials.Secret);
    }

    [Fact]
    public void CrawlingServices_RegisterAzureDevOpsDiscoveryUnderProviderNeutralInterface()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["DB_CONNECTION_STRING"] = "Host=localhost;Database=meister;Username=test;Password=test",
                })
            .Build();

        services.AddSingleton(new VssConnectionFactory(Substitute.For<TokenCredential>()));
        services.AddSingleton(Substitute.For<IClientScmConnectionRepository>());
        services.AddSingleton(Substitute.For<IClientScmScopeRepository>());

        services.AddAzureDevOpsCrawlingServices(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var discoveryService = scope.ServiceProvider
            .GetServices<IProviderAdminDiscoveryService>()
            .Single(service => service.Provider == ScmProvider.AzureDevOps);

        Assert.IsType<AdoDiscoveryService>(discoveryService);
        Assert.DoesNotContain(
            services,
            descriptor => string.Equals(descriptor.ServiceType.Name, "IAdoDiscoveryService", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListProjectsAndRepositories_SavedServicesPatUsesRealScopeAndCredentialResolution()
    {
        await using var db = CreateContext();
        var clientId = await SeedClientAsync(db);
        var repository = new ClientScmConnectionRepository(db, CreateCodec(), LocalScmPolicies.Policies);
        var connection = await repository.AddAsync(
            clientId, ScmProvider.AzureDevOps, "https://dev.azure.com", ScmAuthenticationKind.PersonalAccessToken,
            null, null, "Services PAT", "synthetic-pat", true);
        var scopeId = await SeedAzureOrganizationScopeAsync(db, clientId, connection!.Id, "https://dev.azure.com/org");
        var globalCredential = Substitute.For<TokenCredential>();
        var service = new SavedPatDiscoveryService(new VssConnectionFactory(globalCredential), repository, new ClientScmScopeRepository(db));

        var projects = await service.ListProjectOptionsAsync(clientId, scopeId);
        Assert.Equal("Saved PAT project", Assert.Single(projects).ProjectName);
        var sources = await service.ListSourceOptionsAsync(clientId, scopeId, projects[0].ProjectId, ProCursorSourceKind.Repository);
        Assert.Equal("Saved PAT repository", Assert.Single(sources).DisplayName);
        Assert.Equal(2, service.RemoteCalls);
        await globalCredential.DidNotReceiveWithAnyArgs().GetTokenAsync(default, default);
    }

    // A connection is verified before it is activated. The operational lookup finds no credentials for an inactive
    // connection, and on dev.azure.com the connection factory then falls back to the installation credential. The
    // verification reads the stored personal access token of the inactive connection and never asks the installation
    // credential, while discovery for operational use keeps refusing the inactive connection. The factory caches a
    // connection by address and by a hash of the secret, so it returns the verified connection again only for the
    // stored token.
    [Fact]
    public async Task VerifyConnection_InactiveConnectionUsesItsStoredCredentials()
    {
        await using var db = CreateContext();
        var clientId = await SeedClientAsync(db);
        var repository = new ClientScmConnectionRepository(db, CreateCodec(), LocalScmPolicies.Policies);
        var connection = await repository.AddAsync(
            clientId, ScmProvider.AzureDevOps, "https://dev.azure.com", ScmAuthenticationKind.PersonalAccessToken,
            null, null, "Services PAT", "synthetic-pat", false);
        var scopeId = await SeedAzureOrganizationScopeAsync(db, clientId, connection!.Id, "https://dev.azure.com/org");
        var globalCredential = Substitute.For<TokenCredential>();
        var factory = new VssConnectionFactory(globalCredential);
        var service = new SavedPatDiscoveryService(factory, repository, new ClientScmScopeRepository(db));

        await service.VerifyConnectionAsync(
            new ConnectionDiscoveryContext(clientId, connection.Id, new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com")));

        Assert.Equal(1, service.RemoteCalls);
        Assert.Same(
            await factory.GetConnectionAsync("https://dev.azure.com/org", AdoConnectionCredentials.ForPersonalAccessToken("synthetic-pat")),
            service.LastConnection);
        await globalCredential.DidNotReceiveWithAnyArgs().GetTokenAsync(default, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListProjectOptionsAsync(clientId, scopeId, default, connection.Id));
        Assert.Equal(1, service.RemoteCalls);
    }

    private sealed class SavedPatDiscoveryService(
        VssConnectionFactory factory,
        IClientScmConnectionRepository connections,
        IClientScmScopeRepository scopes) : AdoDiscoveryService(factory, connections, scopes)
    {
        public int RemoteCalls { get; private set; }

        public VssConnection? LastConnection { get; private set; }

        protected internal override Task<IReadOnlyList<TeamProjectReference>> GetProjectsAsync(VssConnection connection, CancellationToken ct)
        {
            Assert.Equal("https://dev.azure.com/org", connection.Uri.ToString().TrimEnd('/'));
            Assert.IsType<Microsoft.VisualStudio.Services.Common.VssBasicCredential>(connection.Credentials.Federated);
            this.LastConnection = connection;
            this.RemoteCalls++;
            return Task.FromResult<IReadOnlyList<TeamProjectReference>>([new() { Id = Guid.NewGuid(), Name = "Saved PAT project" }]);
        }

        protected internal override Task<IReadOnlyList<GitRepository>> GetRepositoriesAsync(VssConnection connection, string projectId, CancellationToken ct)
        {
            Assert.IsType<Microsoft.VisualStudio.Services.Common.VssBasicCredential>(connection.Credentials.Federated);
            this.RemoteCalls++;
            return Task.FromResult<IReadOnlyList<GitRepository>>([new() { Id = Guid.NewGuid(), Name = "Saved PAT repository" }]);
        }
    }

    private static ISecretProtectionCodec CreateCodec()
    {
        return new SecretProtectionCodec(new EphemeralDataProtectionProvider());
    }

    private static MeisterProPRDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"TestDb_AdoDiscovery_{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        return new MeisterProPRDbContext(options);
    }

    private static async Task<Guid> SeedClientAsync(MeisterProPRDbContext db)
    {
        var id = Guid.NewGuid();
        db.Clients.Add(
            new ClientRecord
            {
                Id = id,
                DisplayName = "Test Client",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> SeedAzureConnectionAsync(
        MeisterProPRDbContext db,
        Guid clientId,
        ISecretProtectionCodec codec,
        string displayName,
        string secret)
    {
        var connectionId = Guid.NewGuid();
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.AzureDevOps,
                HostBaseUrl = "https://dev.azure.com",
                AuthenticationKind = ScmAuthenticationKind.OAuthClientCredentials,
                OAuthTenantId = $"{displayName}-tenant",
                OAuthClientId = $"{displayName}-client",
                DisplayName = displayName,
                EncryptedSecretMaterial = codec.Protect(secret, SecretPurpose),
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return connectionId;
    }

    private static async Task<Guid> SeedAzureOrganizationScopeAsync(
        MeisterProPRDbContext db,
        Guid clientId,
        Guid connectionId,
        string organizationUrl)
    {
        var scopeId = Guid.NewGuid();
        db.ClientScmScopes.Add(
            new ClientScmScopeRecord
            {
                Id = scopeId,
                ClientId = clientId,
                ConnectionId = connectionId,
                ScopeType = "organization",
                ExternalScopeId = "org",
                ScopePath = organizationUrl,
                DisplayName = "Org",
                VerificationStatus = "verified",
                IsEnabled = true,
                LastVerifiedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return scopeId;
    }

    private sealed class TestableAdoDiscoveryService : AdoDiscoveryService
    {
        private readonly Dictionary<(string ProjectId, string RepositoryId), IReadOnlyList<GitBranchStats>>
            _branchesByRepository = [];

        private readonly IClientScmConnectionRepository _connectionRepository;

        private readonly Dictionary<string, IReadOnlyList<GitRepository>> _repositoriesByProject =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<(string ProjectId, string RepositoryId), GitRepository> _repositoryById = [];
        private readonly IClientScmScopeRepository _scopeRepository;
        private readonly bool _useRepositoryResolution;

        private readonly Dictionary<string, IReadOnlyList<WikiV2>> _wikisByProject =
            new(StringComparer.OrdinalIgnoreCase);

        private IReadOnlyList<TeamProjectReference> _projects = [];
        private bool _scopeEnabled = true;
        private bool _scopeExists = true;

        public TestableAdoDiscoveryService()
            : this(
                Substitute.For<IClientScmConnectionRepository>(),
                Substitute.For<IClientScmScopeRepository>(),
                false)
        {
        }

        public TestableAdoDiscoveryService(
            IClientScmConnectionRepository connectionRepository,
            IClientScmScopeRepository scopeRepository,
            bool useRepositoryResolution = true)
            : base(
                new VssConnectionFactory(Substitute.For<TokenCredential>()),
                connectionRepository,
                scopeRepository)
        {
            this._connectionRepository = connectionRepository;
            this._scopeRepository = scopeRepository;
            this._useRepositoryResolution = useRepositoryResolution;
        }

        public ClientAdoOrganizationScopeDto? LastResolvedScope { get; private set; }

        public AdoConnectionCredentials? LastResolvedCredentials { get; private set; }

        public void SetProjects(params TeamProjectReference[] projects)
        {
            this._projects = projects;
        }

        public void SetRepositories(string projectId, params GitRepository[] repositories)
        {
            this._repositoriesByProject[projectId] = repositories;

            foreach (var repository in repositories)
            {
                this._repositoryById[(projectId, repository.Id.ToString())] = repository;
            }
        }

        public void SetRepository(string projectId, string repositoryId, GitRepository repository)
        {
            this._repositoryById[(projectId, repositoryId)] = repository;
        }

        public void SetBranches(string projectId, string repositoryId, params GitBranchStats[] branches)
        {
            this._branchesByRepository[(projectId, repositoryId)] = branches;
        }

        public void SetWikis(string projectId, params WikiV2[] wikis)
        {
            this._wikisByProject[projectId] = wikis;
        }

        public void SetScopeAvailability(bool exists = true, bool isEnabled = true)
        {
            this._scopeExists = exists;
            this._scopeEnabled = isEnabled;
        }

        protected internal override async
            Task<(ClientAdoOrganizationScopeDto Scope, AdoConnectionCredentials? Credentials, VssConnection
                Connection)> ResolveScopeAsync(
                Guid clientId,
                Guid organizationScopeId,
                CancellationToken ct)
        {
            if (this._useRepositoryResolution)
            {
                var resolvedScope = await AdoProviderAdapterHelpers.ResolveOrganizationScopeByIdAsync(
                                        this._connectionRepository,
                                        this._scopeRepository,
                                        clientId,
                                        organizationScopeId,
                                        ct)
                                    ?? throw new KeyNotFoundException($"Organization scope {organizationScopeId} was not found for client {clientId}.");

                if (!resolvedScope.IsEnabled)
                {
                    throw new InvalidOperationException("The selected organization scope is disabled.");
                }

                var resolvedCredentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(
                    this._connectionRepository,
                    clientId,
                    resolvedScope.ScopePath,
                    ct);
                this.LastResolvedScope = AdoProviderAdapterHelpers.ToAdoOrganizationScopeDto(resolvedScope);
                this.LastResolvedCredentials = resolvedCredentials;
                return (this.LastResolvedScope, resolvedCredentials, null!);
            }

            if (!this._scopeExists)
            {
                throw new KeyNotFoundException($"Organization scope {organizationScopeId} was not found for client {clientId}.");
            }

            if (!this._scopeEnabled)
            {
                throw new InvalidOperationException("The selected organization scope is disabled.");
            }

            var scope = new ClientAdoOrganizationScopeDto(
                organizationScopeId,
                clientId,
                "https://dev.azure.com/test-org",
                "Test Org",
                this._scopeEnabled,
                AdoOrganizationVerificationStatus.Verified,
                null,
                null,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);

            this.LastResolvedScope = scope;
            this.LastResolvedCredentials = null;
            return (scope, null, null!);
        }

        protected internal override Task<IReadOnlyList<TeamProjectReference>> GetProjectsAsync(
            VssConnection connection,
            CancellationToken ct)
        {
            return Task.FromResult(this._projects);
        }

        protected internal override Task<IReadOnlyList<GitRepository>> GetRepositoriesAsync(
            VssConnection connection,
            string projectId,
            CancellationToken ct)
        {
            var repositories = this._repositoriesByProject.TryGetValue(projectId, out var value)
                ? value
                : Array.Empty<GitRepository>();

            return Task.FromResult(repositories);
        }

        protected internal override Task<GitRepository> GetRepositoryAsync(
            VssConnection connection,
            string projectId,
            string repositoryId,
            CancellationToken ct)
        {
            if (this._repositoryById.TryGetValue((projectId, repositoryId), out var repository))
            {
                return Task.FromResult(repository);
            }

            throw new KeyNotFoundException($"Repository {repositoryId} was not configured for project {projectId}.");
        }

        protected internal override Task<IReadOnlyList<GitBranchStats>> GetBranchesAsync(
            VssConnection connection,
            string projectId,
            string repositoryId,
            CancellationToken ct)
        {
            var branches = this._branchesByRepository.TryGetValue((projectId, repositoryId), out var value)
                ? value
                : Array.Empty<GitBranchStats>();

            return Task.FromResult(branches);
        }

        protected internal override Task<IReadOnlyList<WikiV2>> GetWikisAsync(
            VssConnection connection,
            string projectId,
            CancellationToken ct)
        {
            var wikis = this._wikisByProject.TryGetValue(projectId, out var value)
                ? value
                : Array.Empty<WikiV2>();

            return Task.FromResult(wikis);
        }
    }
}
