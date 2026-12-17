// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Intake;

/// <summary>
///     The stop of the reviews of a pull request against the job repository, the pull request index, the review lookup and
///     the suppression store in PostgreSQL.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class StopReviewsByCoordinatesPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Scope = "https://dev.azure.com/org";
    private const string Project = "project";
    private const string Repository = "repo-1";

    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _clientId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;

        var tenantId = Guid.NewGuid();
        this._clientId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Tenants.Add(
            new TenantRecord
            {
                Id = tenantId,
                Slug = $"tenant-{tenantId:N}",
                DisplayName = "Tenant",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        db.Clients.Add(
            new ClientRecord { Id = this._clientId, TenantId = tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Stop_StopsAJobHeldForBudgetAndPausesAtItsHead()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var repository = this.Jobs(db);
        var job = await this.AddJobAsync(repository, "budget-head");
        await repository.SetBudgetHeldAsync(job.Id, BudgetScopeKind.ClientMonthly, BudgetCapKind.Soft, 80m, 80m);
        Assert.Equal(JobStatus.BudgetHeld, await this.StatusAsync(job.Id));

        var result = await this.Handler(db, repository).HandleAsync(this.Command());

        Assert.Equal([job.Id], result.StoppedJobIds);
        Assert.Equal("budget-head", result.HeadSha);
        await this.AssertStoppedAndPausedAsync(job.Id, "budget-head");
    }

    [Fact]
    public async Task Stop_StopsAJobHeldForAdmissionAndPausesAtItsHead()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var repository = this.Jobs(db);
        var job = await this.AddJobAsync(repository, "admission-head");
        await repository.SetAdmissionHeldAsync(job.Id, DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(JobStatus.AdmissionHeld, await this.StatusAsync(job.Id));

        var result = await this.Handler(db, repository).HandleAsync(this.Command());

        Assert.Equal([job.Id], result.StoppedJobIds);
        Assert.Equal("admission-head", result.HeadSha);
        await this.AssertStoppedAndPausedAsync(job.Id, "admission-head");
    }

    // A crawl configuration recorded the project of the job by its identifier and the repository in upper case, so the
    // query by the exact coordinates of the request misses the job. A newer job of the same pull request has finished.
    // The query by the indexed repository finds the older active job behind the finished one.
    [Fact]
    public async Task Stop_StopsAnOlderActiveJobInAnotherSpellingBehindANewerFinishedJob()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var repository = this.Jobs(db);
        var older = new ReviewJob(Guid.NewGuid(), this._clientId, Scope, "8d5f1e0a-project-id", "REPO-1", 42, 1)
        {
            SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
        };
        older.SetReviewRevision(new ReviewRevision("older-head", "base-sha", null, "older-head", "base-sha...older-head"));
        await repository.AddAsync(older);
        var newer = new ReviewJob(Guid.NewGuid(), this._clientId, Scope, "8d5f1e0a-project-id", "REPO-1", 42, 2)
        {
            SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        newer.SetReviewRevision(new ReviewRevision("newer-head", "base-sha", null, "newer-head", "base-sha...newer-head"));
        await repository.AddAsync(newer);
        await repository.SetResultAsync(newer.Id, new ReviewResult("summary", []));
        await this.SeedIndexSourceAsync(older.HostBaseUrl!);

        var factory = new TestDbContextFactory(this._dbOptions);
        var handler = new StopReviewsByCoordinatesHandler(
            repository,
            new StopReviewJobHandler(repository, Substitute.For<IReviewJobCancellationRegistry>(), NullLogger<StopReviewJobHandler>.Instance),
            new PullRequestReviewSuppressionStore(factory),
            NullLogger<StopReviewsByCoordinatesHandler>.Instance,
            new PullRequestIndexStore(factory),
            new PullRequestReviewLookup(factory));

        var result = await handler.HandleAsync(this.Command());

        Assert.Equal([older.Id], result.StoppedJobIds);
        Assert.Equal(JobStatus.Stopped, await this.StatusAsync(older.Id));
        Assert.Equal(JobStatus.Completed, await this.StatusAsync(newer.Id));
    }

    // The job is from before ProPR recorded the host, and it names the project by its identifier, where the index source
    // and the stop name it by its name. The scope coordinate of the job begins with the host of the source, so the stop
    // reaches the job.
    [Fact]
    public async Task Stop_StopsAJobWithoutARecordedHostThatNamesTheProjectByItsIdentifier()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var repository = this.Jobs(db);
        var hostless = new ReviewJob(Guid.NewGuid(), this._clientId, Scope, "8d5f1e0a-project-id", Repository, 42, 1)
        {
            SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        hostless.SetReviewRevision(new ReviewRevision("hostless-head", "base-sha", null, "hostless-head", "base-sha...hostless-head"));
        await repository.AddAsync(hostless);
        var host = hostless.HostBaseUrl!;
        await db.Database.ExecuteSqlAsync($"UPDATE review_jobs SET host_base_url = NULL WHERE id = {hostless.Id}");
        await this.SeedIndexSourceAsync(host);

        var factory = new TestDbContextFactory(this._dbOptions);
        var handler = new StopReviewsByCoordinatesHandler(
            repository,
            new StopReviewJobHandler(repository, Substitute.For<IReviewJobCancellationRegistry>(), NullLogger<StopReviewJobHandler>.Instance),
            new PullRequestReviewSuppressionStore(factory),
            NullLogger<StopReviewsByCoordinatesHandler>.Instance,
            new PullRequestIndexStore(factory),
            new PullRequestReviewLookup(factory));

        var result = await handler.HandleAsync(this.Command());

        Assert.Equal([hostless.Id], result.StoppedJobIds);
        Assert.Equal(JobStatus.Stopped, await this.StatusAsync(hostless.Id));
    }

    // The stop reads the job as queued, and another worker completes it before the stop is stored: the completion
    // happens while the pause is written, between the first read and the stop. The job keeps its completion, and the
    // stop does not report it as stopped.
    [Fact]
    public async Task Stop_JobCompletedByAnotherScopeAfterTheFirstRead_StaysCompleted()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var repository = this.Jobs(db);
        var job = await this.AddJobAsync(repository, "completed-head");
        var suppressions = new CompletingSuppressionStore(
            new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions)),
            async () =>
            {
                await using var other = new MeisterProPRDbContext(this._dbOptions);
                await this.Jobs(other).SetResultAsync(job.Id, new ReviewResult("summary", []));
            });
        var handler = new StopReviewsByCoordinatesHandler(
            repository,
            new StopReviewJobHandler(repository, Substitute.For<IReviewJobCancellationRegistry>(), NullLogger<StopReviewJobHandler>.Instance),
            suppressions,
            NullLogger<StopReviewsByCoordinatesHandler>.Instance);

        var result = await handler.HandleAsync(this.Command());

        Assert.Empty(result.StoppedJobIds);
        Assert.Equal(JobStatus.Completed, await this.StatusAsync(job.Id));
    }

    private async Task<JobStatus> StatusAsync(Guid jobId)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        return (await db.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == jobId)).Status;
    }

    // The index lists the repository with the scope and the project of the request in another spelling.
    private async Task SeedIndexSourceAsync(string hostBaseUrl)
    {
        var connectionId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = this._clientId,
                Provider = ScmProvider.AzureDevOps,
                HostBaseUrl = hostBaseUrl,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Azure DevOps",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        db.PullRequestIndexSources.Add(
            new PullRequestIndexSourceRecord
            {
                Id = Guid.NewGuid(),
                ClientId = this._clientId,
                ConnectionId = connectionId,
                Provider = ScmProvider.AzureDevOps,
                HostBaseUrl = hostBaseUrl,
                ProviderScopePath = $"{Scope}/",
                ProviderProjectKey = "PROJECT",
                RepositoryId = Repository,
                RepositoryOwner = Project,
                RepositoryPath = "project/repo",
                RepositoryName = "repo",
                OwnerDisplayName = Project,
                DisplayPath = "project/repo",
                NextRefreshAt = DateTimeOffset.UtcNow.AddMinutes(10),
            });
        await db.SaveChangesAsync();
    }

    // Runs an action of another scope while the pause is written, which is the moment between the first read and the
    // stop of the jobs.
    private sealed class CompletingSuppressionStore(IPullRequestReviewSuppressionStore inner, Func<Task> whileSuppressing)
        : IPullRequestReviewSuppressionStore
    {
        public Task<PullRequestReviewSuppression?> GetAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default) =>
            inner.GetAsync(key, ct);

        public Task<IReadOnlyList<PullRequestReviewSuppression>> ListAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct = default) =>
            inner.ListAsync(clientIds, ct);

        public async Task SuppressAsync(PullRequestReviewSuppression suppression, CancellationToken ct = default)
        {
            await whileSuppressing();
            await inner.SuppressAsync(suppression, ct);
        }

        public Task<bool> RecordHeadAsync(PullRequestReviewSuppression read, string headSha, CancellationToken ct = default) =>
            inner.RecordHeadAsync(read, headSha, ct);

        public Task<bool> ClearAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default) => inner.ClearAsync(key, ct);

        public Task<bool> ClearIfUnchangedAsync(PullRequestReviewSuppression read, CancellationToken ct = default) =>
            inner.ClearIfUnchangedAsync(read, ct);

        public Task<int> ClearPullRequestAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default) =>
            inner.ClearPullRequestAsync(key, ct);
    }

    private StopReviewsByCoordinatesCommand Command() => new(this._clientId, Scope, Project, Repository, 42, null);

    private JobRepository Jobs(MeisterProPRDbContext db) =>
        new(db, new TestDbContextFactory(this._dbOptions), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

    private StopReviewsByCoordinatesHandler Handler(MeisterProPRDbContext db, JobRepository repository) =>
        new(
            repository,
            new StopReviewJobHandler(repository, Substitute.For<IReviewJobCancellationRegistry>(), NullLogger<StopReviewJobHandler>.Instance),
            new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions)),
            NullLogger<StopReviewsByCoordinatesHandler>.Instance);

    private async Task<ReviewJob> AddJobAsync(JobRepository repository, string headSha)
    {
        var job = new ReviewJob(Guid.NewGuid(), this._clientId, Scope, Project, Repository, 42, 1);
        job.SetReviewRevision(new ReviewRevision(headSha, "base-sha", null, headSha, $"base-sha...{headSha}"));
        await repository.AddAsync(job);
        return job;
    }

    private async Task AssertStoppedAndPausedAsync(Guid jobId, string headSha)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var stored = await db.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == jobId);
        Assert.Equal(JobStatus.Stopped, stored.Status);

        var pause = await new PullRequestReviewSuppressionStore(new TestDbContextFactory(this._dbOptions))
            .GetAsync(new PullRequestReviewSuppressionKey(this._clientId, Scope, Project, Repository, 42));
        Assert.NotNull(pause);
        Assert.Equal(headSha, pause.HeadSha);
    }
}
