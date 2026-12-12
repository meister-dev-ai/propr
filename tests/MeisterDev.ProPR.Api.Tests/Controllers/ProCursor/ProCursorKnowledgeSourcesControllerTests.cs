// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Configuration;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;
using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;


namespace MeisterDev.ProPR.Api.Tests.Controllers.ProCursor;

public sealed class ProCursorKnowledgeSourcesControllerTests(ProCursorKnowledgeSourcesControllerTests.ProCursorApiFactory factory)
    : IClassFixture<ProCursorKnowledgeSourcesControllerTests.ProCursorApiFactory>, IAsyncLifetime
{
    public Task InitializeAsync()
    {
        return factory.ResetAsync();
    }

    public Task DisposeAsync()
    {
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CreateGuidedSource_UsesSuppliedSelection()
    {
        using var isolatedFactory = new ProCursorApiFactory();
        var scopeId = Guid.NewGuid();
        var selection = Substitute.For<IReviewConfigurationSelectionService>();
        var connectionId = Guid.NewGuid();
        var context = new ConnectionDiscoveryContext(isolatedFactory.ClientId, connectionId, new(ScmProvider.AzureDevOps, "https://dev.azure.com"));
        selection.GetConnectionContextAsync(isolatedFactory.ClientId, connectionId, Arg.Any<CancellationToken>()).Returns(context);
        selection.GetDescriptor(context).Returns(
            new ConnectionDiscoveryDescriptor(
                ScmProvider.AzureDevOps, "Organization", "Project", [new(ProCursorSourceKind.Repository, "Repository")], true, true));
        selection.GetScopesAsync(context, Arg.Any<CancellationToken>()).Returns([new ConnectionDiscoveryScope(scopeId.ToString(), "Organization", scopeId)]);
        selection.GetSourcesAsync(context, scopeId.ToString(), "project-a", ProCursorSourceKind.Repository, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<ConnectionDiscoverySource>>(new InvalidOperationException("selection guided refusal")));
        using var selectedFactory = isolatedFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(selection)));
        var client = selectedFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/clients/{isolatedFactory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", isolatedFactory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo", sourceKind = "repository", organizationScopeId = scopeId, connectionId, scopeKey = scopeId.ToString(),
                providerProjectKey = "project-a", canonicalSourceRef = new { provider = "azureDevOps", value = "repo-guided" },
                sourceDisplayName = "Selected Repository", defaultBranch = "main", symbolMode = "auto",
                trackedBranches = new[] { new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true } },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("selection guided refusal", await response.Content.ReadAsStringAsync());
        await selection.Received(1).GetSourcesAsync(
            context, scopeId.ToString(), "project-a", ProCursorSourceKind.Repository,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateSource_ClientAdministrator_Returns201AndPersistsSource()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo",
                sourceKind = "repository",
                providerScopePath = "https://dev.azure.com/test-org",
                providerProjectKey = "project-a",
                repositoryId = "repo-a",
                defaultBranch = "main",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        Assert.Equal(1, await db.ProCursorKnowledgeSources.CountAsync(source => source.ClientId == factory.ClientId));
        Assert.Equal(1, await db.ProCursorTrackedBranches.CountAsync());
    }

    [Fact]
    public async Task CreateSource_ClientAdministrator_Returns201AndPersistsGuidedRepositorySource()
    {
        var organizationScopeId = await factory.SeedOrganizationScopeAsync(
            "https://dev.azure.com/test-org",
            "Test Org");
        var canonicalSourceRef = new CanonicalSourceReferenceDto("azureDevOps", "repo-guided");

        factory.AdoDiscoveryService
            .ListSourceOptionsAsync(
                factory.ClientId,
                organizationScopeId,
                "project-a",
                ProCursorSourceKind.Repository,
                Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .Returns(
                Task.FromResult<IReadOnlyList<ScmDiscoverySourceOption>>(
                    [new ScmDiscoverySourceOption("repository", canonicalSourceRef, "Contoso.Api", "main")]));
        factory.AdoDiscoveryService
            .ListBranchOptionsAsync(
                factory.ClientId,
                organizationScopeId,
                "project-a",
                ProCursorSourceKind.Repository,
                Arg.Is<CanonicalSourceReferenceDto>(value =>
                    value.Provider == canonicalSourceRef.Provider &&
                    value.Value == canonicalSourceRef.Value),
                Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .Returns(Task.FromResult<IReadOnlyList<ScmDiscoveryBranchOption>>([new ScmDiscoveryBranchOption("main", true)]));

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo",
                sourceKind = "repository",
                organizationScopeId,
                providerProjectKey = "project-a",
                canonicalSourceRef = new { provider = canonicalSourceRef.Provider, value = canonicalSourceRef.Value },
                sourceDisplayName = "Contoso.Api",
                defaultBranch = "main",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var source =
            await db.ProCursorKnowledgeSources.SingleAsync(candidate => candidate.ClientId == factory.ClientId);
        Assert.Equal(organizationScopeId, source.OrganizationScopeId);
        Assert.Equal("https://dev.azure.com/test-org", source.ProviderScopePath);
        Assert.Equal("project-a", source.ProviderProjectKey);
        Assert.Equal("repo-guided", source.RepositoryId);
        Assert.Equal("azureDevOps", source.CanonicalSourceProvider);
        Assert.Equal("repo-guided", source.CanonicalSourceValue);
        Assert.Equal("Contoso.Api", source.SourceDisplayName);
    }

    [Fact]
    public async Task CreateSource_ClientAdministrator_Returns201AndPersistsGuidedWikiSource()
    {
        var organizationScopeId = await factory.SeedOrganizationScopeAsync(
            "https://dev.azure.com/test-org",
            "Test Org");
        var canonicalSourceRef = new CanonicalSourceReferenceDto("azureDevOps", "wiki-guided");

        factory.AdoDiscoveryService
            .ListSourceOptionsAsync(
                factory.ClientId,
                organizationScopeId,
                "project-a",
                ProCursorSourceKind.AdoWiki,
                Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .Returns(
                Task.FromResult<IReadOnlyList<ScmDiscoverySourceOption>>(
                    [new ScmDiscoverySourceOption("adoWiki", canonicalSourceRef, "Engineering Wiki", "wikiMain")]));
        factory.AdoDiscoveryService
            .ListBranchOptionsAsync(
                factory.ClientId,
                organizationScopeId,
                "project-a",
                ProCursorSourceKind.AdoWiki,
                Arg.Is<CanonicalSourceReferenceDto>(value =>
                    value.Provider == canonicalSourceRef.Provider &&
                    value.Value == canonicalSourceRef.Value),
                Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .Returns(Task.FromResult<IReadOnlyList<ScmDiscoveryBranchOption>>([new ScmDiscoveryBranchOption("wikiMain", true)]));

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Wiki",
                sourceKind = "adoWiki",
                organizationScopeId,
                providerProjectKey = "project-a",
                canonicalSourceRef = new { provider = canonicalSourceRef.Provider, value = canonicalSourceRef.Value },
                sourceDisplayName = "Engineering Wiki",
                defaultBranch = "wikiMain",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "wikiMain", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var source =
            await db.ProCursorKnowledgeSources.SingleAsync(candidate => candidate.ClientId == factory.ClientId);
        Assert.Equal(ProCursorSourceKind.AdoWiki, source.SourceKind);
        Assert.Equal(organizationScopeId, source.OrganizationScopeId);
        Assert.Equal("wiki-guided", source.RepositoryId);
        Assert.Equal("azureDevOps", source.CanonicalSourceProvider);
        Assert.Equal("wiki-guided", source.CanonicalSourceValue);
        Assert.Equal("Engineering Wiki", source.SourceDisplayName);
    }

    [Fact]
    public async Task CreateSource_ClientAdministrator_Returns409WhenGuidedSourceSelectionIsStale()
    {
        var organizationScopeId = await factory.SeedOrganizationScopeAsync(
            "https://dev.azure.com/test-org",
            "Test Org");
        var canonicalSourceRef = new CanonicalSourceReferenceDto("azureDevOps", "repo-stale");

        factory.AdoDiscoveryService
            .ListSourceOptionsAsync(
                factory.ClientId,
                organizationScopeId,
                "project-a",
                ProCursorSourceKind.Repository,
                Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
            .Returns(Task.FromResult<IReadOnlyList<ScmDiscoverySourceOption>>([]));

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo",
                sourceKind = "repository",
                organizationScopeId,
                providerProjectKey = "project-a",
                canonicalSourceRef = new { provider = canonicalSourceRef.Provider, value = canonicalSourceRef.Value },
                sourceDisplayName = "Missing Repo",
                defaultBranch = "main",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("selected source", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSource_ClientAdministrator_Returns404WhenOrganizationScopeBelongsToDifferentClient()
    {
        var otherClientScopeId = await factory.SeedOrganizationScopeAsync(
            "https://dev.azure.com/other-org",
            "Other Org",
            clientId: factory.OtherClientId);

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo",
                sourceKind = "repository",
                organizationScopeId = otherClientScopeId,
                providerProjectKey = "project-a",
                canonicalSourceRef = new { provider = "azureDevOps", value = "repo-guided" },
                sourceDisplayName = "Repo Guided",
                defaultBranch = "main",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }


    [Fact]
    public async Task CreateSource_ClientUser_Returns403()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateClientUserToken());
        request.Content = JsonContent.Create(
            new
            {
                displayName = "Knowledge Repo",
                sourceKind = "repository",
                providerScopePath = "https://dev.azure.com/test-org",
                providerProjectKey = "project-a",
                repositoryId = "repo-a",
                defaultBranch = "main",
                symbolMode = "auto",
                trackedBranches = new[]
                {
                    new { branchName = "main", refreshTriggerMode = "branchUpdate", miniIndexEnabled = true },
                },
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ListSources_ClientUser_ReturnsRepositoryAndWikiSources()
    {
        await factory.SeedSourceAsync("Repo Source", repositoryId: "repo-source", defaultBranch: "main");
        await factory.SeedSourceAsync(
            "Wiki Source",
            ProCursorSourceKind.AdoWiki,
            "wiki-source",
            "wikiMaster");

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/procursor/sources");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateClientUserToken());

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Equal(2, body.GetArrayLength());
        var displayNames = body.EnumerateArray()
            .Select(item => item.GetProperty("displayName").GetString())
            .ToArray();
        Assert.Contains("Repo Source", displayNames);
        Assert.Contains("Wiki Source", displayNames);
    }

    [Fact]
    public async Task QueueRefresh_ClientAdministrator_Returns202AndCreatesPendingJob()
    {
        var sourceId = await factory.SeedSourceAsync();
        var branchId = await factory.GetOnlyTrackedBranchIdAsync(sourceId);

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources/{sourceId}/refresh");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        request.Content = JsonContent.Create(new { trackedBranchId = branchId, jobKind = "refresh" });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProCursorOperationalDbContext>();
        Assert.Equal(1, await db.ProCursorIndexJobs.CountAsync(job => job.KnowledgeSourceId == sourceId));
    }

    [Fact]
    public async Task TrackedBranchEndpoints_AddUpdateRemoveBranch()
    {
        var sourceId = await factory.SeedSourceAsync();
        var client = factory.CreateClient();

        using var addRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/admin/clients/{factory.ClientId}/procursor/sources/{sourceId}/branches");
        addRequest.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        addRequest.Content = JsonContent.Create(new { branchName = "release/1.0", refreshTriggerMode = "manual", miniIndexEnabled = false });
        var addResponse = await client.SendAsync(addRequest);
        Assert.Equal(HttpStatusCode.Created, addResponse.StatusCode);

        var createdBranch = JsonDocument.Parse(await addResponse.Content.ReadAsStringAsync()).RootElement;
        var branchId = createdBranch.GetProperty("branchId").GetGuid();

        using var updateRequest = new HttpRequestMessage(
            HttpMethod.Put,
            $"/admin/clients/{factory.ClientId}/procursor/sources/{sourceId}/branches/{branchId}");
        updateRequest.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        updateRequest.Content = JsonContent.Create(new { refreshTriggerMode = "branchUpdate", miniIndexEnabled = true, isEnabled = true });
        var updateResponse = await client.SendAsync(updateRequest);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var listRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/procursor/sources/{sourceId}/branches");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateClientUserToken());
        var listResponse = await client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

        using var deleteRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            $"/admin/clients/{factory.ClientId}/procursor/sources/{sourceId}/branches/{branchId}");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientAdministratorToken());
        var deleteResponse = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task BrokerMaterialize_WithoutSharedKey_Returns401()
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "/internal/propr/procursor/broker/scm/materialize",
            this.CreateMaterializationRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task BrokerMaterialize_WithSharedKey_DelegatesToScmBroker()
    {
        var request = this.CreateMaterializationRequest();
        factory.ScmBroker.MaterializeAsync(
                Arg.Any<ProCursorKnowledgeSourceDto>(),
                Arg.Any<ProCursorTrackedBranchDto>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new ProCursorScmMaterializationResponse(
                    "abc123",
                    [new ProCursorScmFileDto("src/Greeter.cs", "public class Greeter {}")]));

        var client = this.CreateBrokerClient();
        var response = await client.PostAsJsonAsync(
            "/internal/propr/procursor/broker/scm/materialize",
            request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("abc123", payload.GetProperty("commitSha").GetString());
        Assert.Equal("src/Greeter.cs", payload.GetProperty("files")[0].GetProperty("path").GetString());
        await factory.ScmBroker.Received(1).MaterializeAsync(
            Arg.Is<ProCursorKnowledgeSourceDto>(source =>
                source.ClientId == factory.ClientId &&
                source.RepositoryId == "repo-a" &&
                source.DefaultBranch == "main"),
            Arg.Is<ProCursorTrackedBranchDto>(branch =>
                branch.BranchName == "main" &&
                branch.RefreshTriggerMode == ProCursorRefreshTriggerMode.BranchUpdate),
            "requested-sha",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BrokerGenerateEmbeddings_WhenBrokerUnavailable_Returns503()
    {
        factory.EmbeddingBroker.GenerateEmbeddingsAsync(
                Arg.Any<Guid>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<ProCursorEmbeddingBatchResponse>>(_ =>
                throw new ProCursorDependencyUnavailableException("embedding runtime unavailable"));

        var client = this.CreateBrokerClient();
        var response = await client.PostAsJsonAsync(
            "/internal/propr/procursor/broker/embeddings/generate",
            new ProCursorEmbeddingBatchRequest(factory.ClientId, ["alpha", "beta"], 1536));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        // The raw exception text must not leak to the client; a stable generic message is returned instead.
        Assert.Equal("The upstream ProCursor dependency is unavailable.", payload.GetProperty("error").GetString());
    }


    private HttpClient CreateBrokerClient()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(ProCursorSharedKeyAuthenticationDefaults.HeaderName, ProCursorApiFactory.SharedKey);
        return client;
    }

    private ProCursorScmMaterializationRequest CreateMaterializationRequest()
    {
        var trackedBranch = new ProCursorTrackedBranchDto(
            Guid.NewGuid(),
            "main",
            ProCursorRefreshTriggerMode.BranchUpdate,
            true,
            null,
            null,
            true,
            "fresh");

        return new ProCursorScmMaterializationRequest(
            new ProCursorKnowledgeSourceDto(
                Guid.NewGuid(),
                factory.ClientId,
                "Knowledge Repo",
                ProCursorSourceKind.Repository,
                "https://dev.azure.com/test-org",
                "project-a",
                "repo-a",
                "main",
                null,
                true,
                "auto",
                null,
                [trackedBranch],
                null,
                null,
                "Knowledge Repo"),
            trackedBranch,
            "requested-sha");
    }

    public sealed class ProCursorApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-procursor-api-jwt-secret-32char";
        public const string SharedKey = "test-procursor-shared-key";

        private readonly string _dbName = $"TestDb_ProCursor_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();
        private readonly string _operationalDbName = $"TestDb_ProCursor_Operational_{Guid.NewGuid()}";

        public Guid ClientId { get; } = Guid.NewGuid();
        public Guid OtherClientId { get; } = Guid.NewGuid();
        public Guid ClientAdministratorUserId { get; } = Guid.NewGuid();
        public Guid ClientUserId { get; } = Guid.NewGuid();

        public IProviderAdminDiscoveryService AdoDiscoveryService { get; } =
            MeisterDev.ProPR.TestSupport.AdoGuidedDiscoveryTestSupport.Create();

        public IProCursorScmBroker ScmBroker { get; } = Substitute.For<IProCursorScmBroker>();

        public IProCursorEmbeddingBroker EmbeddingBroker { get; } = Substitute.For<IProCursorEmbeddingBroker>();

        public string GenerateClientAdministratorToken()
        {
            return this.GenerateToken(this.ClientAdministratorUserId, AppUserRole.User);
        }

        public string GenerateClientUserToken()
        {
            return this.GenerateToken(this.ClientUserId, AppUserRole.User);
        }

        public async Task<Guid> SeedSourceAsync(
            string displayName = "Seeded Source",
            ProCursorSourceKind sourceKind = ProCursorSourceKind.Repository,
            string repositoryId = "seed-repo",
            string defaultBranch = "main")
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();

            var source = new ProCursorKnowledgeSource(
                Guid.NewGuid(),
                this.ClientId,
                displayName,
                sourceKind,
                "https://dev.azure.com/test-org",
                "seed-project",
                repositoryId,
                defaultBranch,
                null,
                true,
                "auto");
            source.AddTrackedBranch(Guid.NewGuid(), defaultBranch, ProCursorRefreshTriggerMode.BranchUpdate, true);

            db.ProCursorKnowledgeSources.Add(source);
            await db.SaveChangesAsync();
            return source.Id;
        }

        public async Task<Guid> SeedOrganizationScopeAsync(
            string organizationUrl,
            string? displayName = null,
            bool isEnabled = true,
            Guid? clientId = null)
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            var resolvedClientId = clientId ?? this.ClientId;

            var connectionId = Guid.NewGuid();
            db.ClientScmConnections.Add(
                new ClientScmConnectionRecord
                {
                    Id = connectionId,
                    ClientId = resolvedClientId,
                    Provider = ScmProvider.AzureDevOps,
                    HostBaseUrl = "https://dev.azure.com",
                    AuthenticationKind = ScmAuthenticationKind.OAuthClientCredentials,
                    OAuthTenantId = "contoso.onmicrosoft.com",
                    OAuthClientId = "11111111-1111-1111-1111-111111111111",
                    DisplayName = displayName ?? organizationUrl,
                    EncryptedSecretMaterial = scope.ServiceProvider.GetRequiredService<ISecretProtectionCodec>()
                        .Protect("fixture-secret", "ClientScmConnectionSecret"),
                    VerificationStatus = "verified",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });

            var record = new ClientScmScopeRecord
            {
                Id = Guid.NewGuid(),
                ClientId = resolvedClientId,
                ConnectionId = connectionId,
                ScopeType = "organization",
                ExternalScopeId = "test-org",
                ScopePath = organizationUrl,
                DisplayName = displayName ?? organizationUrl,
                IsEnabled = isEnabled,
                VerificationStatus = "verified",
                LastVerifiedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            db.ClientScmScopes.Add(record);
            await db.SaveChangesAsync();
            return record.Id;
        }

        public async Task<Guid> GetOnlyTrackedBranchIdAsync(Guid sourceId)
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            return await db.ProCursorTrackedBranches
                .Where(branch => branch.KnowledgeSourceId == sourceId)
                .Select(branch => branch.Id)
                .SingleAsync();
        }

        public async Task ResetAsync()
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            var operationalDb = scope.ServiceProvider.GetRequiredService<ProCursorOperationalDbContext>();

            operationalDb.ProCursorTokenUsageRollups.RemoveRange(operationalDb.ProCursorTokenUsageRollups);
            operationalDb.ProCursorTokenUsageEvents.RemoveRange(operationalDb.ProCursorTokenUsageEvents);
            operationalDb.ProCursorSymbolEdges.RemoveRange(operationalDb.ProCursorSymbolEdges);
            operationalDb.ProCursorSymbolRecords.RemoveRange(operationalDb.ProCursorSymbolRecords);
            operationalDb.ProCursorKnowledgeChunks.RemoveRange(operationalDb.ProCursorKnowledgeChunks);
            operationalDb.ProCursorIndexSnapshots.RemoveRange(operationalDb.ProCursorIndexSnapshots);
            operationalDb.ProCursorIndexJobs.RemoveRange(operationalDb.ProCursorIndexJobs);
            db.ProCursorTrackedBranches.RemoveRange(db.ProCursorTrackedBranches);
            db.ProCursorKnowledgeSources.RemoveRange(db.ProCursorKnowledgeSources);
            db.ClientScmScopes.RemoveRange(db.ClientScmScopes);
            db.ClientScmConnections.RemoveRange(db.ClientScmConnections);
            await operationalDb.SaveChangesAsync();
            await db.SaveChangesAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
            builder.UseSetting("DB_CONNECTION_STRING", string.Empty);
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);
            builder.UseSetting("PROCURSOR_SHARED_KEY", SharedKey);
            builder.UseSetting("PROCURSOR_REFRESH_POLL_SECONDS", "17");

            var dbName = this._dbName;
            var operationalDbName = this._operationalDbName;
            var dbRoot = this._dbRoot;
            var clientId = this.ClientId;
            var otherClientId = this.OtherClientId;
            var clientAdministratorUserId = this.ClientAdministratorUserId;
            var clientUserId = this.ClientUserId;

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IJwtTokenService, JwtTokenService>();
                services.AddDbContext<MeisterProPRDbContext>(options => options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddDbContextFactory<MeisterProPRDbContext>(options =>
                    options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddDbContext<ProCursorOperationalDbContext>(options =>
                    options.UseInMemoryDatabase(operationalDbName, dbRoot));
                services.AddDbContextFactory<ProCursorOperationalDbContext>(options =>
                    options.UseInMemoryDatabase(operationalDbName, dbRoot));
                services.AddScoped<IClientAdminService, ClientAdminService>();
                // The licensing module is not composed here, so client creation admits through a gate with no ceiling.
                services.AddScoped<IStockQuotaGate, UnlimitedStockQuotaGate>();
                services.AddScoped<IClientScmConnectionRepository, ClientScmConnectionRepository>();
                services.AddScoped<IClientScmScopeRepository, ClientScmScopeRepository>();
                services.AddScoped<IClientAdoOrganizationScopeRepository, ClientAdoOrganizationScopeRepository>();
                services.AddScoped<IProCursorKnowledgeSourceRepository, ProCursorKnowledgeSourceRepository>();
                services.AddScoped<IProCursorIndexJobRepository, ProCursorIndexJobRepository>();
                services.AddScoped<IProCursorIndexSnapshotRepository, ProCursorIndexSnapshotRepository>();
                services.AddScoped<IProCursorTokenUsageReadRepository, ProCursorTokenUsageReadRepository>();
                services.AddScoped<ProCursorSymbolGraphRepository>();
                services.AddScoped<IProCursorSymbolGraphRepository>(sp =>
                    sp.GetRequiredService<ProCursorSymbolGraphRepository>());
                services.RemoveAll<IProCursorGateway>();
                services.RemoveAll<IProCursorScmBroker>();
                services.RemoveAll<IProCursorEmbeddingBroker>();
                services.AddScoped<IProCursorGateway, TestManagedRemoteProCursorGateway>();
                services.AddSingleton(this.ScmBroker);
                services.AddSingleton(this.EmbeddingBroker);

                ReplaceService(services, Substitute.For<IPullRequestFetcher>());
                ReplaceService(services, Substitute.For<IAdoCommentPoster>());
                ReplaceService(services, Substitute.For<IAssignedReviewDiscoveryService>());

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(clientAdministratorUserId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<AppUser?>(
                            new AppUser
                            {
                                Id = clientAdministratorUserId,
                                Username = "client.admin",
                                GlobalRole = AppUserRole.User,
                                IsActive = true,
                                CreatedAt = DateTimeOffset.UtcNow,
                                ClientAssignments =
                                {
                                    new UserClientRole
                                    {
                                        Id = Guid.NewGuid(),
                                        UserId = clientAdministratorUserId,
                                        ClientId = clientId,
                                        Role = ClientRole.ClientAdministrator,
                                        AssignedAt = DateTimeOffset.UtcNow,
                                    },
                                },
                            }));
                userRepo.GetByIdWithAssignmentsAsync(clientUserId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<AppUser?>(
                            new AppUser
                            {
                                Id = clientUserId,
                                Username = "client.user",
                                GlobalRole = AppUserRole.User,
                                IsActive = true,
                                CreatedAt = DateTimeOffset.UtcNow,
                                ClientAssignments =
                                {
                                    new UserClientRole
                                    {
                                        Id = Guid.NewGuid(),
                                        UserId = clientUserId,
                                        ClientId = clientId,
                                        Role = ClientRole.ClientUser,
                                        AssignedAt = DateTimeOffset.UtcNow,
                                    },
                                },
                            }));
                userRepo.GetByIdWithAssignmentsAsync(
                        Arg.Is<Guid>(id => id != clientAdministratorUserId && id != clientUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                services.AddSingleton(userRepo);

                var crawlRepo = Substitute.For<ICrawlConfigurationRepository>();
                crawlRepo.GetAllActiveAsync(Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<CrawlConfigurationDto>>([]));
                services.AddSingleton(crawlRepo);

                this.AdoDiscoveryService.ListProjectOptionsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>(), Arg.Any<Guid?>())
                    .Returns(call => Task.FromResult<IReadOnlyList<ScmDiscoveryProjectOption>>([new(call.ArgAt<Guid>(1), "project-a", "Project A")]));

                services.AddScoped<IProviderAdminDiscoveryService>(sp =>
                    new TestProviderAdminDiscoveryService(
                        this.AdoDiscoveryService,
                        sp.GetRequiredService<MeisterProPRDbContext>()));
                services.AddScoped<IScmProviderRegistry>(sp =>
                {
                    var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
                    providerRegistry.IsRegistered(ScmProvider.AzureDevOps).Returns(true);
                    providerRegistry.GetRepositoryDiscoveryProvider(ScmProvider.AzureDevOps)
                        .Returns(sp.GetServices<IRepositoryDiscoveryProvider>().Single(provider => provider.Provider == ScmProvider.AzureDevOps));
                    providerRegistry.GetProviderAdminDiscoveryService(ScmProvider.AzureDevOps)
                        .Returns(sp.GetRequiredService<IProviderAdminDiscoveryService>());
                    return providerRegistry;
                });

                services.AddSingleton(Substitute.For<IProtocolRecorder>());
                services.AddSingleton(Substitute.For<IMemoryActivityLog>());
                services.AddSingleton(Substitute.For<IThreadMemoryRepository>());
                services.AddSingleton(Substitute.For<IProCursorTokenUsageRebuildService>());
                services.AddSingleton(Substitute.For<IJobRepository>());
                services.AddSingleton(Substitute.For<IClientRegistry>());

                // The session endpoint needs these, and a host without a database registers neither.
                services.AddSingleton(Substitute.For<IRefreshTokenRepository>());
                services.AddSingleton(Substitute.For<IAccountLockoutService>());

                var embeddingModelId = Guid.NewGuid();
                var embeddingModel = new AiConfiguredModelDto(
                    embeddingModelId,
                    "text-embedding-3-small",
                    "text-embedding-3-small",
                    [AiOperationKind.Embedding],
                    [ProviderDeclaredProtocolModes.Auto, ProviderDeclaredProtocolModes.Embeddings],
                    "cl100k_base",
                    8192,
                    1536);
                var embeddingBinding = new AiPurposeBindingDto(
                    Guid.NewGuid(),
                    AiPurpose.EmbeddingDefault,
                    embeddingModelId,
                    embeddingModel.RemoteModelId,
                    ProviderDeclaredProtocolModes.Embeddings);
                var embeddingConnection = new AiConnectionDto(
                    Guid.NewGuid(),
                    clientId,
                    "Embedding Connection",
                    "meisterdev/azureOpenAi",
                    "https://embeddings.openai.azure.com/",
                    "meisterdev/azureOpenAi:AzureIdentity",
                    AiDiscoveryMode.ManualOnly,
                    false,
                    [embeddingModel],
                    [embeddingBinding],
                    AiVerificationResultDto.NeverVerified,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow);
                var embeddingGenerator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
                embeddingGenerator.GenerateAsync(
                        Arg.Any<IEnumerable<string>>(),
                        Arg.Any<EmbeddingGenerationOptions?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        var inputs = ((IEnumerable<string>)callInfo[0]).ToList();
                        return new GeneratedEmbeddings<Embedding<float>>(
                            inputs.Select(_ => new Embedding<float>(new float[embeddingModel.EmbeddingDimensions!.Value])).ToList());
                    });

                var aiRuntimeResolver = Substitute.For<IAiRuntimeResolver>();
                aiRuntimeResolver.ResolveEmbeddingRuntimeAsync(
                        Arg.Any<Guid>(),
                        AiPurpose.EmbeddingDefault,
                        Arg.Any<int?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(_ =>
                        new ResolvedAiEmbeddingRuntime(
                            embeddingConnection,
                            embeddingModel,
                            embeddingBinding,
                            embeddingGenerator,
                            embeddingModel.TokenizerName!,
                            embeddingModel.EmbeddingDimensions!.Value));
                services.RemoveAll<IAiRuntimeResolver>();
                services.AddSingleton(aiRuntimeResolver);

                var aiConnectionRepository = Substitute.For<IAiConnectionRepository>();
                aiConnectionRepository.GetByClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<AiConnectionDto>>([]));
                aiConnectionRepository.GetForTierAsync(
                        clientId,
                        AiConnectionModelCategory.Embedding,
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AiConnectionDto?>(embeddingConnection));
                aiConnectionRepository.GetActiveForClientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AiConnectionDto?>(null));
                services.AddSingleton(aiConnectionRepository);
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.AddRange(
                new ClientRecord
                {
                    Id = this.ClientId,
                    DisplayName = "ProCursor Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                new ClientRecord
                {
                    Id = this.OtherClientId,
                    DisplayName = "Other Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            db.SaveChanges();

            return host;
        }

        private string GenerateToken(Guid userId, AppUserRole role)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                    new[]
                    {
                        new Claim("sub", userId.ToString()),
                        new Claim("global_role", role.ToString()),
                    }),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                Issuer = "meisterpropr",
                Audience = "meisterpropr",
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        private static void ReplaceService<T>(IServiceCollection services, T implementation) where T : class
        {
            var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(T));
            if (descriptor is not null)
            {
                services.Remove(descriptor);
            }

            services.AddSingleton(implementation);
        }

        private sealed class TestManagedRemoteProCursorGateway(
            IProCursorKnowledgeSourceRepository knowledgeSourceRepository,
            ProCursorOperationalDbContext operationalDb) : IProCursorGateway
        {
            public async Task<IReadOnlyList<ProCursorKnowledgeSourceDto>> ListSourcesAsync(Guid clientId, CancellationToken ct = default)
            {
                var sources = await knowledgeSourceRepository.ListByClientAsync(clientId, ct);
                var snapshots = await operationalDb.ProCursorIndexSnapshots
                    .Where(snapshot => snapshot.KnowledgeSourceId != Guid.Empty)
                    .ToListAsync(ct);

                return sources
                    .Select(source => MapSource(source, GetLatestSnapshotForSource(source, snapshots)))
                    .ToList()
                    .AsReadOnly();
            }

            public async Task<ProCursorKnowledgeSourceDto> CreateSourceAsync(
                Guid clientId,
                ProCursorKnowledgeSourceRegistrationRequest request,
                CancellationToken ct = default)
            {
                if (request.TrackedBranches.Count == 0)
                {
                    throw new InvalidOperationException("At least one tracked branch is required.");
                }

                var duplicateExists = await knowledgeSourceRepository.ExistsAsync(
                    clientId,
                    request.SourceKind,
                    request.ProviderScopePath?.Trim() ?? string.Empty,
                    request.ProviderProjectKey.Trim(),
                    request.RepositoryId?.Trim() ?? string.Empty,
                    request.RootPath,
                    ct);

                if (duplicateExists)
                {
                    throw new InvalidOperationException("A ProCursor source with the same coordinates already exists for this client.");
                }

                var source = new ProCursorKnowledgeSource(
                    Guid.NewGuid(),
                    clientId,
                    request.DisplayName,
                    request.SourceKind,
                    request.ProviderScopePath?.Trim() ?? string.Empty,
                    request.ProviderProjectKey.Trim(),
                    request.RepositoryId?.Trim() ?? string.Empty,
                    request.DefaultBranch,
                    request.RootPath,
                    true,
                    request.SymbolMode,
                    request.OrganizationScopeId,
                    request.CanonicalSourceRef?.Provider,
                    request.CanonicalSourceRef?.Value,
                    NormalizeOptional(request.SourceDisplayName) ?? request.RepositoryId?.Trim());

                foreach (var trackedBranch in request.TrackedBranches)
                {
                    source.AddTrackedBranch(
                        Guid.NewGuid(),
                        trackedBranch.BranchName,
                        trackedBranch.RefreshTriggerMode,
                        trackedBranch.MiniIndexEnabled);
                }

                await knowledgeSourceRepository.AddAsync(source, ct);
                return MapSource(source, null);
            }

            public async Task<ProCursorIndexJobDto> QueueRefreshAsync(
                Guid clientId,
                Guid sourceId,
                ProCursorRefreshRequest request,
                CancellationToken ct = default)
            {
                var source = await knowledgeSourceRepository.GetByIdAsync(clientId, sourceId, ct)
                             ?? throw new KeyNotFoundException($"ProCursor source {sourceId} was not found for client {clientId}.");

                var trackedBranch = ResolveTrackedBranch(source, request.TrackedBranchId)
                                    ?? throw new KeyNotFoundException($"Tracked branch was not found for source {sourceId}.");

                var jobKind = string.IsNullOrWhiteSpace(request.JobKind) ? "refresh" : request.JobKind.Trim();
                var job = new ProCursorIndexJob(
                    Guid.NewGuid(),
                    sourceId,
                    trackedBranch.Id,
                    NormalizeOptional(request.RequestedCommitSha),
                    jobKind,
                    $"test:{sourceId:D}:{trackedBranch.Id:D}:{jobKind}:{NormalizeOptional(request.RequestedCommitSha) ?? "latest"}");

                operationalDb.ProCursorIndexJobs.Add(job);
                await operationalDb.SaveChangesAsync(ct);

                return new ProCursorIndexJobDto(
                    job.Id,
                    job.KnowledgeSourceId,
                    job.TrackedBranchId,
                    trackedBranch.BranchName,
                    job.RequestedCommitSha,
                    job.JobKind,
                    job.Status,
                    job.QueuedAt,
                    job.StartedAt,
                    job.CompletedAt,
                    job.FailureReason);
            }

            public async Task<IReadOnlyList<ProCursorTrackedBranchDto>> ListTrackedBranchesAsync(
                Guid clientId,
                Guid sourceId,
                CancellationToken ct = default)
            {
                var source = await knowledgeSourceRepository.GetByIdAsync(clientId, sourceId, ct)
                             ?? throw new KeyNotFoundException($"ProCursor source {sourceId} was not found for client {clientId}.");

                var snapshots = await operationalDb.ProCursorIndexSnapshots
                    .Where(snapshot => snapshot.KnowledgeSourceId == sourceId)
                    .ToListAsync(ct);

                return source.TrackedBranches
                    .OrderBy(branch => branch.BranchName, StringComparer.OrdinalIgnoreCase)
                    .Select(branch =>
                    {
                        var latestSnapshot = GetLatestSnapshotForBranch(branch.Id, snapshots);
                        return MapTrackedBranch(branch, latestSnapshot);
                    })
                    .ToList()
                    .AsReadOnly();
            }

            public async Task<ProCursorTrackedBranchDto> AddTrackedBranchAsync(
                Guid clientId,
                Guid sourceId,
                ProCursorTrackedBranchCreateRequest request,
                CancellationToken ct = default)
            {
                var source = await knowledgeSourceRepository.GetByIdAsync(clientId, sourceId, ct)
                             ?? throw new KeyNotFoundException($"ProCursor source {sourceId} was not found for client {clientId}.");

                var branch = source.AddTrackedBranch(
                    Guid.NewGuid(),
                    request.BranchName,
                    request.RefreshTriggerMode,
                    request.MiniIndexEnabled);

                await knowledgeSourceRepository.UpdateAsync(source, ct);
                return MapTrackedBranch(branch, null);
            }

            public async Task<ProCursorTrackedBranchDto?> UpdateTrackedBranchAsync(
                Guid clientId,
                Guid sourceId,
                Guid trackedBranchId,
                ProCursorTrackedBranchUpdateRequest request,
                CancellationToken ct = default)
            {
                var source = await knowledgeSourceRepository.GetByIdAsync(clientId, sourceId, ct)
                             ?? throw new KeyNotFoundException($"ProCursor source {sourceId} was not found for client {clientId}.");
                var branch = source.TrackedBranches.FirstOrDefault(candidate => candidate.Id == trackedBranchId);
                if (branch is null)
                {
                    return null;
                }

                branch.UpdateSettings(
                    request.RefreshTriggerMode ?? branch.RefreshTriggerMode,
                    request.MiniIndexEnabled ?? branch.MiniIndexEnabled,
                    request.IsEnabled);

                await knowledgeSourceRepository.UpdateAsync(source, ct);

                var latestSnapshot = await operationalDb.ProCursorIndexSnapshots
                    .Where(snapshot => snapshot.TrackedBranchId == trackedBranchId)
                    .OrderByDescending(snapshot => snapshot.CreatedAt)
                    .FirstOrDefaultAsync(ct);

                return MapTrackedBranch(branch, latestSnapshot);
            }

            public async Task<bool> RemoveTrackedBranchAsync(
                Guid clientId,
                Guid sourceId,
                Guid trackedBranchId,
                CancellationToken ct = default)
            {
                var source = await knowledgeSourceRepository.GetByIdAsync(clientId, sourceId, ct)
                             ?? throw new KeyNotFoundException($"ProCursor source {sourceId} was not found for client {clientId}.");

                if (source.TrackedBranches.Count <= 1)
                {
                    throw new InvalidOperationException("The last tracked branch cannot be removed.");
                }

                return await knowledgeSourceRepository.DeleteTrackedBranchAsync(clientId, sourceId, trackedBranchId, ct);
            }

            public Task<ProCursorKnowledgeAnswerDto> AskKnowledgeAsync(
                ProCursorKnowledgeQueryRequest request,
                CancellationToken ct = default)
            {
                throw new ProCursorDependencyUnavailableException("The configured ProCursor service is unavailable.");
            }

            public Task<ProCursorSymbolInsightDto> GetSymbolInsightAsync(
                ProCursorSymbolQueryRequest request,
                CancellationToken ct = default)
            {
                throw new ProCursorDependencyUnavailableException("The configured ProCursor service is unavailable.");
            }

            private static ProCursorTrackedBranch? ResolveTrackedBranch(ProCursorKnowledgeSource source, Guid? trackedBranchId)
            {
                if (trackedBranchId.HasValue)
                {
                    return source.TrackedBranches.FirstOrDefault(branch => branch.Id == trackedBranchId.Value);
                }

                return source.TrackedBranches.FirstOrDefault(branch =>
                           string.Equals(branch.BranchName, source.DefaultBranch, StringComparison.OrdinalIgnoreCase))
                       ?? source.TrackedBranches.FirstOrDefault();
            }

            private static ProCursorIndexSnapshot? GetLatestSnapshotForSource(
                ProCursorKnowledgeSource source,
                IReadOnlyList<ProCursorIndexSnapshot> snapshots)
            {
                var trackedBranchIds = source.TrackedBranches.Select(branch => branch.Id).ToHashSet();
                return snapshots
                    .Where(snapshot => snapshot.KnowledgeSourceId == source.Id && trackedBranchIds.Contains(snapshot.TrackedBranchId))
                    .OrderByDescending(snapshot => snapshot.CreatedAt)
                    .FirstOrDefault();
            }

            private static ProCursorIndexSnapshot? GetLatestSnapshotForBranch(
                Guid trackedBranchId,
                IReadOnlyList<ProCursorIndexSnapshot> snapshots)
            {
                return snapshots
                    .Where(snapshot => snapshot.TrackedBranchId == trackedBranchId)
                    .OrderByDescending(snapshot => snapshot.CreatedAt)
                    .FirstOrDefault();
            }

            private static ProCursorKnowledgeSourceDto MapSource(
                ProCursorKnowledgeSource source,
                ProCursorIndexSnapshot? snapshot)
            {
                var trackedBranch = snapshot is null
                    ? null
                    : source.TrackedBranches.FirstOrDefault(branch => branch.Id == snapshot.TrackedBranchId);

                var canonicalSourceRef = !string.IsNullOrWhiteSpace(source.CanonicalSourceProvider) &&
                                         !string.IsNullOrWhiteSpace(source.CanonicalSourceValue)
                    ? new CanonicalSourceReferenceDto(source.CanonicalSourceProvider, source.CanonicalSourceValue)
                    : new CanonicalSourceReferenceDto("azureDevOps", source.RepositoryId);

                return new ProCursorKnowledgeSourceDto(
                    source.Id,
                    source.ClientId,
                    source.DisplayName,
                    source.SourceKind,
                    source.ProviderScopePath,
                    source.ProviderProjectKey,
                    source.RepositoryId,
                    source.DefaultBranch,
                    source.RootPath,
                    source.IsEnabled,
                    source.SymbolMode,
                    snapshot is null
                        ? null
                        : new ProCursorSnapshotDto(
                            snapshot.Id,
                            snapshot.KnowledgeSourceId,
                            snapshot.TrackedBranchId,
                            trackedBranch?.BranchName ?? source.DefaultBranch,
                            snapshot.CommitSha,
                            snapshot.Status,
                            snapshot.SupportsSymbolQueries,
                            snapshot.FileCount,
                            snapshot.ChunkCount,
                            snapshot.SymbolCount,
                            snapshot.CreatedAt,
                            snapshot.CompletedAt,
                            snapshot.FailureReason,
                            GetSnapshotFreshnessStatus(trackedBranch, snapshot)),
                    source.TrackedBranches
                        .OrderBy(branch => branch.BranchName, StringComparer.OrdinalIgnoreCase)
                        .Select(branch => MapTrackedBranch(branch, snapshot is not null && snapshot.TrackedBranchId == branch.Id ? snapshot : null))
                        .ToList()
                        .AsReadOnly(),
                    source.OrganizationScopeId,
                    canonicalSourceRef,
                    string.IsNullOrWhiteSpace(source.SourceDisplayName) ? source.RepositoryId : source.SourceDisplayName);
            }

            private static ProCursorTrackedBranchDto MapTrackedBranch(
                ProCursorTrackedBranch trackedBranch,
                ProCursorIndexSnapshot? latestSnapshot)
            {
                return new ProCursorTrackedBranchDto(
                    trackedBranch.Id,
                    trackedBranch.BranchName,
                    trackedBranch.RefreshTriggerMode,
                    trackedBranch.MiniIndexEnabled,
                    trackedBranch.LastSeenCommitSha,
                    trackedBranch.LastIndexedCommitSha,
                    trackedBranch.IsEnabled,
                    GetBranchFreshnessStatus(trackedBranch, latestSnapshot));
            }

            private static string GetSnapshotFreshnessStatus(
                ProCursorTrackedBranch? trackedBranch,
                ProCursorIndexSnapshot? snapshot)
            {
                if (snapshot is null)
                {
                    return "missing";
                }

                if (string.Equals(snapshot.Status, "building", StringComparison.OrdinalIgnoreCase))
                {
                    return "building";
                }

                if (string.Equals(snapshot.Status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    return "failed";
                }

                if (trackedBranch is null)
                {
                    return string.Equals(snapshot.Status, "ready", StringComparison.OrdinalIgnoreCase)
                        ? "fresh"
                        : snapshot.Status;
                }

                if (!string.IsNullOrWhiteSpace(trackedBranch.LastSeenCommitSha) &&
                    !string.Equals(trackedBranch.LastSeenCommitSha, snapshot.CommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    return "stale";
                }

                if (!string.IsNullOrWhiteSpace(trackedBranch.LastIndexedCommitSha) &&
                    string.Equals(trackedBranch.LastIndexedCommitSha, snapshot.CommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    return "fresh";
                }

                return string.Equals(snapshot.Status, "ready", StringComparison.OrdinalIgnoreCase)
                    ? "fresh"
                    : snapshot.Status;
            }

            private static string GetBranchFreshnessStatus(
                ProCursorTrackedBranch trackedBranch,
                ProCursorIndexSnapshot? latestSnapshot)
            {
                if (latestSnapshot is not null &&
                    string.Equals(latestSnapshot.Status, "building", StringComparison.OrdinalIgnoreCase))
                {
                    return "building";
                }

                if (latestSnapshot is not null &&
                    string.Equals(latestSnapshot.Status, "failed", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(latestSnapshot.CommitSha, trackedBranch.LastSeenCommitSha, StringComparison.OrdinalIgnoreCase))
                {
                    return "failed";
                }

                if (string.IsNullOrWhiteSpace(trackedBranch.LastIndexedCommitSha))
                {
                    return "missing";
                }

                if (!string.IsNullOrWhiteSpace(trackedBranch.LastSeenCommitSha) &&
                    !string.Equals(
                        trackedBranch.LastSeenCommitSha,
                        trackedBranch.LastIndexedCommitSha,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return "stale";
                }

                return "fresh";
            }

            private static string? NormalizeOptional(string? value)
            {
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }

        private sealed class TestProviderAdminDiscoveryService(
            IProviderAdminDiscoveryService adoDiscoveryService,
            MeisterProPRDbContext dbContext) : IProviderAdminDiscoveryService
        {
            public ScmProvider Provider => ScmProvider.AzureDevOps;

            public Task<MeisterDev.ProPR.Application.Features.Crawling.Configuration.GuidedSourceSelection> ResolveGuidedSourceAsync(
                Guid clientId, Guid scopeId, string projectId, ProCursorSourceKind kind,
                CanonicalSourceReferenceDto? reference, CancellationToken ct = default, Guid? connectionId = null) =>
                MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Discovery.AdoGuidedDiscovery.ResolveSourceAsync(
                    this, clientId, scopeId, projectId, kind, reference, ct, connectionId);

            public async Task<ClientScmScopeDto?> GetScopeAsync(
                Guid clientId,
                Guid scopeId,
                CancellationToken ct = default, Guid? connectionId = null)
            {
                var scope = await dbContext.ClientScmScopes
                    .AsNoTracking()
                    .SingleOrDefaultAsync(
                        record => record.ClientId == clientId && record.Id == scopeId &&
                                  (!connectionId.HasValue || record.ConnectionId == connectionId.Value), ct);

                return scope is null
                    ? null
                    : new ClientScmScopeDto(
                        scope.Id,
                        scope.ClientId,
                        scope.ConnectionId,
                        scope.ScopeType,
                        scope.ExternalScopeId,
                        scope.ScopePath,
                        scope.DisplayName ?? string.Empty,
                        scope.VerificationStatus,
                        scope.IsEnabled,
                        scope.LastVerifiedAt,
                        scope.LastVerificationError,
                        scope.CreatedAt,
                        scope.UpdatedAt);
            }

            public Task<IReadOnlyList<ScmDiscoveryProjectOption>> ListProjectOptionsAsync(
                Guid clientId,
                Guid scopeId,
                CancellationToken ct = default, Guid? connectionId = null)
            {
                return adoDiscoveryService.ListProjectOptionsAsync(clientId, scopeId, ct, connectionId);
            }

            public Task<IReadOnlyList<ScmDiscoverySourceOption>> ListSourceOptionsAsync(
                Guid clientId,
                Guid scopeId,
                string projectId,
                ProCursorSourceKind sourceKind,
                CancellationToken ct = default, Guid? connectionId = null)
            {
                return adoDiscoveryService.ListSourceOptionsAsync(clientId, scopeId, projectId, sourceKind, ct, connectionId);
            }

            public Task<IReadOnlyList<ScmDiscoveryBranchOption>> ListBranchOptionsAsync(
                Guid clientId,
                Guid scopeId,
                string projectId,
                ProCursorSourceKind sourceKind,
                CanonicalSourceReferenceDto canonicalSourceRef,
                CancellationToken ct = default, Guid? connectionId = null)
            {
                return adoDiscoveryService.ListBranchOptionsAsync(
                    clientId,
                    scopeId,
                    projectId,
                    sourceKind,
                    canonicalSourceRef,
                    ct,
                    connectionId);
            }

            public Task<IReadOnlyList<ScmDiscoveryCrawlFilterOption>> ListCrawlFilterOptionsAsync(
                Guid clientId,
                Guid scopeId,
                string projectId,
                CancellationToken ct = default, Guid? connectionId = null)
            {
                return adoDiscoveryService.ListCrawlFilterOptionsAsync(clientId, scopeId, projectId, ct, connectionId);
            }

            public Task VerifyConnectionAsync(ConnectionDiscoveryContext context, CancellationToken ct = default)
            {
                return adoDiscoveryService.VerifyConnectionAsync(context, ct);
            }
        }
    }
}
