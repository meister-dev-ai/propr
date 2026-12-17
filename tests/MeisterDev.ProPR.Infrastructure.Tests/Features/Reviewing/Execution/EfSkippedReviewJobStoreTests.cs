// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution;

/// <summary>
///     The end of a review job that found nothing to review, against PostgreSQL. The store deletes the job and saves the
///     review watermark of its pull request in one transaction, so a crawl finds either the job or the moved watermark.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class EfSkippedReviewJobStoreTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Scope = "https://dev.azure.com/org";
    private const string Project = "project";
    private const string Repository = "repo-skip";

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
    public async Task DeleteAndSaveReviewWatermarkAsync_ExecutingJob_DeletesTheJobAndMovesTheWatermark()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var jobs = this.Jobs(db);
        var job = await this.AddExecutingJobAsync(jobs, 801);
        await this.SeedWatermarkAsync(801, "1");

        var deleted = await new EfSkippedReviewJobStore(db, jobs, new EfReviewPrScanRepository(db))
            .DeleteAndSaveReviewWatermarkAsync(job, "2");

        Assert.True(deleted);
        await using var verify = new MeisterProPRDbContext(this._dbOptions);
        Assert.False(await verify.ReviewJobs.AnyAsync(candidate => candidate.Id == job.Id));
        Assert.Equal("2", await this.WatermarkAsync(verify, 801));
    }

    // A user stopped the job on another instance after this instance loaded it. The delete keeps the job, and the
    // watermark stays where it was.
    [Fact]
    public async Task DeleteAndSaveReviewWatermarkAsync_JobStoppedInAnotherScope_KeepsTheJobAndTheWatermark()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var jobs = this.Jobs(db);
        var job = await this.AddExecutingJobAsync(jobs, 802);
        await this.SeedWatermarkAsync(802, "1");
        await using (var other = new MeisterProPRDbContext(this._dbOptions))
        {
            Assert.True(await this.Jobs(other).SetStoppedAsync(job.Id));
        }

        var deleted = await new EfSkippedReviewJobStore(db, jobs, new EfReviewPrScanRepository(db))
            .DeleteAndSaveReviewWatermarkAsync(job, "2");

        Assert.False(deleted);
        await using var verify = new MeisterProPRDbContext(this._dbOptions);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Stopped, stored.Status);
        Assert.Equal("1", await this.WatermarkAsync(verify, 802));
    }

    // The save of the watermark fails after the delete ran. The transaction rolls the delete back, so the job stays and
    // a crawl does not find the revision without a job and without a watermark. The failure reaches the caller.
    [Fact]
    public async Task DeleteAndSaveReviewWatermarkAsync_WhenTheWatermarkSaveFails_KeepsTheJob()
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var jobs = this.Jobs(db);
        var job = await this.AddExecutingJobAsync(jobs, 803);
        var watermarks = Substitute.For<IReviewPrScanWatermarkStore>();
        watermarks.SetReviewWatermarkAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("The watermark save failed in the test.")));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfSkippedReviewJobStore(db, jobs, watermarks).DeleteAndSaveReviewWatermarkAsync(job, "2"));

        await using var verify = new MeisterProPRDbContext(this._dbOptions);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Processing, stored.Status);
    }

    private JobRepository Jobs(MeisterProPRDbContext db) =>
        new(db, new TestDbContextFactory(this._dbOptions), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

    private async Task<ReviewJob> AddExecutingJobAsync(JobRepository jobs, int pullRequestId)
    {
        var job = new ReviewJob(Guid.NewGuid(), this._clientId, Scope, Project, Repository, pullRequestId, 2);
        await jobs.AddAsync(job);
        Assert.True(await jobs.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        return job;
    }

    private async Task SeedWatermarkAsync(int pullRequestId, string revisionKey)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await new EfReviewPrScanRepository(db).SetReviewWatermarkAsync(this._clientId, Scope, Project, Repository, pullRequestId, revisionKey);
    }

    private async Task<string?> WatermarkAsync(MeisterProPRDbContext db, int pullRequestId)
    {
        return await db.ReviewPrScans.AsNoTracking()
            .Where(scan => scan.ClientId == this._clientId
                           && scan.OrganizationUrl == Scope
                           && scan.ProjectId == Project
                           && scan.RepositoryId == Repository
                           && scan.PullRequestId == pullRequestId)
            .Select(scan => scan.LastProcessedCommitId)
            .SingleOrDefaultAsync();
    }
}
