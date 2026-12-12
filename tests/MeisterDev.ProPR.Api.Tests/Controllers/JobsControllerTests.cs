// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Controllers;

/// <summary>Integration tests for <see cref="MeisterDev.ProPR.Api.Controllers.JobsController" />.</summary>
public sealed class JobsControllerTests(JobsControllerTests.JobsApiFactory factory)
    : IClassFixture<JobsControllerTests.JobsApiFactory>
{
    [Fact]
    public async Task GetJobs_DefaultPagination_Returns200WithTotalAndItems()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs?limit=10&offset=0");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.TryGetProperty("total", out _));
        Assert.True(body.RootElement.TryGetProperty("items", out _));
    }


    [Fact]
    public async Task GetJobs_ResponseItems_DoNotExposeRawClientKey()
    {
        // S1 fix: ensure the raw client key string is never in the response
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("clientKey", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test-key-123", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetJobs_StatusFilter_ReturnsOnlyMatchingJobs()
    {
        var repo = factory.Services.GetRequiredService<IJobRepository>();
        var completedJob = new ReviewJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "https://dev.azure.com/org",
            "proj",
            "repo",
            500,
            1);
        await repo.AddAsync(completedJob);
        await repo.TryTransitionAsync(completedJob.Id, JobStatus.Pending, JobStatus.Processing);
        await repo.SetResultAsync(completedJob.Id, new ReviewResult("done", []));

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs?status=Completed");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("items");
        Assert.True(items.GetArrayLength() >= 1);
        foreach (var item in items.EnumerateArray())
        {
            Assert.Equal("completed", item.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task GetJobs_ProjectsExpectedFieldsAcrossStates()
    {
        // Scope the listing to one client so unrelated seeded jobs from other tests do not interfere.
        var clientId = Guid.NewGuid();
        var repo = factory.Services.GetRequiredService<IJobRepository>();

        var completed = new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 6001, 1);
        await repo.AddAsync(completed);
        await repo.TryTransitionAsync(completed.Id, JobStatus.Pending, JobStatus.Processing);
        await repo.SetResultAsync(completed.Id, new ReviewResult("api summary", []));

        var processing = new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 6002, 1);
        await repo.AddAsync(processing);
        await repo.TryTransitionAsync(processing.Id, JobStatus.Pending, JobStatus.Processing);

        var failed = new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 6003, 1);
        await repo.AddAsync(failed);
        await repo.SetFailedAsync(failed.Id, "api error");

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs?clientId={clientId}&limit=1000");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("items").EnumerateArray().ToList();

        // The list reports only that a summary exists. The text itself is the largest field on a job and
        // is not rendered here, so it is fetched from the job detail endpoint when a reader opens a row.
        var completedItem = items.Single(i => i.GetProperty("id").GetString() == completed.Id.ToString());
        Assert.True(completedItem.GetProperty("hasResultSummary").GetBoolean());
        Assert.False(completedItem.TryGetProperty("resultSummary", out _));
        Assert.Equal(0L, completedItem.GetProperty("totalInputTokens").GetInt64());
        Assert.Equal(0L, completedItem.GetProperty("totalOutputTokens").GetInt64());

        var processingItem = items.Single(i => i.GetProperty("id").GetString() == processing.Id.ToString());
        Assert.False(processingItem.GetProperty("hasResultSummary").GetBoolean());

        var failedItem = items.Single(i => i.GetProperty("id").GetString() == failed.Id.ToString());
        Assert.False(failedItem.GetProperty("hasResultSummary").GetBoolean());
        Assert.Equal("api error", failedItem.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task GetPullRequestHistory_PagesOverPullRequestsAndCarriesTheirRuns()
    {
        var clientId = Guid.NewGuid();
        var repo = factory.Services.GetRequiredService<IJobRepository>();

        // Two runs against one pull request, one against another: paging over pull requests must return
        // two groups, not three rows.
        foreach (var (pr, iteration) in new[] { (7100, 1), (7100, 2), (7101, 1) })
        {
            await repo.AddAsync(new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", pr, iteration));
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/reviewing/jobs/pull-requests?clientId={clientId}&limit=10");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, body.RootElement.GetProperty("total").GetInt32());

        var items = body.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);

        var twiceReviewed = items.Single(i => i.GetProperty("pullRequestId").GetInt32() == 7100);
        Assert.Equal(2, twiceReviewed.GetProperty("jobs").GetArrayLength());
        Assert.Equal("repo", twiceReviewed.GetProperty("repositoryId").GetString());
    }

    [Theory]
    [InlineData(
        ScmProvider.Forgejo, "http://localhost:8091", "local_admin", "1", "http://localhost:8091", "local_admin/propr", null,
        "http://localhost:8091/local_admin/propr/pulls/3")]
    [InlineData(
        ScmProvider.Forgejo, "http://localhost:8091/benchmark", "benchmark", "benchmark/vega", "http://localhost:8091", "benchmark/vega", null,
        "http://localhost:8091/benchmark/vega/pulls/3")]
    [InlineData(
        ScmProvider.GitHub, "https://github.com/acme", "acme", "123456", "https://github.com", "acme/widgets", null,
        "https://github.com/acme/widgets/pull/3")]
    [InlineData(
        ScmProvider.GitLab, "https://gitlab.example.com", "group", "42", "https://gitlab.example.com", "group/subgroup/app", null,
        "https://gitlab.example.com/group/subgroup/app/-/merge_requests/3")]
    [InlineData(
        ScmProvider.AzureDevOps, "https://dev.azure.com/acme", "Team Project", "8e41131e-1e11-4bbd-bbba-2a887c22cbba", "https://dev.azure.com",
        "Team Project", "payments-api", "https://dev.azure.com/acme/Team%20Project/_git/payments-api/pullrequest/3")]
    [InlineData(
        ScmProvider.AzureDevOps, "https://dev.azure.com/acme", "Team Project", "8e41131e-1e11-4bbd-bbba-2a887c22cbba", "https://dev.azure.com",
        "Team Project", null, null)]
    public async Task GetPullRequestHistory_LinksEachPullRequestToItsProviderPage(
        ScmProvider provider,
        string organizationUrl,
        string projectId,
        string repositoryId,
        string hostBaseUrl,
        string projectPath,
        string? repositoryName,
        string? expectedUrl)
    {
        var clientId = Guid.NewGuid();
        var repo = factory.Services.GetRequiredService<IJobRepository>();
        var platform = provider == ScmProvider.GitLab ? CodeReviewPlatformKind.MergeRequest : CodeReviewPlatformKind.PullRequest;
        var job = new ReviewJob(
            new CodeReviewSourceContext(provider, hostBaseUrl, projectId, projectPath, platform, "3"),
            Guid.NewGuid(),
            clientId,
            organizationUrl,
            projectId,
            repositoryId,
            3,
            1);
        job.SetPrContext("Update", repositoryName, "feature", "main");
        await repo.AddAsync(job);

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/pull-requests?clientId={clientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray().ToList());
        var url = item.TryGetProperty("pullRequestUrl", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;
        Assert.Equal(expectedUrl, url);
    }

    [Fact]
    public async Task GetPullRequestHistory_ReachesPastTheOldFiveHundredJobCeiling()
    {
        // The previous surface fetched a fixed five hundred jobs and grouped them in the browser, so history
        // beyond that was unreachable. Paging over pull requests has no such bound.
        var clientId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MeisterProPRDbContext>>();
        await using var dbContext = await dbContextFactory.CreateDbContextAsync();

        var jobs = new List<ReviewJob>(600);
        for (var i = 0; i < 600; i++)
        {
            jobs.Add(new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 20_000 + i, 1));
        }

        await dbContext.ReviewJobs.AddRangeAsync(jobs);
        await dbContext.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/reviewing/jobs/pull-requests?clientId={clientId}&limit=10&offset=550");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(600, body.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(10, body.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task GetJobDetail_CarriesTheResultSummaryTheListOmits()
    {
        var repo = factory.Services.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "https://dev.azure.com/org",
            "proj",
            "repo",
            6100,
            1);
        await repo.AddAsync(job);
        await repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await repo.SetResultAsync(job.Id, new ReviewResult("the full summary text", []));

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("the full summary text", body.RootElement.GetProperty("resultSummary").GetString());
    }


    /// <summary>
    ///     Verifies GET /reviewing/jobs?limit=100 responds in under 2 seconds even with 10,000 seeded jobs.
    ///     The test bulk-seeds through the EF Core in-memory provider so the timing covers the read path,
    ///     not 10,000 individual repository writes.
    /// </summary>
    [Fact]
    public async Task GetJobs_With10kJobs_RespondsUnder2Seconds()
    {
        using var scope = factory.Services.CreateScope();
        var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MeisterProPRDbContext>>();
        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        var jobs = new List<ReviewJob>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            jobs.Add(
                new ReviewJob(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "https://dev.azure.com/org",
                    "proj",
                    "repo",
                    i + 1,
                    1));
        }

        await dbContext.ReviewJobs.AddRangeAsync(jobs);
        await dbContext.SaveChangesAsync();

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs?limit=100&offset=0");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var sw = Stopwatch.StartNew();
        var response = await client.SendAsync(request);
        sw.Stop();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(2),
            $"GET /reviewing/jobs?limit=100 took {sw.Elapsed.TotalMilliseconds:F0}ms — expected < 2000ms");
    }

    [Fact]
    public async Task GetJobs_WithoutAdminKey_Returns401()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }


    [Fact]
    public async Task GetJobs_WithValidAdminKey_Returns200()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetJobs_WithWrongAdminKey_Returns401()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs");
        request.Headers.Add("X-Admin-Key", "wrong-key-here");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetJobProtocol_WithoutAdminKey_Returns401()
    {
        var client = factory.CreateClient();
        var jobId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{jobId}/protocol");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetJobProtocol_ForNonExistentJob_Returns404()
    {
        var client = factory.CreateClient();
        var jobId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{jobId}/protocol");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetJobProtocol_ForJobWithoutProtocol_Returns404()
    {
        // Seed a job without a protocol
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 999, 1);
        await jobRepo.AddAsync(job);

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}/protocol");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetJobProtocol_ForJobWithProtocol_Returns200WithProtocolData()
    {
        // Seed a job with a protocol (using the in-memory repo's direct access)
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 888, 1);
        var protocol = new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            AttemptNumber = 1,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
            TotalInputTokens = 1500L,
            TotalOutputTokens = 750L,
            IterationCount = 2,
            ToolCallCount = 3,
            FinalConfidence = 90,
        };
        job.Protocols.Add(protocol);
        await jobRepo.AddAsync(job);

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}/protocol");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateAdminToken());

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var firstProtocol = body.RootElement.EnumerateArray().First();
        Assert.Equal(protocol.Id.ToString(), firstProtocol.GetProperty("id").GetString());
        Assert.Equal(job.Id.ToString(), firstProtocol.GetProperty("jobId").GetString());
        Assert.Equal(1500L, firstProtocol.GetProperty("totalInputTokens").GetInt64());
        Assert.Equal(750L, firstProtocol.GetProperty("totalOutputTokens").GetInt64());
        Assert.Equal("Completed", firstProtocol.GetProperty("outcome").GetString());
    }

    public sealed class JobsApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-jobs-api-jwt-secret-32chars!";
        private readonly string _dbName = $"TestDb_Jobs_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        public string GenerateAdminToken()
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", Guid.NewGuid().ToString()),
                    new Claim("global_role", "Admin"),
                ]),
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                Issuer = "meisterpropr",
                Audience = "meisterpropr",
            };
            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        public string GenerateUserToken()
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", Guid.NewGuid().ToString()),
                    new Claim("global_role", "User"),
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
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var dbName = this._dbName;
            var dbRoot = this._dbRoot;
            builder.ConfigureServices(services =>
            {
                // The tests read content as a platform administrator from a host that stores no tenants.
                services.AddInstallationContentAccess();

                services.AddSingleton<IJwtTokenService, JwtTokenService>();

                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());

                // InMemory EF Core DB + IJobRepository (replaces deleted InMemoryJobRepository)
                services.AddDbContextFactory<MeisterProPRDbContext>(opts =>
                    opts.UseInMemoryDatabase(dbName, dbRoot));
                services.AddScoped<IJobRepository, JobRepository>();

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                userRepo.GetUserClientRolesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                services.AddSingleton(userRepo);
                services.AddSingleton(Substitute.For<IClientRegistry>());
                services.AddSingleton(Substitute.For<IThreadMemoryRepository>());
            });
        }
    }
}

