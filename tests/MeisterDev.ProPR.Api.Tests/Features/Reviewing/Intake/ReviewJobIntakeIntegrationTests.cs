// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.Reviewing.Intake;

public sealed class ReviewJobIntakeIntegrationTests(ReviewJobIntakeIntegrationTests.IntakeApiFactory factory)
    : IClassFixture<ReviewJobIntakeIntegrationTests.IntakeApiFactory>
{
    [Fact]
    public async Task SubmitReview_ValidRequest_ReturnsAcceptedAndPersistsPendingJob()
    {
        await factory.ClearJobsAsync();
        var client = factory.CreateClient();

        using var request = factory.CreateSubmitRequest();
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var jobId = body.GetProperty("jobId").GetGuid();

        var persisted = await factory.GetJobAsync(jobId);
        Assert.NotNull(persisted);
        Assert.Equal(JobStatus.Pending, persisted!.Status);
        Assert.Equal("feature/add-x", persisted.PrSourceBranch);
        Assert.Equal("main", persisted.PrTargetBranch);
    }

    // An installation with no license may run one review at a time, and that ceiling is applied where a job
    // is claimed rather than at submission, so a second submission is accepted and queued while the first
    // job is still waiting. The removed refusal answered 409 as soon as any job was active.
    [Fact]
    public async Task SubmitReview_SecondPullRequestWithoutALicense_IsAcceptedAndQueuedAsWell()
    {
        await factory.ClearJobsAsync();
        var client = factory.CreateClient();

        // This host activates no license, so the installation is held to one concurrent review. The premise
        // is asserted here, because on a host that reported the capability as available the two submissions
        // below would prove nothing about the ceiling.
        Assert.False(await factory.IsParallelReviewExecutionEnabledAsync());

        using var first = factory.CreateSubmitRequest();
        var firstResponse = await client.SendAsync(first);
        using var second = factory.CreateSubmitRequest(pullRequestNumber: 43);
        var secondResponse = await client.SendAsync(second);

        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, secondResponse.StatusCode);

        var queued = await factory.GetPendingJobsAsync();
        Assert.Equal([42, 43], queued.Select(job => job.PullRequestId).Order().ToArray());
    }

    [Fact]
    public async Task GetReview_CompletedJob_ReturnsResultPayload()
    {
        await factory.ClearJobsAsync();
        var client = factory.CreateClient();
        var jobId = await factory.InsertCompletedJobAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{jobId}/status");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateUserToken(factory.ClientAdministratorUserId));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("completed", body.GetProperty("status").GetString());
        Assert.Equal("done", body.GetProperty("result").GetProperty("summary").GetString());
    }

    [Fact]
    public async Task SubmitReview_LegacyAzureDevOpsRequestShape_ReturnsBadRequest()
    {
        await factory.ClearJobsAsync();
        var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/clients/{factory.ClientId}/reviewing/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.GenerateUserToken(factory.ClientAdministratorUserId));
        request.Content = JsonContent.Create(
            new
            {
                provider = "azureDevOps",
                hostBaseUrl = "https://dev.azure.com/myorg",
                organizationUrl = "https://dev.azure.com/myorg",
                projectId = "my-project",
                repositoryId = "my-repo",
                pullRequestId = 42,
                iterationId = 1,
            });

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public sealed class IntakeApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-review-intake-jwt-secret-32!!";
        private readonly string _dbName = $"TestDb_ReviewIntake_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        public Guid ClientId { get; } = Guid.NewGuid();
        public Guid ClientAdministratorUserId { get; } = Guid.NewGuid();

        public HttpRequestMessage CreateSubmitRequest(int pullRequestNumber = 42)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/clients/{this.ClientId}/reviewing/jobs");
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                this.GenerateUserToken(this.ClientAdministratorUserId));
            request.Content = JsonContent.Create(
                new
                {
                    provider = "azureDevOps",
                    hostBaseUrl = "https://dev.azure.com/myorg",
                    repository = new
                    {
                        externalRepositoryId = "my-repo",
                        ownerOrNamespace = "my-project",
                        projectPath = "my-project",
                    },
                    codeReview = new
                    {
                        platform = "pullRequest",
                        externalReviewId = pullRequestNumber.ToString(CultureInfo.InvariantCulture),
                        number = pullRequestNumber,
                    },
                    reviewRevision = new
                    {
                        headSha = "head-sha",
                        baseSha = "base-sha",
                        startSha = "base-sha",
                        providerRevisionId = "1",
                        patchIdentity = "base-sha...head-sha",
                    },
                });
            return request;
        }

        public async Task ClearJobsAsync()
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.ReviewJobs.RemoveRange(db.ReviewJobs);
            await db.SaveChangesAsync();
        }

        public async Task<bool> IsParallelReviewExecutionEnabledAsync()
        {
            using var scope = this.Services.CreateScope();
            var licensing = scope.ServiceProvider.GetRequiredService<ILicensingCapabilityService>();
            return await licensing.IsEnabledAsync(PremiumCapabilityKey.ParallelReviewExecution);
        }

        public async Task<IReadOnlyList<ReviewJob>> GetPendingJobsAsync()
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            return await db.ReviewJobs
                .AsNoTracking()
                .Where(job => job.Status == JobStatus.Pending)
                .ToListAsync();
        }

        public async Task<ReviewJob?> GetJobAsync(Guid jobId)
        {
            using var scope = this.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            return await repository.GetByIdWithFileResultsAsync(jobId);
        }

        public async Task<Guid> InsertCompletedJobAsync()
        {
            using var scope = this.Services.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var job = new ReviewJob(
                Guid.NewGuid(),
                this.ClientId,
                "https://dev.azure.com/myorg",
                "my-project",
                "my-repo",
                77,
                1);
            await repository.AddAsync(job);
            await repository.SetResultAsync(job.Id, new ReviewResult("done", []));
            return job.Id;
        }

        public string GenerateUserToken(Guid userId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("global_role", AppUserRole.User.ToString()),
                ]),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                Issuer = "meisterpropr",
                Audience = "meisterpropr",
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var dbName = this._dbName;
            var dbRoot = this._dbRoot;
            var clientId = this.ClientId;
            var adminUserId = this.ClientAdministratorUserId;

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IJwtTokenService, JwtTokenService>();
                services.AddDbContext<MeisterProPRDbContext>(options => options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddDbContextFactory<MeisterProPRDbContext>(options =>
                    options.UseInMemoryDatabase(dbName, dbRoot));
                services.AddScoped<IJobRepository, JobRepository>();

                var prFetcher = Substitute.For<IPullRequestFetcher>();
                prFetcher.FetchAsync(
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<int>(),
                        Arg.Any<int>(),
                        Arg.Any<int?>(),
                        Arg.Any<Guid?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(
                        new PullRequest(
                            "https://dev.azure.com/myorg",
                            "my-project",
                            "my-repo",
                            "my-repo",
                            42,
                            1,
                            "Add feature X",
                            null,
                            "refs/heads/feature/add-x",
                            "refs/heads/main",
                            []));
                ReplaceService(services, prFetcher);
                ReplaceService(services, Substitute.For<IAdoCommentPoster>());
                ReplaceService(services, Substitute.For<IAssignedReviewDiscoveryService>());
                services.AddSingleton(Substitute.For<IClientRegistry>());

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                userRepo.GetUserClientRolesAsync(adminUserId, Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole> { [clientId] = ClientRole.ClientAdministrator }));
                userRepo.GetUserClientRolesAsync(
                        Arg.Is<Guid>(value => value != adminUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                services.AddSingleton(userRepo);

                var crawlRepo = Substitute.For<ICrawlConfigurationRepository>();
                crawlRepo.GetAllActiveAsync(Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<CrawlConfigurationDto>>([]));
                services.AddSingleton(crawlRepo);

                // Review intake also accepts pull-request coordinates. Matching them reads webhook coverage
                // beside crawl coverage, asks the provider registry for a repository identity no
                // configuration recorded, and submits through the shared synchronization path, which reaches
                // the provider through the client's connections.
                // The licensing module registers nothing without a database connection string, and this host
                // runs on the in-memory provider, so the capability service is composed here instead.
                // Parallel review execution answers as unavailable, which is the answer an installation with
                // no license gets. Every other key answers as available, so the stand-in changes nothing
                // outside the capability under test.
                var licensing = Substitute.For<ILicensingCapabilityService>();
                licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(new ValueTask<bool>(true));
                licensing.IsEnabledAsync(PremiumCapabilityKey.ParallelReviewExecution, Arg.Any<CancellationToken>())
                    .Returns(new ValueTask<bool>(false));
                licensing.GetCapabilityAsync(PremiumCapabilityKey.ParallelReviewExecution, Arg.Any<CancellationToken>())
                    .Returns(
                        new CapabilitySnapshot(
                            PremiumCapabilityKey.ParallelReviewExecution,
                            "Parallel review execution",
                            true,
                            PremiumCapabilityOverrideState.Default,
                            false,
                            "A commercial license is required to run more than one active PR review at a time, including in self-hosted deployments."));
                services.AddSingleton(licensing);

                services.AddSingleton(Substitute.For<IWebhookConfigurationRepository>());
                var providerRegistry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
                providerRegistry.IsRegistered(Arg.Any<ScmProvider>()).Returns(false);
                services.AddSingleton(providerRegistry);
                services.AddSingleton(Substitute.For<IClientScmConnectionRepository>());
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
                    DisplayName = "Review Intake Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            db.SaveChanges();

            return host;
        }

        private static void ReplaceService<T>(IServiceCollection services, T implementation)
            where T : class
        {
            var descriptor = services.FirstOrDefault(candidate => candidate.ServiceType == typeof(T));
            if (descriptor is not null)
            {
                services.Remove(descriptor);
            }

            services.AddSingleton(implementation);
        }
    }
}
