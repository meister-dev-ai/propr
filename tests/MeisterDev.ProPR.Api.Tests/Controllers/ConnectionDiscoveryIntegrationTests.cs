// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Configuration;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;


namespace MeisterDev.ProPR.Api.Tests.Controllers;

public sealed class ConnectionDiscoveryIntegrationTests(ConnectionDiscoveryIntegrationTests.ConnectionDiscoveryApiFactory factory)
    : IClassFixture<ConnectionDiscoveryIntegrationTests.ConnectionDiscoveryApiFactory>
{
    private readonly bool _capabilityDefaultsInitialized = InitializeCapabilityDefaults(factory);

    private static bool InitializeCapabilityDefaults(ConnectionDiscoveryApiFactory factory)
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, true);
        return true;
    }

    [Fact]
    public async Task GetProjects_ClientUserForAssignedClient_Returns200WithProjectOptions()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/projects?purpose=webhook&scopeKey={factory.OrganizationScopeId}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Single(body.EnumerateArray());
        var project = body[0];
        Assert.Equal(factory.OrganizationScopeId, project.GetProperty("scopeId").GetGuid());
        Assert.Equal("project-1", project.GetProperty("projectId").GetString());
        Assert.Equal("Project One", project.GetProperty("projectName").GetString());
    }

    [Fact]
    public async Task GetProjects_WithoutCredentials_Returns401()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/projects?purpose=webhook&scopeKey={factory.OrganizationScopeId}");

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetProjects_WithWebhookPurpose_AllowsDiscoveryWhenPremiumCapabilitiesAreUnavailable()
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, false, "Crawl configs requires a premium license.");

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/projects?scopeKey={factory.OrganizationScopeId}&purpose=webhook");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetProjects_WithCrawlPurpose_AndCapabilityUnavailable_Returns409PremiumUnavailable()
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, false, "Crawl configs requires a premium license.");

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/projects?scopeKey={factory.OrganizationScopeId}&purpose=crawl");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("premium_feature_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(PremiumCapabilityKey.CrawlConfigs, body.GetProperty("feature").GetString());
    }

    [Fact]
    public async Task GetSources_InvalidSourceKind_Returns400()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/sources?purpose=webhook&scopeKey={factory.OrganizationScopeId}&projectId=project-1&sourceKind=not-real");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetBranches_UserWithoutClientAccess_Returns403()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/branches?purpose=webhook&scopeKey={factory.OrganizationScopeId}&projectId=project-1&sourceKind=repository&canonicalSourceProvider=azureDevOps&canonicalSourceValue=repo-1");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateUnassignedUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetBranches_ClientUserForAssignedClient_Returns200WithBranchOptions()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/branches?purpose=webhook&scopeKey={factory.OrganizationScopeId}&projectId=project-1&sourceKind=repository&canonicalSourceProvider=azureDevOps&canonicalSourceValue=repo-1");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Single(body.EnumerateArray());
        var branch = body[0];
        Assert.Equal("main", branch.GetProperty("branchName").GetString());
        Assert.True(branch.GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task GetCrawlFilters_ClientUserForAssignedClient_Returns200WithFilterOptions()
    {
        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/filters?purpose=webhook&scopeKey={factory.OrganizationScopeId}&projectId=project-1");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Single(body.EnumerateArray());
        var crawlFilter = body[0];
        Assert.Equal("Repository One", crawlFilter.GetProperty("displayName").GetString());
        var canonicalSourceRef = crawlFilter.GetProperty("canonicalSourceRef");
        Assert.Equal("azureDevOps", canonicalSourceRef.GetProperty("provider").GetString());
        Assert.Equal("repo-1", canonicalSourceRef.GetProperty("value").GetString());
        Assert.Single(crawlFilter.GetProperty("branchSuggestions").EnumerateArray());
    }

    [Fact]
    public async Task GetProjects_MissingOrganizationScope_Returns404WithError()
    {
        var missingScopeId = Guid.NewGuid();
        factory.DiscoveryService.ListProjectOptionsAsync(factory.ClientId, missingScopeId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<ScmDiscoveryProjectOption>>(
                new KeyNotFoundException($"Organization scope {missingScopeId} was not found for client {factory.ClientId}.")));

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/projects?purpose=webhook&scopeKey={missingScopeId}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("The selected discovery resource is not available.", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetCrawlFilters_DisabledOrganizationScope_Returns400WithError()
    {
        var disabledScopeId = Guid.NewGuid();
        factory.DiscoveryService.ListSourceOptionsAsync(
                factory.ClientId,
                disabledScopeId,
                "project-1",
                ProCursorSourceKind.Repository,
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<ScmDiscoverySourceOption>>(
                new InvalidOperationException("The selected organization scope is disabled.")));

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/filters?purpose=webhook&scopeKey={disabledScopeId}&projectId=project-1");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(
            "The selected connection or discovery selection could not be used. Check its configuration and access.", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetCrawlFilters_WithWebhookPurpose_AllowsDiscoveryWhenCrawlConfigsCapabilityIsUnavailable()
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, false, "Crawl configs requires a premium license.");

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/filters?scopeKey={factory.OrganizationScopeId}&projectId=project-1&purpose=webhook");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetCrawlFilters_WithCrawlPurpose_AndCapabilityUnavailable_Returns409PremiumUnavailable()
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, false, "Crawl configs requires a premium license.");

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/filters?scopeKey={factory.OrganizationScopeId}&projectId=project-1&purpose=crawl");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("premium_feature_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(PremiumCapabilityKey.CrawlConfigs, body.GetProperty("feature").GetString());
    }

    [Fact]
    public async Task GetSources_Returns200WhenCrawlCapabilityIsUnavailable()
    {
        factory.SetCapabilityAvailability(PremiumCapabilityKey.CrawlConfigs, false, "Crawl configs requires a premium license.");

        var httpClient = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/admin/clients/{factory.ClientId}/connections/{factory.ConnectionId}/discovery/sources?purpose=webhook&scopeKey={factory.OrganizationScopeId}&projectId=project-1&sourceKind=repository");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateClientUserToken());

        var response = await httpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    public sealed class ConnectionDiscoveryApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-ado-discovery-jwt-secret-32ch";

        private readonly string _dbName = $"TestDb_AdoDiscovery_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        public Guid ClientId { get; } = Guid.NewGuid();
        public Guid ConnectionId { get; } = Guid.NewGuid();
        public Guid OrganizationScopeId { get; } = Guid.NewGuid();
        public Guid ClientUserId { get; } = Guid.NewGuid();
        public Guid UnassignedUserId { get; } = Guid.NewGuid();

        public IProviderAdminDiscoveryService DiscoveryService { get; } =
            MeisterDev.ProPR.TestSupport.AdoGuidedDiscoveryTestSupport.Create();

        public IScmProviderRegistry ProviderRegistry { get; } = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();

        public ILicensingCapabilityService LicensingCapabilityService { get; } =
            Substitute.For<ILicensingCapabilityService>();

        public void SetCapabilityAvailability(string capabilityKey, bool isAvailable, string? message = null)
        {
            this.LicensingCapabilityService.GetCapabilityAsync(capabilityKey, Arg.Any<CancellationToken>())
                .Returns(
                    Task.FromResult(
                        new CapabilitySnapshot(
                            capabilityKey,
                            capabilityKey,
                            true,
                            PremiumCapabilityOverrideState.Default,
                            isAvailable,
                            message)));
        }

        public string GenerateClientUserToken()
        {
            return this.GenerateToken(this.ClientUserId, AppUserRole.User);
        }

        public string GenerateUnassignedUserToken()
        {
            return this.GenerateToken(this.UnassignedUserId, AppUserRole.User);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var dbName = this._dbName;
            var dbRoot = this._dbRoot;
            var clientId = this.ClientId;
            var clientUserId = this.ClientUserId;
            var unassignedUserId = this.UnassignedUserId;
            var organizationScopeId = this.OrganizationScopeId;

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();

                services.AddSingleton<IJwtTokenService, JwtTokenService>();
                services.AddDbContext<MeisterProPRDbContext>(options =>
                    options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddDbContextFactory<MeisterProPRDbContext>(options =>
                    options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddScoped<IClientAdminService, ClientAdminService>();
                // The licensing module is not composed here, so client creation admits through a gate with no ceiling.
                services.AddScoped<IStockQuotaGate, UnlimitedStockQuotaGate>();
                services.AddScoped<IClientAdoOrganizationScopeRepository, ClientAdoOrganizationScopeRepository>();

                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());
                services.AddSingleton(Substitute.For<IClientRegistry>());

                var selectionService = Substitute.For<IReviewConfigurationSelectionService>();
                selectionService.GetConnectionContextAsync(clientId, this.ConnectionId, Arg.Any<CancellationToken>())
                    .Returns(new ConnectionDiscoveryContext(clientId, this.ConnectionId, new(ScmProvider.AzureDevOps, "https://dev.azure.com")));
                selectionService.GetProjectsAsync(Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call => this.DiscoveryService.ListProjectOptionsAsync(
                        clientId, Guid.Parse(call.ArgAt<string>(1)), call.ArgAt<CancellationToken>(2)));
                selectionService.GetSourcesAsync(
                        Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProCursorSourceKind>(),
                        Arg.Any<CancellationToken>())
                    .Returns(async call => (IReadOnlyList<ConnectionDiscoverySource>)(await this.DiscoveryService.ListSourceOptionsAsync(
                            clientId, Guid.Parse(call.ArgAt<string>(1)), call.ArgAt<string>(2), call.ArgAt<ProCursorSourceKind>(3),
                            call.ArgAt<CancellationToken>(4)))
                        .Select(source => new ConnectionDiscoverySource(
                            Guid.Parse(call.ArgAt<string>(1)), "https://dev.azure.com/test", call.ArgAt<string>(2), source.CanonicalSourceRef.Value,
                            call.ArgAt<ProCursorSourceKind>(3), source.CanonicalSourceRef, source.DisplayName, source.DefaultBranch)).ToList());
                selectionService.GetBranchesAsync(
                        Arg.Any<ConnectionDiscoveryContext>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProCursorSourceKind>(),
                        Arg.Any<CanonicalSourceReferenceDto>(), Arg.Any<CancellationToken>())
                    .Returns(call => this.DiscoveryService.ListBranchOptionsAsync(
                        clientId, Guid.Parse(call.ArgAt<string>(1)), call.ArgAt<string>(2), call.ArgAt<ProCursorSourceKind>(3),
                        call.ArgAt<CanonicalSourceReferenceDto>(4), call.ArgAt<CancellationToken>(5)));
                services.RemoveAll<IReviewConfigurationSelectionService>();
                services.AddSingleton(selectionService);

                var discoveryService = this.DiscoveryService;
                discoveryService.Provider.Returns(ScmProvider.AzureDevOps);
                discoveryService.ListProjectOptionsAsync(clientId, organizationScopeId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<IReadOnlyList<ScmDiscoveryProjectOption>>(
                        [
                            new ScmDiscoveryProjectOption(organizationScopeId, "project-1", "Project One"),
                        ]));
                discoveryService.ListSourceOptionsAsync(
                        clientId,
                        organizationScopeId,
                        "project-1",
                        ProCursorSourceKind.Repository,
                        Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<IReadOnlyList<ScmDiscoverySourceOption>>(
                        [
                            new ScmDiscoverySourceOption(
                                "Repository",
                                new CanonicalSourceReferenceDto("azureDevOps", "repo-1"),
                                "Repository One",
                                "main"),
                        ]));
                discoveryService.ListBranchOptionsAsync(
                        clientId,
                        organizationScopeId,
                        "project-1",
                        ProCursorSourceKind.Repository,
                        Arg.Is<CanonicalSourceReferenceDto>(dto =>
                            dto.Provider == "azureDevOps" && dto.Value == "repo-1"),
                        Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<IReadOnlyList<ScmDiscoveryBranchOption>>(
                        [
                            new ScmDiscoveryBranchOption("main", true),
                        ]));
                discoveryService.ListCrawlFilterOptionsAsync(
                        clientId,
                        organizationScopeId,
                        "project-1",
                        Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult<IReadOnlyList<ScmDiscoveryCrawlFilterOption>>(
                        [
                            new ScmDiscoveryCrawlFilterOption(
                                new CanonicalSourceReferenceDto("azureDevOps", "repo-1"),
                                "Repository One",
                                [new ScmDiscoveryBranchOption("main", true)]),
                        ]));
                this.ProviderRegistry.GetProviderAdminDiscoveryService(ScmProvider.AzureDevOps)
                    .Returns(discoveryService);
                services.AddSingleton(discoveryService);
                services.AddSingleton(this.ProviderRegistry);
                services.AddSingleton(this.LicensingCapabilityService);

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                userRepo.GetUserClientRolesAsync(clientUserId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult(
                            new Dictionary<Guid, ClientRole>
                            {
                                { clientId, ClientRole.ClientUser },
                            }));
                userRepo.GetUserClientRolesAsync(unassignedUserId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                userRepo.GetUserClientRolesAsync(
                        Arg.Is<Guid>(id => id != clientUserId && id != unassignedUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                services.AddSingleton(userRepo);

                var crawlRepo = Substitute.For<ICrawlConfigurationRepository>();
                crawlRepo.GetAllActiveAsync(Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<CrawlConfigurationDto>>([]));
                services.AddSingleton(crawlRepo);

                services.AddSingleton(Substitute.For<IJobRepository>());
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = this.ClientId,
                    DisplayName = "Discovery Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            db.SaveChanges();

            return host;
        }

        private string GenerateToken(Guid userId, AppUserRole role)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var token = new JwtSecurityToken(
                "meisterpropr",
                "meisterpropr",
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("global_role", role.ToString()),
                ],
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