/// <summary>
///     T021 [US2]: ClientUser can access review jobs for their assigned client.
///     Ensures non-admin JWT users with a ClientUser role get 200 on GET /reviewing/jobs.
/// </summary>
public sealed class JobsJwtTests(JobsJwtTests.JobsJwtApiFactory factory)
    : IClassFixture<JobsJwtTests.JobsJwtApiFactory>
{
    /// <summary>
    ///     T021 [US2]: A ClientUser should be able to access review jobs (200).
    ///     Verifies that JWT-authenticated non-admin users are not blocked from listing jobs.
    /// </summary>
    [Fact]
    public async Task ClientUser_CanAccess_ReviewJobs_ForAssignedClient_Returns200()
    {
        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/reviewing/jobs?clientId={factory.AssignedClientId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ClientUser_CanAccess_JobDetail_ForAssignedClient_Returns200()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            factory.AssignedClientId,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            123,
            1);
        await jobRepo.AddAsync(job);

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task JobDetail_IncludesSnapshottedAiSettings()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            factory.AssignedClientId,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            1234,
            1);
        job.SetAiConfig(Guid.NewGuid(), "gpt-4.1", 0.35f);
        await jobRepo.AddAsync(job);

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("gpt-4.1", body.RootElement.GetProperty("aiModel").GetString());
        Assert.Equal(0.35m, body.RootElement.GetProperty("reviewTemperature").GetDecimal());
    }

    [Fact]
    public async Task ClientUser_CanAccess_JobResult_ForAssignedClient_Returns200()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            factory.AssignedClientId,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            124,
            1);
        await jobRepo.AddAsync(job);
        await jobRepo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await jobRepo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}/result");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task JobResult_ReturnsTheClassificationAndRootCauseGroupOfEachCommentAndTheHeldBackFindings()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), factory.AssignedClientId, "https://dev.azure.com/org", "proj", "repo", 1241, 1);
        await jobRepo.AddAsync(job);
        await jobRepo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        var customTag = new FindingCustomTypeAssignment(Guid.NewGuid(), "team-convention", "Team convention");
        var grouped = new ReviewComment("src/Helper.cs", 12, CommentSeverity.Error, "The helper drops the last element.")
        {
            OriginPassKind = "Baseline",
            ScopeRelation = ReviewCommentScopeRelation.OnChangedLine,
            FindingClassification = new FindingTypeClassification(
                [FindingTypeTaxonomy.LogicError],
                [customTag],
                CodeInsightFindingLevel.Member,
                CodeInsightFindingQualifier.Incorrect,
                0.75,
                FindingTypeTaxonomy.Version,
                FindingTypeClassification.ReviewSource),
            RelatedLocations = [new ReviewCommentLocation("src/Caller.cs", 40), new ReviewCommentLocation("src/Other.cs", null)],
            RootCauseGroupSize = 3,
        };
        var heldBack = new ReviewComment("src/Caller.cs", 41, CommentSeverity.Warning, "The caller may pass an empty list.");
        await jobRepo.SetResultAsync(
            job.Id,
            new ReviewResult("summary", [grouped]) { WithheldFindings = [new WithheldReviewFinding(heldBack, "not_confirmed")] });

        using var body = await this.GetJobResultAsync(job.Id);

        var comment = Assert.Single(body.RootElement.GetProperty("result").GetProperty("comments").EnumerateArray());
        Assert.Equal("error", comment.GetProperty("severity").GetString());
        Assert.Equal("Baseline", comment.GetProperty("originPassKind").GetString());
        Assert.Equal("onChangedLine", comment.GetProperty("changedLineRelation").GetString());
        var classification = comment.GetProperty("findingClassification");
        Assert.Equal([FindingTypeTaxonomy.LogicError], classification.GetProperty("coreSlugs").EnumerateArray().Select(slug => slug.GetString()));
        var tag = Assert.Single(classification.GetProperty("customTags").EnumerateArray());
        Assert.Equal(customTag.Id, tag.GetProperty("id").GetGuid());
        Assert.Equal("team-convention", tag.GetProperty("slug").GetString());
        Assert.Equal("member", classification.GetProperty("level").GetString());
        Assert.Equal("incorrect", classification.GetProperty("qualifier").GetString());
        Assert.Equal(0.75, classification.GetProperty("confidence").GetDouble());
        var locations = comment.GetProperty("relatedLocations").EnumerateArray().ToList();
        Assert.Equal(2, locations.Count);
        Assert.Equal("src/Caller.cs", locations[0].GetProperty("filePath").GetString());
        Assert.Equal(40, locations[0].GetProperty("lineNumber").GetInt32());
        Assert.Equal(JsonValueKind.Null, locations[1].GetProperty("lineNumber").ValueKind);
        Assert.Equal(3, comment.GetProperty("rootCauseGroupSize").GetInt32());

        var withheld = Assert.Single(body.RootElement.GetProperty("withheldFindings").EnumerateArray());
        Assert.Equal("not_confirmed", withheld.GetProperty("reasonCode").GetString());
        var withheldComment = withheld.GetProperty("comment");
        Assert.Equal("src/Caller.cs", withheldComment.GetProperty("filePath").GetString());
        Assert.Equal(41, withheldComment.GetProperty("lineNumber").GetInt32());
        Assert.Equal("warning", withheldComment.GetProperty("severity").GetString());
        Assert.Equal("The caller may pass an empty list.", withheldComment.GetProperty("message").GetString());
    }

    [Fact]
    public async Task JobResult_WithoutHeldBackFindingsOrGroups_ReturnsAnEmptyListAndNoGroupFields()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), factory.AssignedClientId, "https://dev.azure.com/org", "proj", "repo", 1242, 1);
        await jobRepo.AddAsync(job);
        await jobRepo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await jobRepo.SetResultAsync(
            job.Id,
            new ReviewResult("summary", [new ReviewComment("src/A.cs", 3, CommentSeverity.Suggestion, "A single finding.")]));

        using var body = await this.GetJobResultAsync(job.Id);

        Assert.Empty(body.RootElement.GetProperty("withheldFindings").EnumerateArray());
        var comment = Assert.Single(body.RootElement.GetProperty("result").GetProperty("comments").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, comment.GetProperty("findingClassification").ValueKind);
        Assert.Equal(JsonValueKind.Null, comment.GetProperty("relatedLocations").ValueKind);
        Assert.Equal(JsonValueKind.Null, comment.GetProperty("rootCauseGroupSize").ValueKind);
    }

    private async Task<JsonDocument> GetJobResultAsync(Guid jobId)
    {
        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/jobs/{jobId}/result");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ClientUser_CanAccess_JobProtocol_ForAssignedClient_Returns200()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            factory.AssignedClientId,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            125,
            1);
        job.Protocols.Add(
            new ReviewJobProtocol
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                AttemptNumber = 1,
                Label = "src/Foo.cs",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CompletedAt = DateTimeOffset.UtcNow,
                Outcome = "Completed",
            });
        await jobRepo.AddAsync(job);

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}/protocol");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ClientUser_CanAccess_PrView_ForAssignedClient_Returns200()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(
            Guid.NewGuid(),
            factory.AssignedClientId,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            126,
            1);
        await jobRepo.AddAsync(job);

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/clients/{factory.AssignedClientId}/reviewing/pr-view?providerScopePath=https://dev.azure.com/org&providerProjectKey=proj&repositoryId=repo&pullRequestId=126");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ClientUser_CannotAccess_JobProtocol_ForUnassignedClient_Returns403()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 127, 1);
        job.Protocols.Add(
            new ReviewJobProtocol
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                AttemptNumber = 1,
                Label = "src/Bar.cs",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CompletedAt = DateTimeOffset.UtcNow,
                Outcome = "Completed",
            });
        await jobRepo.AddAsync(job);

        var token = factory.GenerateClientUserToken(factory.TestUserId, factory.AssignedClientId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/reviewing/jobs/{job.Id}/protocol");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    public sealed class JobsJwtApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-jwt-secret-jobs-tests-xyz789!";
        private readonly string _dbName = $"TestDb_JobsJwt_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        /// <summary>The test user's ID.</summary>
        public Guid TestUserId { get; } = Guid.NewGuid();

        /// <summary>Client the test user is assigned to (ClientUser role).</summary>
        public Guid AssignedClientId { get; } = Guid.NewGuid();

        /// <summary>Generates a JWT for a non-admin user.</summary>
        public string GenerateClientUserToken(Guid userId, Guid assignedClientId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("global_role", "User"),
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
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var assignedClientId = this.AssignedClientId;
            var testUserId = this.TestUserId;

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IJwtTokenService, JwtTokenService>();

                var dbName = this._dbName;
                var dbRoot = this._dbRoot;
                services.AddDbContextFactory<MeisterProPRDbContext>(opts =>
                    opts.UseInMemoryDatabase(dbName, dbRoot));
                services.AddScoped<IJobRepository, JobRepository>();

                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());

                // IUserRepository: test user has ClientUser role for AssignedClientId
                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetUserClientRolesAsync(testUserId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult(
                            new Dictionary<Guid, ClientRole>
                            {
                                { assignedClientId, ClientRole.ClientUser },
                            }));
                userRepo.GetUserClientRolesAsync(
                        Arg.Is<Guid>(id => id != testUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                services.AddSingleton(userRepo);

                var memoryRepository = Substitute.For<IThreadMemoryRepository>();
                memoryRepository.GetPagedAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<string?>(),
                        Arg.Any<int>(),
                        Arg.Any<int>(),
                        Arg.Any<MemorySource?>(),
                        Arg.Any<string?>(),
                        Arg.Any<int?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(
                        new PagedResult<ThreadMemoryRecord>(
                            [],
                            0,
                            call.ArgAt<int>(2),
                            call.ArgAt<int>(3))));
                memoryRepository.GetDigestsByIdsAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<IReadOnlyCollection<Guid>>(),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<ThreadMemoryDigestDto>>([]));
                memoryRepository.GetDigestsForPullRequestAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<int>(),
                        Arg.Any<MemorySource>(),
                        Arg.Any<int>(),
                        Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, call.ArgAt<int>(4))));
                services.AddSingleton(memoryRepository);
            });
        }
    }
}

/// <summary>
///     Verifies that a non-admin user holding multiple client roles sees only jobs belonging to those
///     clients, not jobs from unrelated clients.
/// </summary>
public sealed class JobsMultiClientJwtTests(JobsMultiClientJwtTests.MultiClientJwtApiFactory factory)
    : IClassFixture<JobsMultiClientJwtTests.MultiClientJwtApiFactory>
{
    [Fact]
    public async Task MultiClientUser_SeesOnlyOwnClients_Returns200WithFilteredJobs()
    {
        using var scope = factory.Services.CreateScope();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var ownedJobA = new ReviewJob(
            Guid.NewGuid(),
            factory.ClientA,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            901,
            1);
        var ownedJobB = new ReviewJob(
            Guid.NewGuid(),
            factory.ClientB,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            902,
            1);
        var unownedJob = new ReviewJob(
            Guid.NewGuid(),
            factory.ClientC,
            "https://dev.azure.com/org",
            "proj",
            "repo",
            903,
            1);
        await jobRepo.AddAsync(ownedJobA);
        await jobRepo.AddAsync(ownedJobB);
        await jobRepo.AddAsync(unownedJob);

        var token = factory.GenerateMultiClientUserToken(factory.TestUserId);
        var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/reviewing/jobs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("items");
        var total = body.RootElement.GetProperty("total").GetInt32();

        Assert.Equal(2, total);
        var clientIds = items.EnumerateArray()
            .Select(i => Guid.Parse(i.GetProperty("clientId").GetString()!))
            .ToHashSet();
        Assert.Contains(factory.ClientA, clientIds);
        Assert.Contains(factory.ClientB, clientIds);
        Assert.DoesNotContain(factory.ClientC, clientIds);
    }

    public sealed class MultiClientJwtApiFactory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-jwt-secret-multi-client-xyz012!";
        private readonly string _dbName = $"TestDb_JobsMultiClientJwt_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();

        public Guid TestUserId { get; } = Guid.NewGuid();
        public Guid ClientA { get; } = Guid.NewGuid();
        public Guid ClientB { get; } = Guid.NewGuid();
        public Guid ClientC { get; } = Guid.NewGuid();

        public string GenerateMultiClientUserToken(Guid userId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", userId.ToString()),
                    new Claim("global_role", "User"),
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
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var clientA = this.ClientA;
            var clientB = this.ClientB;
            var testUserId = this.TestUserId;

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IJwtTokenService, JwtTokenService>();

                var dbName = this._dbName;
                var dbRoot = this._dbRoot;
                services.AddDbContextFactory<MeisterProPRDbContext>(opts =>
                    opts.UseInMemoryDatabase(dbName, dbRoot));
                services.AddScoped<IJobRepository, JobRepository>();

                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());

                var userRepo = Substitute.For<IUserRepository>();
                userRepo.GetUserClientRolesAsync(testUserId, Arg.Any<CancellationToken>())
                    .Returns(
                        Task.FromResult(
                            new Dictionary<Guid, ClientRole>
                            {
                                { clientA, ClientRole.ClientUser },
                                { clientB, ClientRole.ClientUser },
                            }));
                userRepo.GetUserClientRolesAsync(
                        Arg.Is<Guid>(id => id != testUserId),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new Dictionary<Guid, ClientRole>()));
                userRepo.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<AppUser?>(null));
                services.AddSingleton(userRepo);

                var memoryRepository = Substitute.For<IThreadMemoryRepository>();
                memoryRepository.GetPagedAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<string?>(),
                        Arg.Any<int>(),
                        Arg.Any<int>(),
                        Arg.Any<MemorySource?>(),
                        Arg.Any<string?>(),
                        Arg.Any<int?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(
                        new PagedResult<ThreadMemoryRecord>(
                            [],
                            0,
                            call.ArgAt<int>(2),
                            call.ArgAt<int>(3))));
                memoryRepository.GetDigestsByIdsAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<IReadOnlyCollection<Guid>>(),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<ThreadMemoryDigestDto>>([]));
                memoryRepository.GetDigestsForPullRequestAsync(
                        Arg.Any<Guid>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<int>(),
                        Arg.Any<MemorySource>(),
                        Arg.Any<int>(),
                        Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, call.ArgAt<int>(4))));
                services.AddSingleton(memoryRepository);
            });
        }
    }
}
