// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Data.Common;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.Licensing.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Intake.Persistence;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

/// <summary>
///     Integration tests for <see cref="JobRepository" /> against a real PostgreSQL instance.
///     Uses a shared <see cref="PostgresContainerFixture" /> (one container for the whole collection)
///     to avoid the Podman port-binding instability of starting a container per test method.
/// </summary>
[Collection("PostgresIntegration1")]
public sealed class JobRepositoryTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private MeisterProPRDbContext _dbContext = null!;
    private DbContextOptions<MeisterProPRDbContext> _options = null!;
    private JobRepository _repo = null!;

    public async Task DisposeAsync()
    {
        if (this._dbContext is not null)
        {
            await this._dbContext.LicensingAuthorActivity.ExecuteDeleteAsync();
            await this._dbContext.DisposeAsync();
        }
    }

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();

        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._options = options;
        this._dbContext = new MeisterProPRDbContext(options);
        // Wipe job rows between tests so count-based assertions stay deterministic.
        await this._dbContext.ReviewJobs.ExecuteDeleteAsync();
        await this._dbContext.LicensingAuthorActivity.ExecuteDeleteAsync();
        var contextFactory = new TestDbContextFactory(options);
        this._repo = new JobRepository(this._dbContext, contextFactory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);
    }

    private JobRepository Repository(MeisterProPRDbContext context) =>
        new(context, new TestDbContextFactory(this._options), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

    private static ReviewJob MakeJob(
        Guid? clientId = null,
        string orgUrl = "https://dev.azure.com/org",
        string projectId = "proj",
        string repoId = "repo",
        int prId = 1,
        int iterationId = 1)
    {
        return new ReviewJob(Guid.NewGuid(), clientId ?? Guid.NewGuid(), orgUrl, projectId, repoId, prId, iterationId);
    }

    [Fact]
    public async Task Intake_ConcurrentSameClientAndRevision_AddsOneJobAndReturnsItsDuplicate()
    {
        var first = MakeJob();
        first.SetReviewRevision(new ReviewRevision("head", "base", null, "revision", "patch"));
        var second = MakeJob(first.ClientId);
        second.SetReviewRevision(first.ReviewRevisionReference);

        var results = await this.SubmitConcurrentlyAsync(first, second);

        var accepted = Assert.Single(results, result => result.WasAdded);
        Assert.Null(accepted.DuplicateJob);
        var rejected = Assert.Single(results, result => !result.WasAdded);
        Assert.NotNull(rejected.DuplicateJob);
        Assert.Equal(first.ClientId, rejected.DuplicateJob.ClientId);
        Assert.All(results, result => Assert.Equal(0, result.CancelledSupersededJobCount));

        await using var readContext = new MeisterProPRDbContext(this.ContextOptions());
        var stored = Assert.Single(await readContext.ReviewJobs.AsNoTracking().ToListAsync());
        Assert.Contains(stored.Id, new[] { first.Id, second.Id });
        Assert.Equal(stored.Id, rejected.DuplicateJob.Id);
        Assert.Equal(first.ClientId, stored.ClientId);
        Assert.Equal(JobStatus.Pending, stored.Status);
        Assert.Null(stored.CompletedAt);
    }

    [Fact]
    public async Task Intake_ConcurrentDifferentClientsAndSameRevision_AcceptsBothJobs()
    {
        var first = MakeJob();
        first.SetReviewRevision(new ReviewRevision("head", "base", null, "revision", "patch"));
        var second = MakeJob();
        second.SetReviewRevision(first.ReviewRevisionReference);

        var results = await this.SubmitConcurrentlyAsync(first, second);

        Assert.All(
            results, result =>
            {
                Assert.True(result.WasAdded);
                Assert.Null(result.DuplicateJob);
                Assert.Equal(0, result.CancelledSupersededJobCount);
            });
        await using var readContext = new MeisterProPRDbContext(this.ContextOptions());
        var stored = await readContext.ReviewJobs.AsNoTracking().ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(first.ClientId, Assert.Single(stored, job => job.Id == first.Id).ClientId);
        Assert.Equal(second.ClientId, Assert.Single(stored, job => job.Id == second.Id).ClientId);
        Assert.All(
            stored, job =>
            {
                Assert.Equal(JobStatus.Pending, job.Status);
                Assert.Null(job.CompletedAt);
            });
    }

    [Fact]
    public async Task Intake_ConcurrentDifferentClientIncrements_SupersedeOnlyTheirOwnPriorJobs()
    {
        var firstPrior = MakeJob();
        var secondPrior = MakeJob();
        foreach (var prior in new[] { firstPrior, secondPrior })
        {
            prior.SetReviewRevision(new ReviewRevision("old-head", "base", null, "old-revision", "old-patch"));
            await this._repo.AddAsync(prior);
        }

        var firstIncrement = MakeJob(firstPrior.ClientId, iterationId: 2);
        var secondIncrement = MakeJob(secondPrior.ClientId, iterationId: 2);
        foreach (var increment in new[] { firstIncrement, secondIncrement })
        {
            increment.SetReviewRevision(new ReviewRevision("new-head", "base", null, "new-revision", "new-patch"));
        }

        var results = await this.SubmitConcurrentlyAsync(firstIncrement, secondIncrement);

        Assert.All(
            results, result =>
            {
                Assert.True(result.WasAdded);
                Assert.Null(result.DuplicateJob);
                Assert.Equal(1, result.CancelledSupersededJobCount);
            });
        await using var readContext = new MeisterProPRDbContext(this.ContextOptions());
        var stored = await readContext.ReviewJobs.AsNoTracking().ToListAsync();
        Assert.Equal(4, stored.Count);
        foreach (var prior in new[] { firstPrior, secondPrior })
        {
            var persisted = Assert.Single(stored, job => job.Id == prior.Id);
            Assert.Equal(prior.ClientId, persisted.ClientId);
            Assert.Equal(JobStatus.Superseded, persisted.Status);
            Assert.NotNull(persisted.CompletedAt);
        }

        foreach (var increment in new[] { firstIncrement, secondIncrement })
        {
            var persisted = Assert.Single(stored, job => job.Id == increment.Id);
            Assert.Equal(increment.ClientId, persisted.ClientId);
            Assert.Equal(JobStatus.Pending, persisted.Status);
            Assert.Null(persisted.CompletedAt);
        }
    }

    private async Task<TryAddReviewJobResult[]> SubmitConcurrentlyAsync(ReviewJob first, ReviewJob second)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>(this.ContextOptions())
            .AddInterceptors(new ConcurrentIntakeTransactionBarrier())
            .Options;
        var contextFactory = new TestDbContextFactory(options);
        await using var firstContext = contextFactory.CreateDbContext();
        await using var secondContext = contextFactory.CreateDbContext();
        await Task.WhenAll(
            firstContext.Database.OpenConnectionAsync(timeout.Token),
            secondContext.Database.OpenConnectionAsync(timeout.Token));
        var firstRepository = new JobRepository(firstContext, contextFactory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);
        var secondRepository = new JobRepository(secondContext, contextFactory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<TryAddReviewJobResult> SubmitAsync(JobRepository repository, ReviewJob job)
        {
            await release.Task.WaitAsync(timeout.Token);
            return await repository.TryAddIfNoActiveDuplicateAsync(job, timeout.Token);
        }

        var firstTask = SubmitAsync(firstRepository, first);
        var secondTask = SubmitAsync(secondRepository, second);
        release.SetResult();
        return await Task.WhenAll(firstTask, secondTask).WaitAsync(timeout.Token);
    }

    private sealed class ConcurrentIntakeTransactionBarrier : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _startedTransactions;

        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref this._startedTransactions) == 2)
            {
                this._release.SetResult();
            }

            await this._release.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task Intake_DoesNotDeduplicateOrSupersedeAnotherClientsJob()
    {
        var foreign = MakeJob();
        foreign.SetReviewRevision(new ReviewRevision("head", "base", null, "revision", "patch"));
        await this._repo.AddAsync(foreign);
        var own = MakeJob();
        own.SetReviewRevision(foreign.ReviewRevisionReference);

        var accepted = await this._repo.TryAddIfNoActiveDuplicateAsync(own);

        Assert.True(accepted.WasAdded);
        Assert.Null(accepted.DuplicateJob);
        var increment = MakeJob(own.ClientId, iterationId: 2);
        increment.SetReviewRevision(new ReviewRevision("new-head", "base", null, "new-revision", "new-patch"));
        var newer = await this._repo.TryAddIfNoActiveDuplicateAsync(increment);
        Assert.Equal(1, newer.CancelledSupersededJobCount);
        Assert.Equal(JobStatus.Pending, this._repo.GetById(foreign.Id)!.Status);
        Assert.Equal(JobStatus.Superseded, this._repo.GetById(own.Id)!.Status);
    }

    [Fact]
    public async Task ReuseAndLifecycleQueries_ExcludeAnotherClientsJobs()
    {
        var own = MakeJob();
        var foreign = MakeJob();
        foreign.SetReviewRevision(new ReviewRevision("head", "base", null, "revision", "patch"));
        await this._repo.AddAsync(foreign);
        Assert.Null(this._repo.FindActiveJob(own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, 1));
        Assert.Empty(await this._repo.GetActiveJobsForConfigAsync(own.ClientId, own.OrganizationUrl, own.ProjectId));
        await this._repo.SetResultAsync(foreign.Id, new ReviewResult("done", []));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(foreign.Id, "src/a.cs"));
        var revision = ReviewRevisionKeys.GetStoredKey(foreign.ReviewRevisionReference, foreign.IterationId);

        Assert.Null(this._repo.FindCompletedJob(own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, 1));
        Assert.Null(await this._repo.GetCompletedJobWithFileResultsAsync(own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, 1));
        Assert.Null(
            await this._repo.GetCompletedJobWithFileResultsByStoredRevisionAsync(
                own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, revision));
        Assert.Null(
            await this._repo.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, revision));
        Assert.Null(
            await this._repo.GetLatestReusableTerminalJobAsync(own.ClientId, own.OrganizationUrl, own.ProjectId, own.RepositoryId, 1, own.Id, "new-revision"));
        Assert.Equal(
            foreign.Id,
            (await this._repo.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                foreign.ClientId, foreign.OrganizationUrl, foreign.ProjectId, foreign.RepositoryId, 1, revision))!.Id);
    }

    [Fact]
    public async Task CompletedUnchangedRevision_AllowsExplicitManualReview()
    {
        var completed = MakeJob();
        completed.SetReviewRevision(new ReviewRevision("head", "base", null, "revision", "patch"));
        await this._repo.AddAsync(completed);
        await this._repo.SetResultAsync(completed.Id, new ReviewResult("done", []));
        var rerun = MakeJob(completed.ClientId);
        rerun.SetReviewRevision(completed.ReviewRevisionReference);
        rerun.SetAllowUnchangedResubmission(true);

        var result = await this._repo.TryAddIfNoActiveDuplicateAsync(rerun);

        Assert.True(result.WasAdded);
        Assert.Null(result.DuplicateJob);
        Assert.Equal(0, result.CancelledSupersededJobCount);
        Assert.Equal(JobStatus.Completed, this._repo.GetById(completed.Id)!.Status);
    }

    [Fact]
    public async Task CustomerHistory_ProjectsCountsPagesTiesStatusesAndClientOwnershipInPostgres()
    {
        var clientId = Guid.NewGuid();
        var otherClientId = Guid.NewGuid();
        var submittedAt = new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(1, 10_000).Select(index => new ReviewJob(
            Guid.NewGuid(), index % 2 == 0 ? clientId : otherClientId,
            "https://dev.azure.com/org", "project", "repo", index, 1)
        {
            SubmittedAt = submittedAt,
            Status = index % 4 == 0 ? JobStatus.Completed : JobStatus.Pending,
        }).ToArray();
        rows[3].ApplyResult(new ReviewResult("stored", [new ReviewComment("a.cs", 1, CommentSeverity.Warning, "finding")]));
        this._dbContext.ReviewJobs.AddRange(rows);
        await this._dbContext.SaveChangesAsync();
        this._dbContext.ChangeTracker.Clear();
        var reader = new EfCustomerReviewHistoryReader(this._dbContext);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var first = await reader.GetAsync(clientId, 1, 25, null, default);
        timer.Stop();
        Console.WriteLine($"Customer history: 10,000 persisted jobs; first client page and count: {timer.Elapsed.TotalMilliseconds:F1} ms.");
        var second = await reader.GetAsync(clientId, 2, 25, null, default);
        Assert.Equal(5000, first.TotalCount);
        Assert.Equal(25, first.Items.Count);
        Assert.All(
            first.Items, item =>
            {
                Assert.Equal(submittedAt, item.SubmittedAt);
                Assert.Equal("repo", item.Repository);
            });
        Assert.Equal(
            rows.Where(job => job.ClientId == clientId).OrderByDescending(job => job.Id).Take(50).Select(job => job.Id),
            first.Items.Concat(second.Items).Select(job => job.Id));
        var completed = await reader.GetAsync(clientId, 1, 100, JobStatus.Completed, default);
        Assert.Equal(2500, completed.TotalCount);
        Assert.All(completed.Items, item => Assert.Equal(JobStatus.Completed, item.Status));
        var findingPage = await reader.GetAsync(
            clientId,
            Array.IndexOf(rows.Where(job => job.ClientId == clientId).OrderByDescending(job => job.Id).ToArray(), rows[3]) / 100 + 1,
            100, null, default);
        Assert.Equal(1, Assert.Single(findingPage.Items, item => item.Id == rows[3].Id).FindingCount);
        Assert.All(findingPage.Items.Where(item => item.Id != rows[3].Id), item => Assert.Equal(0, item.FindingCount));
        Assert.Equal(0, (await reader.GetAsync(clientId, 1, 25, JobStatus.Failed, default)).TotalCount);
        Assert.Empty((await reader.GetAsync(clientId, 201, 25, null, default)).Items);
        Assert.Empty(this._dbContext.ChangeTracker.Entries<ReviewJob>());
    }

    [Fact]
    public async Task ScopedResult_DoesNotMaterializeMalformedForeignResult()
    {
        var clientId = Guid.NewGuid();
        var foreignClientId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        this._dbContext.Tenants.Add(new TenantRecord { Id = tenantId, Slug = $"history-{tenantId:N}", DisplayName = "History" });
        this._dbContext.Clients.AddRange(
            new ClientRecord { Id = clientId, TenantId = tenantId, DisplayName = "Workspace" },
            new ClientRecord { Id = foreignClientId, TenantId = tenantId, DisplayName = "Other workspace" });
        await this._dbContext.SaveChangesAsync();
        var job = MakeJob(foreignClientId);
        await this._repo.AddAsync(job);
        await this._dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE review_jobs SET result_json = '{{\"Comments\":\"invalid\"}}'::jsonb WHERE id = {job.Id}");
        this._dbContext.ChangeTracker.Clear();
        var store = new EfReviewJobIntakeStore(this._dbContext, LocalScmPolicies.Policies);
        Assert.Null(await store.GetForClientAsync(clientId, job.Id));
    }

    [Fact]
    public async Task CustomerDashboard_CountsPersistedFindingsForCompletedJobsInWindowAndListsEveryRunningJob()
    {
        var clientId = Guid.NewGuid();
        var otherClientId = Guid.NewGuid();
        var windowEnd = DateTimeOffset.UtcNow.AddMinutes(1);
        var reader = new EfCustomerDashboardReader(this._dbContext);
        var tenantId = Guid.NewGuid();
        this._dbContext.Tenants.Add(new TenantRecord { Id = tenantId, Slug = $"dashboard-{tenantId:N}", DisplayName = "Dashboard" });
        this._dbContext.Clients.Add(
            new ClientRecord
            {
                Id = clientId,
                TenantId = tenantId,
                DisplayName = "Silent reviews",
                ScmCommentPostingEnabled = false,
            });
        await this._dbContext.SaveChangesAsync();

        var first = MakeJob(clientId, prId: 101);
        first.Status = JobStatus.Processing;
        var second = MakeJob(clientId, prId: 102);
        second.Status = JobStatus.Processing;
        var waiting = MakeJob(clientId, prId: 103);
        var other = MakeJob(otherClientId, prId: 104);
        other.Status = JobStatus.Processing;
        await this._repo.AddAsync(first);
        await this._repo.AddAsync(second);
        await this._repo.AddAsync(waiting);
        await this._repo.AddAsync(other);

        var recent = MakeJob(clientId, prId: 105);
        await this._repo.AddAsync(recent);
        await this._repo.SetResultAsync(
            recent.Id, new ReviewResult(
                "stored", [
                    new ReviewComment("a.cs", 1, CommentSeverity.Warning, "Finding one"),
                    new ReviewComment("a.cs", 2, CommentSeverity.Warning, "Finding two"),
                ]));
        var old = MakeJob(clientId, prId: 106);
        await this._repo.AddAsync(old);
        await this._repo.SetResultAsync(
            old.Id, new ReviewResult(
                "old", [
                    new ReviewComment("b.cs", 1, CommentSeverity.Warning, "Old finding"),
                ]));
        await this._dbContext.Database.ExecuteSqlRawAsync("UPDATE review_jobs SET completed_at = {0} WHERE id = {1}", windowEnd.AddDays(-31), old.Id);
        var foreign = MakeJob(otherClientId, prId: 107);
        await this._repo.AddAsync(foreign);
        await this._repo.SetResultAsync(
            foreign.Id, new ReviewResult(
                "foreign", [
                    new ReviewComment("c.cs", 1, CommentSeverity.Warning, "Foreign finding"),
                ]));

        var dashboard = await reader.GetAsync(clientId, windowEnd, default);

        Assert.Equal(2, dashboard.RecentFindingCount);
        Assert.Equal(windowEnd.AddDays(-30), dashboard.WindowStart);
        Assert.Equal(windowEnd, dashboard.WindowEnd);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), dashboard.RunningReviews.Select(x => x.Id).Order());
        Assert.DoesNotContain(dashboard.RunningReviews, x => x.Id == waiting.Id || x.Id == other.Id);
    }

    private static ReviewFileResult CreateCompletedFileResult(Guid jobId, string path)
    {
        var result = new ReviewFileResult(jobId, path);
        result.MarkCompleted($"summary for {path}", []);
        return result;
    }

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        const long TicksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;
        return new DateTimeOffset(value.Ticks - value.Ticks % TicksPerMicrosecond, value.Offset);
    }

    private static ReviewJobProtocol MakeProtocol(
        Guid jobId,
        DateTimeOffset? completedAt = null,
        string? outcome = null)
    {
        return new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            AttemptNumber = 1,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = completedAt,
            Outcome = outcome,
        };
    }


    [Fact]
    public async Task Add_ThenGetById_ReturnsJob()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var fetched = this._repo.GetById(job.Id);
        Assert.NotNull(fetched);
        Assert.Equal(job.Id, fetched.Id);
        Assert.Equal(JobStatus.Pending, fetched.Status);
    }

    [Fact]
    public async Task Add_ThenGetById_RoundTripsAnExplicitlyRequestedReview()
    {
        // Execution reads this flag to decide whether to review a revision that has already been reviewed.
        // It is written at intake and read back in another pass, so it is only load-bearing if it survives
        // the round trip; a job written by an automatic trigger must come back without it.
        var requested = MakeJob();
        requested.SetAllowUnchangedResubmission(true);
        var automatic = MakeJob();

        await this._repo.AddAsync(requested);
        await this._repo.AddAsync(automatic);
        this._dbContext.ChangeTracker.Clear();

        Assert.True(this._repo.GetById(requested.Id)!.AllowUnchangedResubmission);
        Assert.False(this._repo.GetById(automatic.Id)!.AllowUnchangedResubmission);
    }

    // The columns exist so the author's host-scoped key can be rebuilt from one persisted row. A
    // provider-native user id is unique only within the host that issued it, so a key rebuilt without the host
    // half would merge two accounts that share an id on two hosts.
    [Fact]
    public async Task UpdatePullRequestAuthor_PersistsAKeyThatRebuildsFromTheStoredRow()
    {
        var job = MakeJob(orgUrl: "https://github.com/octo", projectId: "octo", repoId: "octo/api", prId: 7);
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(
                    new ProviderHostRef(ScmProvider.GitHub, "https://github.com/octo"),
                    "octo/api",
                    "octo",
                    "octo"),
                CodeReviewPlatformKind.PullRequest,
                "7",
                7));
        await this._repo.AddAsync(job);

        var fetched = new PullRequestAuthor(
            new ProviderHostRef(ScmProvider.GitHub, "https://github.com/octo"),
            "4242",
            "octo-dev",
            "Octo Dev",
            false);
        await this._repo.UpdatePullRequestAuthorAsync(job.Id, fetched);
        this._dbContext.ChangeTracker.Clear();

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal("4242", stored.PrAuthorExternalUserId);
        Assert.Equal("octo-dev", stored.PrAuthorLogin);
        Assert.Equal("Octo Dev", stored.PrAuthorDisplayName);
        Assert.False(stored.PrAuthorIsBot);

        var rebuilt = stored.PullRequestAuthorReference;
        Assert.NotNull(rebuilt);
        Assert.Equal(fetched.AuthorKey, rebuilt.AuthorKey);
        Assert.Equal(stored.ProviderHost.ScopedKey(stored.PrAuthorExternalUserId!), fetched.AuthorKey);
    }

    // A re-review fetches the pull request again. The author of record is whoever the latest fetch named, and
    // the columns carry one author rather than accumulating a history of them.
    [Fact]
    public async Task UpdatePullRequestAuthor_TwiceKeepsTheLatestFetchsAuthor()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl);

        await this._repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(host, "first-id", "first.login", "First Author", false));
        await this._repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(host, "second-id", "second.login", "Second Author", true));
        this._dbContext.ChangeTracker.Clear();

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal("second-id", stored.PrAuthorExternalUserId);
        Assert.Equal("second.login", stored.PrAuthorLogin);
        Assert.Equal("Second Author", stored.PrAuthorDisplayName);
        Assert.True(stored.PrAuthorIsBot);
    }

    // A job nothing recorded an author for reads back with empty columns and no rebuilt author. An empty column
    // says the fetch named nobody; it never carries the identity of the connection that performed the fetch.
    [Fact]
    public async Task Add_WithoutAnAuthor_LeavesTheAuthorColumnsEmpty()
    {
        var job = MakeJob();

        await this._repo.AddAsync(job);
        this._dbContext.ChangeTracker.Clear();

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Null(stored.PrAuthorExternalUserId);
        Assert.Null(stored.PrAuthorLogin);
        Assert.Null(stored.PrAuthorDisplayName);
        Assert.Null(stored.PrAuthorIsBot);
        Assert.Null(stored.PullRequestAuthorReference);
    }

    // The completion write both execution paths reach: an in-process review and a runner's submission are
    // published through one publication, and this is where either one becomes a completed job.
    [Fact]
    public async Task SetResultAsync_PutsTheReviewedAuthorIntoTheMonthsRollup()
    {
        var repo = this.CreateRepositoryWithRollup();
        var job = MakeJob();
        await repo.AddAsync(job);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(host, "vss-guid-77", "octo.dev@acme.example", "Octo Dev"));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var recorded = await this._dbContext.LicensingAuthorActivity.AsNoTracking().SingleAsync();
        Assert.Equal(host.ScopedKey("vss-guid-77"), recorded.AuthorKey);
        Assert.Equal(AuthorActivitySource.Review, recorded.FirstSeenSource);
        Assert.Equal(ScmProvider.AzureDevOps, recorded.Provider);
        Assert.Equal("vss-guid-77", recorded.ExternalUserId);
        Assert.False(recorded.Excluded);
    }

    // The signals the job row carries reach the decision. The provider stated this account is a bot, and the
    // row is written excluded, so the month does not count an automated pull request against the allowance.
    [Fact]
    public async Task SetResultAsync_AnAuthorTheProviderStatesIsABot_IsRecordedExcluded()
    {
        var repo = this.CreateRepositoryWithRollup();
        var job = MakeJob();
        await repo.AddAsync(job);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(host, "vss-guid-90", "release-runner", "Release Runner", true));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var recorded = await this._dbContext.LicensingAuthorActivity.AsNoTracking().SingleAsync();
        Assert.True(recorded.Excluded);
    }

    // No flag on this row, which three of the four providers send. The login is what identifies the
    // account as automation.
    [Fact]
    public async Task SetResultAsync_AnAuthorWhoseLoginNamesAutomation_IsRecordedExcluded()
    {
        var repo = this.CreateRepositoryWithRollup();
        var job = MakeJob();
        await repo.AddAsync(job);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(host, "vss-guid-91", "dependabot[bot]", "Dependabot"));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var recorded = await this._dbContext.LicensingAuthorActivity.AsNoTracking().SingleAsync();
        Assert.True(recorded.Excluded);
        Assert.Equal(AuthorActivitySource.Review, recorded.FirstSeenSource);
    }

    [Fact]
    public async Task SetResultAsync_JobWithoutAnAuthor_PutsNothingIntoTheRollup()
    {
        // A job whose fetch named nobody is left out of the count rather than counted as an unknown person.
        var repo = this.CreateRepositoryWithRollup();
        var job = MakeJob();
        await repo.AddAsync(job);

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        Assert.Empty(await this._dbContext.LicensingAuthorActivity.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task SetResultAsync_WhenTheRollupWriteThrows_StillCompletesTheJob()
    {
        // The review's comments are already posted by the time the job is completed. Failing the completion
        // over a reporting row would leave the job to be reclaimed and posted again.
        var repo = new JobRepository(
            this._dbContext,
            new TestDbContextFactory(this.ContextOptions()),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies,
            new AuthorActivityRecorder(
                new ThrowingAuthorActivityRollupStore(),
                new ConfiguredReviewerIdentityRepository(this._dbContext),
                MeisterDev.ProPR.TestSupport.LocalScmPolicies.Policies));
        var job = MakeJob();
        await repo.AddAsync(job);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(
                new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl),
                "vss-guid-78"));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));
        this._dbContext.ChangeTracker.Clear();

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal(JobStatus.Completed, stored.Status);
    }

    [Fact]
    public async Task SetResultAsync_WhenAuthorMeteringIsCancelledAfterCompletion_ClearsTerminalState()
    {
        using var cancellation = new CancellationTokenSource();
        var rollup = Substitute.For<IAuthorActivityRollupStore>();
        rollup.RecordAuthorAsync(
                Arg.Any<ProviderHostRef>(),
                Arg.Any<string>(),
                Arg.Any<AuthorActivitySource>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(cancellation.Token);
            });

        var repo = new JobRepository(
            this._dbContext,
            new TestDbContextFactory(this.ContextOptions()),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies,
            new AuthorActivityRecorder(
                rollup, new ConfiguredReviewerIdentityRepository(this._dbContext), MeisterDev.ProPR.TestSupport.LocalScmPolicies.Policies));
        var job = MakeJob();
        job.ApplyLease("replica-a", 1, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow);
        await repo.AddAsync(job);
        var protocol = MakeProtocol(job.Id);
        this._dbContext.ReviewJobProtocols.Add(protocol);
        await this._dbContext.SaveChangesAsync();
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(
                new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl),
                "vss-guid-cancelled"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repo.SetResultAsync(job.Id, new ReviewResult("summary", []), cancellation.Token));

        this._dbContext.ChangeTracker.Clear();
        var stored = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(row => row.Id == job.Id);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseExpiresAt);
        Assert.Null(stored.LastHeartbeatAt);

        var storedProtocol = await this._dbContext.ReviewJobProtocols
            .AsNoTracking()
            .SingleAsync(row => row.Id == protocol.Id);
        Assert.NotNull(storedProtocol.CompletedAt);
        Assert.Equal("Abandoned", storedProtocol.Outcome);
    }

    // The exclusion decision reads the configured identities from the database, so that read is a second way
    // the hook can fail. It is absorbed like the write is.
    [Fact]
    public async Task SetResultAsync_WhenTheIdentityReadThrows_StillCompletesTheJob()
    {
        var identities = Substitute.For<IConfiguredReviewerIdentitySource>();
        identities.ListExternalUserIdsAsync(Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ => throw new InvalidOperationException("unreachable"));
        var repo = new JobRepository(
            this._dbContext,
            new TestDbContextFactory(this.ContextOptions()),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies,
            new AuthorActivityRecorder(
                new AuthorActivityRollupRepository(this._dbContext), identities, MeisterDev.ProPR.TestSupport.LocalScmPolicies.Policies));
        var job = MakeJob();
        await repo.AddAsync(job);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(
                new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl),
                "vss-guid-92",
                "octo.dev",
                "Octo Dev"));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));
        this._dbContext.ChangeTracker.Clear();

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Empty(await this._dbContext.LicensingAuthorActivity.AsNoTracking().ToListAsync());
    }

    // Two completions of one pull request in a month, and a second person, so the rollup is shown to count
    // people rather than reviews.
    [Fact]
    public async Task SetResultAsync_TwiceForOneAuthor_LeavesOneRowInTheMonth()
    {
        var repo = this.CreateRepositoryWithRollup();
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, "https://dev.azure.com/org");

        foreach (var externalUserId in new[] { "vss-guid-79", "vss-guid-79", "vss-guid-80" })
        {
            var job = MakeJob();
            await repo.AddAsync(job);
            await repo.UpdatePullRequestAuthorAsync(job.Id, new PullRequestAuthor(host, externalUserId));
            await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));
        }

        var recorded = await this._dbContext.LicensingAuthorActivity.AsNoTracking().ToListAsync();
        Assert.Equal(2, recorded.Count);
    }

    // The guard has to hold for a failure the database raises, not only for a store that refuses before it
    // reaches one. The rollup write runs outside a transaction, so a rejected statement leaves the connection
    // usable and the lease clear that follows the completion still runs on it.
    [Fact]
    public async Task SetResultAsync_WhenTheDatabaseRejectsTheRollupInsert_CompletesTheJobAndClearsTheLease()
    {
        var interceptor = new RetargetAuthorActivityInsertInterceptor();
        var interceptedOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var intercepted = new MeisterProPRDbContext(interceptedOptions);
        var repo = new JobRepository(
            intercepted,
            new TestDbContextFactory(interceptedOptions),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies,
            new AuthorActivityRecorder(
                new AuthorActivityRollupRepository(intercepted),
                new ConfiguredReviewerIdentityRepository(intercepted),
                MeisterDev.ProPR.TestSupport.LocalScmPolicies.Policies));

        var job = MakeJob();
        job.ApplyLease("replica-a", 1, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow);
        await repo.AddAsync(job);
        await repo.UpdatePullRequestAuthorAsync(
            job.Id,
            new PullRequestAuthor(
                new ProviderHostRef(ScmProvider.AzureDevOps, job.OrganizationUrl),
                "vss-guid-81"));

        await repo.SetResultAsync(job.Id, new ReviewResult("summary", []));
        this._dbContext.ChangeTracker.Clear();

        // Asserted first: without it an empty rollup and a cleared lease would also be what a completion that
        // never attempted the write looks like.
        Assert.Equal(1, interceptor.RetargetedStatements);

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseExpiresAt);
        Assert.Empty(await this._dbContext.LicensingAuthorActivity.AsNoTracking().ToListAsync());
    }

    private JobRepository CreateRepositoryWithRollup()
    {
        return new JobRepository(
            this._dbContext,
            new TestDbContextFactory(this.ContextOptions()),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies,
            new AuthorActivityRecorder(
                new AuthorActivityRollupRepository(this._dbContext),
                new ConfiguredReviewerIdentityRepository(this._dbContext),
                MeisterDev.ProPR.TestSupport.LocalScmPolicies.Policies));
    }

    private DbContextOptions<MeisterProPRDbContext> ContextOptions()
    {
        return new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
    }

    /// <summary>
    ///     Points the rollup insert at a table that does not exist, so PostgreSQL is the one that rejects it.
    /// </summary>
    /// <remarks>
    ///     A stub throwing before the statement reaches the database would say nothing about whether the
    ///     connection survives the rejection, and the writes that follow the completion run on that connection.
    /// </remarks>
    private sealed class RetargetAuthorActivityInsertInterceptor : DbCommandInterceptor
    {
        private const string RollupTable = "licensing_author_activity";

        private const string AbsentTable = "licensing_author_activity_absent";

        private int _retargetedStatements;

        /// <summary>How many statements were pointed at the absent table.</summary>
        public int RetargetedStatements => Volatile.Read(ref this._retargetedStatements);

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            this.Retarget(command);

            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            this.Retarget(command);

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Retarget(DbCommand command)
        {
            if (!command.CommandText.Contains(RollupTable, StringComparison.Ordinal))
            {
                return;
            }

            command.CommandText = command.CommandText.Replace(RollupTable, AbsentTable, StringComparison.Ordinal);
            Interlocked.Increment(ref this._retargetedStatements);
        }
    }

    [Fact]
    public async Task Add_WithSelectedProCursorSourceScope_PersistsAndHydratesSnapshot()
    {
        var sourceA = Guid.NewGuid();
        var sourceB = Guid.NewGuid();
        var job = MakeJob();
        this._dbContext.Clients.Add(
            new ClientRecord
            {
                Id = job.ClientId,
                TenantId = TenantCatalog.SystemTenantId,
                DisplayName = "Test Client",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        this._dbContext.ProCursorKnowledgeSources.AddRange(
            new ProCursorKnowledgeSource(
                sourceA,
                job.ClientId,
                "Source A",
                ProCursorSourceKind.Repository,
                job.OrganizationUrl,
                job.ProjectId,
                "repo-a",
                "main",
                null,
                true,
                "auto"),
            new ProCursorKnowledgeSource(
                sourceB,
                job.ClientId,
                "Source B",
                ProCursorSourceKind.Repository,
                job.OrganizationUrl,
                job.ProjectId,
                "repo-b",
                "main",
                null,
                true,
                "auto"));
        await this._dbContext.SaveChangesAsync();

        job.SetProCursorSourceScope(ProCursorSourceScopeMode.SelectedSources, [sourceA, sourceB, sourceA]);

        await this._repo.AddAsync(job);

        var fetched = this._repo.GetById(job.Id);

        Assert.NotNull(fetched);
        Assert.Equal(ProCursorSourceScopeMode.SelectedSources, fetched!.ProCursorSourceScopeMode);
        Assert.Equal([sourceA, sourceB], fetched.ProCursorSourceIds);
    }

    [Fact]
    public async Task FindActiveJob_ReturnsNullForCompletedJob()
    {
        // Completed jobs are terminal and must not be treated as active work.
        // Crawl dedup against same-iteration completed jobs is handled separately.
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var found = this._repo.FindActiveJob(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        Assert.Null(found);
    }

    [Fact]
    public async Task SetResultAsync_RecordsSoftCapMarker_WhileCompletingNormally()
    {
        // A per-increment soft-capped run finishes with a synthesis, so it completes normally; the breach is
        // recorded on the completed job so the UI can mark it soft-capped, distinct from a hard cut.
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(
            job.Id,
            new ReviewResult("summary", [])
            {
                BudgetSoftCapped = true,
                BudgetSoftCapThresholdUsd = 5m,
                BudgetSoftCapSpentUsd = 6m,
                BudgetSoftCapSkippedFilePaths = ["src/skipped.cs"],
            });

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal(JobStatus.Completed, stored!.Status);
        Assert.Equal(BudgetScopeKind.Increment, stored.BudgetBlockScope);
        Assert.Equal(BudgetCapKind.Soft, stored.BudgetBlockCapKind);
        Assert.Equal(5m, stored.BudgetBlockThresholdUsd);
        Assert.Equal(6m, stored.BudgetBlockSpentUsd);
    }

    [Fact]
    public async Task SetResultAsync_LeavesNoBudgetMarker_ForANormalCompletion()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var stored = this._repo.GetById(job.Id);
        Assert.NotNull(stored);
        Assert.Equal(JobStatus.Completed, stored!.Status);
        Assert.Null(stored.BudgetBlockScope);
    }

    [Fact]
    public async Task FindCompletedJob_ReturnsMostRecentCompletedJob()
    {
        var job1 = MakeJob(prId: 500, iterationId: 2);
        await this._repo.AddAsync(job1);
        await this._repo.TryTransitionAsync(job1.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job1.Id, new ReviewResult("summary 1", []));

        await Task.Delay(10);

        var job2 = MakeJob(
            job1.ClientId,
            job1.OrganizationUrl,
            job1.ProjectId,
            job1.RepositoryId,
            job1.PullRequestId,
            job1.IterationId);
        await this._repo.AddAsync(job2);
        await this._repo.TryTransitionAsync(job2.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job2.Id, new ReviewResult("summary 2", []));

        var found = this._repo.FindCompletedJob(
            job1.ClientId,
            job1.OrganizationUrl,
            job1.ProjectId,
            job1.RepositoryId,
            job1.PullRequestId,
            job1.IterationId);

        Assert.NotNull(found);
        Assert.Equal(job2.Id, found.Id);
    }

    [Fact]
    public async Task FindFailedJob_ReturnsFailedJob_AndIgnoresCompletedOrActiveJobs()
    {
        // Active job for a different iteration must be ignored.
        var activeJob = MakeJob(prId: 510, iterationId: 1);
        await this._repo.AddAsync(activeJob);

        // Completed job for the target iteration must not be returned by FindFailedJob.
        var completedJob = MakeJob(activeJob.ClientId, activeJob.OrganizationUrl, activeJob.ProjectId, activeJob.RepositoryId, 510, 3);
        await this._repo.AddAsync(completedJob);
        await this._repo.TryTransitionAsync(completedJob.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(completedJob.Id, new ReviewResult("done", []));

        // Failed job for the target iteration is the expected match.
        var failedJob = MakeJob(activeJob.ClientId, activeJob.OrganizationUrl, activeJob.ProjectId, activeJob.RepositoryId, 510, 3);
        await this._repo.AddAsync(failedJob);
        await this._repo.SetFailedAsync(failedJob.Id, "boom");

        var found = this._repo.FindFailedJob(
            activeJob.ClientId,
            activeJob.OrganizationUrl,
            activeJob.ProjectId,
            activeJob.RepositoryId,
            510,
            3);

        Assert.NotNull(found);
        Assert.Equal(failedJob.Id, found.Id);

        // No failed job for a different iteration.
        Assert.Null(this._repo.FindFailedJob(activeJob.ClientId, activeJob.OrganizationUrl, activeJob.ProjectId, activeJob.RepositoryId, 510, 99));
    }

    [Fact]
    public async Task GetCompletedJobWithFileResultsByStoredRevisionAsync_ReturnsMatchingCompletedJob()
    {
        var job = MakeJob(prId: 700, iterationId: 5);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"));
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", []));

        var storedRevisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);

        var found = await this._repo.GetCompletedJobWithFileResultsByStoredRevisionAsync(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            storedRevisionKey);

        Assert.NotNull(found);
        Assert.Equal(job.Id, found!.Id);
    }

    [Fact]
    public async Task GetCompletedJobWithFileResultsByStoredRevisionAsync_IgnoresFailedAndCancelledJobs()
    {
        var failedJob = MakeJob(prId: 701, iterationId: 5);
        failedJob.SetReviewRevision(new ReviewRevision("failed-head", "base-sha", null, "failed-head", "base-sha...failed-head"));
        await this._repo.AddAsync(failedJob);
        await this._repo.SetFailedAsync(failedJob.Id, "boom");

        var cancelledJob = MakeJob(failedJob.ClientId, failedJob.OrganizationUrl, failedJob.ProjectId, failedJob.RepositoryId, failedJob.PullRequestId, 6);
        cancelledJob.SetReviewRevision(new ReviewRevision("cancelled-head", "base-sha", null, "cancelled-head", "base-sha...cancelled-head"));
        await this._repo.AddAsync(cancelledJob);
        await this._repo.SetCancelledAsync(cancelledJob.Id);

        var found = await this._repo.GetCompletedJobWithFileResultsByStoredRevisionAsync(
            failedJob.ClientId,
            failedJob.OrganizationUrl,
            failedJob.ProjectId,
            failedJob.RepositoryId,
            failedJob.PullRequestId,
            "base-sha...cancelled-head");

        Assert.Null(found);
    }

    [Fact]
    public async Task GetBestTerminalJobWithFileResultsByStoredRevisionAsync_PrefersJobWithMoreReusableCompletedFiles()
    {
        var olderFailedJob = MakeJob(prId: 702, iterationId: 5);
        olderFailedJob.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"));
        await this._repo.AddAsync(olderFailedJob);
        await this._repo.SetFailedAsync(olderFailedJob.Id, "older boom");

        await this._repo.AddFileResultAsync(CreateCompletedFileResult(olderFailedJob.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(olderFailedJob.Id, "src/B.cs"));

        await Task.Delay(10);

        var newerCancelledJob = MakeJob(
            olderFailedJob.ClientId, olderFailedJob.OrganizationUrl, olderFailedJob.ProjectId, olderFailedJob.RepositoryId, olderFailedJob.PullRequestId, 6);
        newerCancelledJob.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"));
        await this._repo.AddAsync(newerCancelledJob);
        await this._repo.SetCancelledAsync(newerCancelledJob.Id);

        await this._repo.AddFileResultAsync(CreateCompletedFileResult(newerCancelledJob.Id, "src/A.cs"));

        var storedRevisionKey = ReviewRevisionKeys.GetStoredKey(olderFailedJob.ReviewRevisionReference, olderFailedJob.IterationId);

        var found = await this._repo.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
            olderFailedJob.ClientId,
            olderFailedJob.OrganizationUrl,
            olderFailedJob.ProjectId,
            olderFailedJob.RepositoryId,
            olderFailedJob.PullRequestId,
            storedRevisionKey);

        Assert.NotNull(found);
        Assert.Equal(olderFailedJob.Id, found!.Id);
    }

    // A stopped job used to be excluded from the baseline while restart also refused it, so an operator
    // stop stranded every file it had already paid for: the only way forward was a fresh push that
    // re-reviewed the lot.
    [Fact]
    public async Task GetBestTerminalJobWithFileResultsByStoredRevisionAsync_AcceptsAStoppedJobAsBaseline()
    {
        var stoppedJob = MakeJob(prId: 703, iterationId: 2);
        stoppedJob.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "head-sha", "base-sha...head-sha"));
        await this._repo.AddAsync(stoppedJob);
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(stoppedJob.Id, "src/A.cs"));
        await this._repo.SetStoppedAsync(stoppedJob.Id);

        var storedRevisionKey = ReviewRevisionKeys.GetStoredKey(
            stoppedJob.ReviewRevisionReference,
            stoppedJob.IterationId);

        var found = await this._repo.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
            stoppedJob.ClientId,
            stoppedJob.OrganizationUrl,
            stoppedJob.ProjectId,
            stoppedJob.RepositoryId,
            stoppedJob.PullRequestId,
            storedRevisionKey);

        Assert.NotNull(found);
        Assert.Equal(stoppedJob.Id, found!.Id);
        Assert.Single(found.FileReviewResults);
    }

    [Fact]
    public async Task GetPullRequestHistoryPageAsync_GroupsRunsByPullRequestAndPagesOverPullRequests()
    {
        var clientId = Guid.NewGuid();
        // Three pull requests, one of them reviewed twice, so paging over pull requests differs from
        // paging over runs.
        var prA1 = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9200, 1);
        var prA2 = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9200, 2);
        var prB = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9201, 1);
        var prC = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9202, 1);
        foreach (var job in new[] { prA1, prA2, prB, prC })
        {
            await this._repo.AddAsync(job);
        }

        var (total, page) = await this._repo.GetPullRequestHistoryPageAsync(2, 0, null, clientId);

        Assert.Equal(3, total);
        Assert.Equal(2, page.Count);
        Assert.All(page, g => Assert.Equal("repo", g.RepositoryId));

        var grouped = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, clientId);
        var twiceReviewed = Assert.Single(grouped.items, g => g.PullRequestId == 9200);
        Assert.Equal(2, twiceReviewed.Jobs.Count);
    }

    [Fact]
    public async Task GetPullRequestHistoryPageAsync_OrdersByMostRecentActivity()
    {
        var clientId = Guid.NewGuid();
        var older = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9210, 1);
        await this._repo.AddAsync(older);
        var newer = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9211, 1);
        await this._repo.AddAsync(newer);
        await this._repo.TryTransitionAsync(newer.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(newer.Id, new ReviewResult("done", []));

        var (_, page) = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, clientId);

        Assert.Equal(9211, page[0].PullRequestId);
    }

    [Fact]
    public async Task GetPullRequestHistoryPageAsync_RollsUpTokensAndCostAcrossRuns()
    {
        var clientId = Guid.NewGuid();
        var first = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9220, 1);
        first.AccumulateTokens(100, 10);
        var second = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9220, 2);
        second.AccumulateTokens(250, 25);
        await this._repo.AddAsync(first);
        await this._repo.AddAsync(second);

        var (_, page) = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, clientId);

        var group = Assert.Single(page);
        Assert.Equal(350, group.TotalInputTokens);
        Assert.Equal(35, group.TotalOutputTokens);
        // No run carried a price, so the pull request reads as unpriced rather than free.
        Assert.Null(group.TotalEstimatedCostUsd);
    }

    [Fact]
    public async Task GetPullRequestHistoryPageAsync_PutsRunningWorkFirstWithinAPullRequest()
    {
        var clientId = Guid.NewGuid();
        var finished = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9230, 1);
        await this._repo.AddAsync(finished);
        await this._repo.TryTransitionAsync(finished.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(finished.Id, new ReviewResult("done", []));

        var running = MakeJob(clientId, "https://dev.azure.com/org", "proj", "repo", 9230, 2);
        await this._repo.AddAsync(running);
        await this._repo.TryTransitionAsync(running.Id, JobStatus.Pending, JobStatus.Processing);

        var (_, page) = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, clientId);

        var group = Assert.Single(page);
        Assert.Equal(running.Id, group.Jobs[0].Id);
    }

    // A job has a protocol when the job page shows one: its own protocol rows, or for a file that it took over from an
    // earlier attempt, the pass of that attempt that the job page selects for the file. The history page and the flat
    // list give the answer of the reader of the PR view for the same cases.
    [Fact]
    public async Task GetPullRequestHistoryPageAsync_ReportsWhetherTheJobPageHasAProtocolOfAJob()
    {
        var clientId = Guid.NewGuid();
        var cases = InheritedProtocolCases.Create(at => new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 9235, 1)
            { SubmittedAt = at });
        this._dbContext.ReviewJobs.AddRange(cases.Jobs.Select(entry => entry.Job));
        await this._dbContext.SaveChangesAsync();
        this._dbContext.ChangeTracker.Clear();

        var (_, page) = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, clientId);
        var (_, list) = await this._repo.GetJobListPageAsync(20, 0, null, clientId);

        Assert.Equal(cases.Expected, Assert.Single(page).Jobs.ToDictionary(job => job.Id, job => job.HasProtocol));
        Assert.Equal(cases.Expected, list.ToDictionary(job => job.Id, job => job.HasProtocol));
    }

    [Fact]
    public async Task GetPullRequestHistoryPageAsync_ScopesToTheRequestedClient()
    {
        var mine = Guid.NewGuid();
        var theirs = Guid.NewGuid();
        await this._repo.AddAsync(MakeJob(mine, "https://dev.azure.com/org", "proj", "repo", 9240, 1));
        await this._repo.AddAsync(MakeJob(theirs, "https://dev.azure.com/org", "proj", "repo", 9241, 1));

        var (total, page) = await this._repo.GetPullRequestHistoryPageAsync(10, 0, null, mine);

        Assert.Equal(1, total);
        Assert.Equal(9240, Assert.Single(page).PullRequestId);
    }

    [Fact]
    public async Task AddFileResultAsync_RecordsTheReviewedCountOnTheJob()
    {
        var job = MakeJob(prId: 9100);
        await this._repo.AddAsync(job);

        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/B.cs"));

        var stored = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(2, stored.ReviewedFileCount);
    }

    [Fact]
    public async Task AddFileResultAsync_CountsOnlyFilesThatActuallyCompletedReview()
    {
        var job = MakeJob(prId: 9101);
        await this._repo.AddAsync(job);

        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/Reviewed.cs"));
        await this._repo.AddFileResultAsync(FailedFileResult(job.Id, "src/Failed.cs"));
        await this._repo.AddFileResultAsync(ExcludedFileResult(job.Id, "docs/Excluded.md"));

        var stored = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(1, stored.ReviewedFileCount);
    }

    [Fact]
    public async Task UpdateFileResultAsync_MovesTheCountWhenAFileReachesCompletion()
    {
        var job = MakeJob(prId: 9102);
        await this._repo.AddAsync(job);

        // A file result is written when review starts on it and written again when it finishes, so the
        // count has to follow the second write rather than the first.
        var pending = new ReviewFileResult(job.Id, "src/Pending.cs");
        await this._repo.AddFileResultAsync(pending);

        var beforeCompletion = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(0, beforeCompletion.ReviewedFileCount);

        pending.MarkCompleted("done", []);
        await this._repo.UpdateFileResultAsync(pending);

        this._dbContext.ChangeTracker.Clear();
        var afterCompletion = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(1, afterCompletion.ReviewedFileCount);
    }

    [Fact]
    public async Task GetJobListPageAsync_FallsBackToCountingWhenTheStoredCountIsAbsent()
    {
        // Jobs written before the count existed carry null, and the list still has to report their progress.
        var job = MakeJob(prId: 9103);
        await this._repo.AddAsync(job);
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/B.cs"));

        await this._dbContext.ReviewJobs
            .Where(j => j.Id == job.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.ReviewedFileCount, (int?)null));

        var (_, items) = await this._repo.GetJobListPageAsync(1000, 0, null, job.ClientId);

        var listed = Assert.Single(items, i => i.Id == job.Id);
        Assert.Equal(2, listed.FilesReviewed);
    }

    [Fact]
    public async Task GetJobListPageAsync_PrefersTheStoredCount()
    {
        var job = MakeJob(prId: 9104);
        await this._repo.AddAsync(job);
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/A.cs"));

        var (_, items) = await this._repo.GetJobListPageAsync(1000, 0, null, job.ClientId);

        var listed = Assert.Single(items, i => i.Id == job.Id);
        Assert.Equal(1, listed.FilesReviewed);
    }

    [Fact]
    public async Task GetLatestReusableTerminalJobAsync_ReturnsMostReusableTerminalAtDifferentRevision()
    {
        var currentJob = MakeJob(prId: 720, iterationId: 3);
        currentJob.SetReviewRevision(new ReviewRevision("cur-head", "base", null, "cur", "base...cur"));
        await this._repo.AddAsync(currentJob);

        var completed = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 720, 1);
        completed.SetReviewRevision(new ReviewRevision("old1-head", "base", null, "old1", "base...old1"));
        await this._repo.AddAsync(completed);
        await this._repo.SetResultAsync(completed.Id, new ReviewResult("summary", []));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(completed.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(completed.Id, "src/B.cs"));

        var failed = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 720, 2);
        failed.SetReviewRevision(new ReviewRevision("old2-head", "base", null, "old2", "base...old2"));
        await this._repo.AddAsync(failed);
        await this._repo.SetFailedAsync(failed.Id, "boom");
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(failed.Id, "src/A.cs"));

        var currentKey = ReviewRevisionKeys.GetStoredKey(currentJob.ReviewRevisionReference, currentJob.IterationId);

        var found = await this._repo.GetLatestReusableTerminalJobAsync(
            currentJob.ClientId,
            currentJob.OrganizationUrl,
            currentJob.ProjectId,
            currentJob.RepositoryId,
            currentJob.PullRequestId,
            currentJob.Id,
            currentKey);

        Assert.NotNull(found);
        Assert.Equal(completed.Id, found!.Id);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_JobStillRunningAtAnEarlierRevision_ReturnsThatRevision()
    {
        var running = MakeJob(prId: 730, iterationId: 1);
        running.SetReviewRevision(new ReviewRevision("first-head", "base", null, "first", "base...first"));
        await this._repo.AddAsync(running);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            running.ClientId,
            running.OrganizationUrl,
            running.ProjectId,
            running.RepositoryId,
            running.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("first", engaged!.StoredRevisionKey);
        Assert.Equal(1, engaged.IterationId);
        Assert.Equal("first-head", engaged.ReviewRevision?.HeadSha);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_NoJobForThePullRequest_ReturnsNull()
    {
        var otherPullRequest = MakeJob(prId: 732, iterationId: 1);
        otherPullRequest.SetReviewRevision(new ReviewRevision("other-head", "base", null, "other", "base...other"));
        await this._repo.AddAsync(otherPullRequest);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            otherPullRequest.ClientId,
            otherPullRequest.OrganizationUrl,
            otherPullRequest.ProjectId,
            otherPullRequest.RepositoryId,
            733);

        Assert.Null(engaged);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_JobBelongsToAnotherClient_ReturnsNull()
    {
        // Two clients configured against the same repository engage independently: one client's review must not
        // suppress the other client's first review of the same pull request.
        var otherClientsJob = MakeJob(prId: 733, iterationId: 1);
        otherClientsJob.SetReviewRevision(new ReviewRevision("their-head", "base", null, "theirs", "base...theirs"));
        await this._repo.AddAsync(otherClientsJob);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            Guid.NewGuid(),
            otherClientsJob.OrganizationUrl,
            otherClientsJob.ProjectId,
            otherClientsJob.RepositoryId,
            otherClientsJob.PullRequestId);

        Assert.Null(engaged);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_FailedJob_CountsAsEngagement()
    {
        // A review that failed still ran at its revision, so the pull request is not fresh ground.
        var failed = MakeJob(prId: 734, iterationId: 1);
        failed.SetReviewRevision(new ReviewRevision("failed-head", "base", null, "failed", "base...failed"));
        await this._repo.AddAsync(failed);
        await this._repo.SetFailedAsync(failed.Id, "boom");

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            failed.ClientId,
            failed.OrganizationUrl,
            failed.ProjectId,
            failed.RepositoryId,
            failed.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("failed", engaged!.StoredRevisionKey);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_CancelledJob_CountsAsEngagement()
    {
        // A cancelled review was halted deliberately, which is a decision about the revision rather than a reason
        // to review it again.
        var cancelled = MakeJob(prId: 737, iterationId: 2);
        cancelled.SetReviewRevision(new ReviewRevision("cancelled-head", "base", null, "cancelled", "base...cancelled"));
        await this._repo.AddAsync(cancelled);
        await this._repo.SetCancelledAsync(cancelled.Id);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            cancelled.ClientId,
            cancelled.OrganizationUrl,
            cancelled.ProjectId,
            cancelled.RepositoryId,
            cancelled.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("cancelled", engaged!.StoredRevisionKey);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_SeveralJobs_ReturnsTheMostRecentlySubmitted()
    {
        var earlier = MakeJob(prId: 738, iterationId: 1);
        earlier.SetReviewRevision(new ReviewRevision("earlier-head", "base", null, "earlier", "base...earlier"));
        await this._repo.AddAsync(earlier);
        await this._repo.SetResultAsync(earlier.Id, new ReviewResult("summary", []));

        await Task.Delay(10);

        var later = MakeJob(
            earlier.ClientId,
            earlier.OrganizationUrl,
            earlier.ProjectId,
            earlier.RepositoryId,
            earlier.PullRequestId,
            2);
        later.SetReviewRevision(new ReviewRevision("later-head", "base", null, "later", "base...later"));
        await this._repo.AddAsync(later);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            earlier.ClientId,
            earlier.OrganizationUrl,
            earlier.ProjectId,
            earlier.RepositoryId,
            earlier.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("later", engaged!.StoredRevisionKey);
        Assert.Equal(2, engaged.IterationId);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_OnlyJobIsHeldAtTheBudgetCap_ReturnsNull()
    {
        // A held job never ran, so it must not disable the pull request for good; once the cap frees, the next
        // push is reviewed.
        var held = MakeJob(prId: 735, iterationId: 1);
        held.SetReviewRevision(new ReviewRevision("held-head", "base", null, "held", "base...held"));
        await this._repo.AddAsync(held);
        await this._repo.SetBudgetHeldAsync(held.Id, BudgetScopeKind.ClientMonthly, BudgetCapKind.Soft, 10m, 12m);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            held.ClientId,
            held.OrganizationUrl,
            held.ProjectId,
            held.RepositoryId,
            held.PullRequestId);

        Assert.Null(engaged);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_OnlyJobWasCutAtTheBudgetCap_ReturnsNull()
    {
        // A job cut off when spending passed a hard cap produced no review either, and it is resumed by a
        // restart rather than by itself, so it must not stand as this client's engagement with the revision.
        var exceeded = MakeJob(prId: 739, iterationId: 1);
        exceeded.SetReviewRevision(new ReviewRevision("exceeded-head", "base", null, "exceeded", "base...exceeded"));
        await this._repo.AddAsync(exceeded);
        await this._repo.TryTransitionAsync(exceeded.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetBudgetExceededAsync(exceeded.Id, BudgetScopeKind.Increment, BudgetCapKind.Hard, 5m, 6m);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            exceeded.ClientId,
            exceeded.OrganizationUrl,
            exceeded.ProjectId,
            exceeded.RepositoryId,
            exceeded.PullRequestId);

        Assert.Null(engaged);
    }

    // A user stops the job in another scope while this scope still tracks it as processing, and the review of this
    // scope then ends with an error. The failure is not written over the stop.
    [Fact]
    public async Task SetFailedAsync_JobStoppedInAnotherScope_KeepsTheStop()
    {
        var job = MakeJob(prId: 742);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        Assert.Equal(JobStatus.Processing, this._repo.GetById(job.Id)!.Status);

        await using (var other = new MeisterProPRDbContext(this._options))
        {
            Assert.True(await this.Repository(other).SetStoppedAsync(job.Id));
        }

        Assert.Equal(JobStatus.Processing, this._repo.GetById(job.Id)!.Status);
        Assert.Equal(JobStatus.Stopped, await this._repo.GetStatusAsync(job.Id));

        await this._repo.SetFailedAsync(job.Id, "late failure");

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Stopped, stored.Status);
        Assert.NotEqual("late failure", stored.ErrorMessage);
    }

    // The worker of this scope still holds the job as executing when a user stops it through another scope. The
    // completion that the worker writes afterwards leaves the stop in place.

    // The completion was committed, and a later step of the publication failed, for example a protocol write. The failure
    // handling of the review then fails the job, and the stored completion stays, because the result is stored and the
    // comments are on the pull request.
    [Fact]
    public async Task SetFailedAsync_CompletedJob_KeepsTheCompletion()
    {
        var job = MakeJob(prId: 760);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        Assert.True(await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", [])));

        await this._repo.SetFailedAsync(job.Id, "late failure");

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Null(stored.ErrorMessage);
        Assert.Equal("summary", stored.ResultSummary);
    }

    // The user stopped the job on another instance after its publication mark, while the comments went out. The
    // completion that follows the publication finds the stop and is refused, and the job keeps the stop without a result.
    [Fact]
    public async Task SetResultAsync_PublishingJobStoppedInAnotherScope_RefusesTheCompletionAndKeepsTheStop()
    {
        var job = MakeJob(prId: 761);
        await this._repo.AddAsync(job);
        var leases = new ReviewJobLeaseStore(
            this._dbContext,
            this._repo,
            Microsoft.Extensions.Options.Options.Create(new ReviewLeaseOptions()),
            NullLogger<ReviewJobLeaseStore>.Instance);
        Assert.NotNull(await leases.TryClaimAsync(job.Id, "host-a", TimeSpan.FromMinutes(5)));
        Assert.True(await leases.TryMarkPublishingAsync(job.Id));
        await using (var other = new MeisterProPRDbContext(this._options))
        {
            Assert.True(await this.Repository(other).SetStoppedAsync(job.Id));
        }

        Assert.False(await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", [])));

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Stopped, stored.Status);
        Assert.Null(stored.ResultSummary);
        Assert.Null(stored.Result);
    }

    // A caller sharing the context left an edit on the tracked job, and saving it fails after the completion statement
    // ran. The statement and the save share one transaction, so the completion is rolled back: the job is still
    // executing with its lease, and the failure reaches the caller, which handles it as the failure of an executing job.
    [Fact]
    public async Task SetResultAsync_WhenThePendingSaveFails_RollsTheCompletionBack()
    {
        var job = MakeJob(prId: 762);
        await this._repo.AddAsync(job);
        var leases = new ReviewJobLeaseStore(
            this._dbContext,
            this._repo,
            Microsoft.Extensions.Options.Options.Create(new ReviewLeaseOptions()),
            NullLogger<ReviewJobLeaseStore>.Instance);
        Assert.NotNull(await leases.TryClaimAsync(job.Id, "host-a", TimeSpan.FromMinutes(5)));

        var interceptor = new ThrowingSaveInterceptor();
        var interceptedOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var interceptedContext = new MeisterProPRDbContext(interceptedOptions);
        var interceptedRepo = new JobRepository(
            interceptedContext,
            new TestDbContextFactory(interceptedOptions),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies);
        var tracked = interceptedRepo.GetById(job.Id)!;
        tracked.ErrorMessage = "an edit of the caller";
        interceptor.Armed = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => interceptedRepo.SetResultAsync(job.Id, new ReviewResult("summary", [])));

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Processing, stored.Status);
        Assert.Null(stored.ResultSummary);
        Assert.Equal("host-a", stored.LeaseOwner);
    }

    private sealed class ThrowingSaveInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (this.Armed)
            {
                throw new InvalidOperationException("The save failed in the test.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task SetResultAsync_JobStoppedInAnotherScope_KeepsTheStop()
    {
        var job = MakeJob(prId: 744);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        Assert.Equal(JobStatus.Processing, this._repo.GetById(job.Id)!.Status);

        await using (var other = new MeisterProPRDbContext(this._options))
        {
            Assert.True(await this.Repository(other).SetStoppedAsync(job.Id));
        }

        Assert.Equal(JobStatus.Processing, this._repo.GetById(job.Id)!.Status);

        Assert.False(await this._repo.SetResultAsync(job.Id, new ReviewResult("late result", [])));

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Stopped, stored.Status);
        Assert.Null(stored.Result);
        Assert.Null(stored.ResultSummary);
        Assert.Null(stored.UsageFinalizedAt);
    }

    [Fact]
    public async Task SetResultAsync_ExecutingJobWithALease_CompletesItClearsTheLeaseAndClosesItsProtocol()
    {
        var job = MakeJob(prId: 745);
        job.ApplyLease("replica-a", 1, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        var protocol = MakeProtocol(job.Id);
        this._dbContext.ReviewJobProtocols.Add(protocol);
        await this._dbContext.SaveChangesAsync();

        Assert.True(await this._repo.SetResultAsync(job.Id, new ReviewResult("summary", [])));

        // The job that this scope tracks holds the completion afterwards, so a later save on the context does not write
        // the earlier status back.
        var tracked = this._repo.GetById(job.Id)!;
        Assert.Equal(JobStatus.Completed, tracked.Status);
        Assert.Null(tracked.LeaseOwner);
        await this._dbContext.SaveChangesAsync();

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Equal("summary", stored.ResultSummary);
        Assert.NotNull(stored.CompletedAt);
        Assert.Null(stored.LeaseOwner);
        Assert.Null(stored.LeaseExpiresAt);
        Assert.NotNull(stored.UsageFinalizedAt);
        var storedProtocol = await verify.ReviewJobProtocols.AsNoTracking().SingleAsync(candidate => candidate.Id == protocol.Id);
        Assert.NotNull(storedProtocol.CompletedAt);
    }

    // A review that finds nothing to do deletes its job. When a user stopped the job through another scope after this
    // scope loaded it, the job and its stop stay.
    [Fact]
    public async Task DeleteAsync_JobStoppedInAnotherScope_KeepsTheJob()
    {
        var job = MakeJob(prId: 746);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        Assert.Equal(JobStatus.Processing, this._repo.GetById(job.Id)!.Status);

        await using (var other = new MeisterProPRDbContext(this._options))
        {
            Assert.True(await this.Repository(other).SetStoppedAsync(job.Id));
        }

        Assert.False(await this._repo.DeleteAsync(job.Id));

        await using var verify = new MeisterProPRDbContext(this._options);
        var stored = await verify.ReviewJobs.AsNoTracking().SingleAsync(candidate => candidate.Id == job.Id);
        Assert.Equal(JobStatus.Stopped, stored.Status);
    }

    [Fact]
    public async Task DeleteAsync_ExecutingJob_DeletesItWithItsProtocolsAndFileResults()
    {
        var job = MakeJob(prId: 747);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));
        this._dbContext.ReviewJobProtocols.Add(MakeProtocol(job.Id));
        await this._dbContext.SaveChangesAsync();
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(job.Id, "src/a.cs"));
        Assert.NotNull(this._repo.GetById(job.Id));
        await this._dbContext.ReviewFileResults.Where(result => result.JobId == job.Id).LoadAsync();
        Assert.Equal((true, true, true), this.TrackedRowsOf(job.Id));

        Assert.True(await this._repo.DeleteAsync(job.Id));

        // The context of this scope no longer tracks the deleted rows, so a later save does not try to update them.
        Assert.Equal((false, false, false), this.TrackedRowsOf(job.Id));
        await this._dbContext.SaveChangesAsync();
        await using var verify = new MeisterProPRDbContext(this._options);
        Assert.False(await verify.ReviewJobs.AnyAsync(candidate => candidate.Id == job.Id));
        Assert.False(await verify.ReviewJobProtocols.AnyAsync(candidate => candidate.JobId == job.Id));
        Assert.False(await verify.ReviewFileResults.AnyAsync(candidate => candidate.JobId == job.Id));
    }

    // Whether the context of this scope tracks the job, its protocols and its file results, in this order.
    private (bool Job, bool Protocols, bool FileResults) TrackedRowsOf(Guid jobId)
    {
        var tracker = this._dbContext.ChangeTracker;
        return (
            tracker.Entries<ReviewJob>().Any(entry => entry.Entity.Id == jobId),
            tracker.Entries<ReviewJobProtocol>().Any(entry => entry.Entity.JobId == jobId),
            tracker.Entries<ReviewFileResult>().Any(entry => entry.Entity.JobId == jobId));
    }

    // The stop read the job as active, and another worker completed it before the stop was stored. The completion stays.
    [Fact]
    public async Task SetStoppedAsync_JobCompletedInAnotherScope_ReturnsFalseAndKeepsTheCompletion()
    {
        var job = MakeJob(prId: 743);
        await this._repo.AddAsync(job);
        Assert.Equal(JobStatus.Pending, this._repo.GetById(job.Id)!.Status);

        await using (var other = new MeisterProPRDbContext(this._options))
        {
            await this.Repository(other).SetResultAsync(job.Id, new ReviewResult("summary", []));
        }

        Assert.False(await this._repo.SetStoppedAsync(job.Id));

        Assert.Equal(JobStatus.Completed, await this._repo.GetStatusAsync(job.Id));
    }

    [Fact]
    public async Task SetStoppedAsync_ActiveJob_StopsItAndUpdatesTheTrackedInstance()
    {
        var job = MakeJob(prId: 744);
        await this._repo.AddAsync(job);
        Assert.True(await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing));

        Assert.True(await this._repo.SetStoppedAsync(job.Id, "stopped by the execution authority"));

        var tracked = this._repo.GetById(job.Id)!;
        Assert.Equal(JobStatus.Stopped, tracked.Status);
        Assert.Equal("stopped by the execution authority", tracked.ErrorMessage);
        Assert.NotNull(tracked.CompletedAt);
        Assert.Equal(JobStatus.Stopped, await this._repo.GetStatusAsync(job.Id));
        Assert.False(await this._repo.SetStoppedAsync(job.Id));
    }

    [Fact]
    public async Task GetStatusAsync_UnknownJob_ReturnsNull()
    {
        Assert.Null(await this._repo.GetStatusAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_OnlyJobWasStopped_ReturnsNull()
    {
        // A stopped job reviewed nothing, so it must not stand as the first review of a client that reviews only the
        // first increment; otherwise that client would review no later push.
        var stopped = MakeJob(prId: 740, iterationId: 1);
        stopped.SetReviewRevision(new ReviewRevision("stopped-head", "base", null, "stopped", "base...stopped"));
        await this._repo.AddAsync(stopped);
        await this._repo.SetStoppedAsync(stopped.Id);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            stopped.ClientId,
            stopped.OrganizationUrl,
            stopped.ProjectId,
            stopped.RepositoryId,
            stopped.PullRequestId);

        Assert.Null(engaged);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_StoppedJobAfterACompletedOne_ReturnsTheCompletedRevision()
    {
        var completed = MakeJob(prId: 741, iterationId: 1);
        completed.SetReviewRevision(new ReviewRevision("completed-head", "base", null, "completed", "base...completed"));
        await this._repo.AddAsync(completed);
        await this._repo.SetResultAsync(completed.Id, new ReviewResult("summary", []));

        await Task.Delay(10);

        var stopped = MakeJob(completed.ClientId, completed.OrganizationUrl, completed.ProjectId, completed.RepositoryId, completed.PullRequestId, 2);
        stopped.SetReviewRevision(new ReviewRevision("stopped-head", "base", null, "stopped", "base...stopped"));
        await this._repo.AddAsync(stopped);
        await this._repo.SetStoppedAsync(stopped.Id);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            completed.ClientId,
            completed.OrganizationUrl,
            completed.ProjectId,
            completed.RepositoryId,
            completed.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("completed", engaged!.StoredRevisionKey);
    }

    [Fact]
    public async Task GetLatestEngagedRevisionAsync_JobWithoutARecordedRevision_FallsBackToTheIterationId()
    {
        var withoutRevision = MakeJob(prId: 736, iterationId: 9);
        await this._repo.AddAsync(withoutRevision);

        var engaged = await this._repo.GetLatestEngagedRevisionAsync(
            withoutRevision.ClientId,
            withoutRevision.OrganizationUrl,
            withoutRevision.ProjectId,
            withoutRevision.RepositoryId,
            withoutRevision.PullRequestId);

        Assert.NotNull(engaged);
        Assert.Equal("9", engaged!.StoredRevisionKey);
        Assert.Null(engaged.ReviewRevision);
        Assert.Equal(9, engaged.IterationId);
    }

    [Fact]
    public async Task GetLatestReusableTerminalJobAsync_ExcludesSameRevisionAndDeprioritizesCancelled()
    {
        var currentJob = MakeJob(prId: 721, iterationId: 5);
        currentJob.SetReviewRevision(new ReviewRevision("cur-head", "base", null, "cur", "base...cur"));
        await this._repo.AddAsync(currentJob);

        // Same revision key as the current job — must be excluded even though it has the most results.
        var sameRevision = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 721, 4);
        sameRevision.SetReviewRevision(new ReviewRevision("cur-head", "base", null, "cur", "base...cur"));
        await this._repo.AddAsync(sameRevision);
        await this._repo.SetResultAsync(sameRevision.Id, new ReviewResult("summary", []));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(sameRevision.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(sameRevision.Id, "src/B.cs"));

        // Abandoned-pull-request cancellation with more results — deprioritized below other terminal states.
        var cancelled = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 721, 2);
        cancelled.SetReviewRevision(new ReviewRevision("old2-head", "base", null, "old2", "base...old2"));
        await this._repo.AddAsync(cancelled);
        await this._repo.SetCancelledAsync(cancelled.Id);
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(cancelled.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(cancelled.Id, "src/B.cs"));

        // Failed with fewer results — still preferred over the abandoned cancellation.
        var failed = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 721, 3);
        failed.SetReviewRevision(new ReviewRevision("old3-head", "base", null, "old3", "base...old3"));
        await this._repo.AddAsync(failed);
        await this._repo.SetFailedAsync(failed.Id, "boom");
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(failed.Id, "src/A.cs"));

        var found = await this._repo.GetLatestReusableTerminalJobAsync(
            currentJob.ClientId,
            currentJob.OrganizationUrl,
            currentJob.ProjectId,
            currentJob.RepositoryId,
            currentJob.PullRequestId,
            currentJob.Id,
            "cur");

        Assert.NotNull(found);
        Assert.Equal(failed.Id, found!.Id);
    }

    [Fact]
    public async Task GetLatestReusableTerminalJobAsync_IncludesSupersededTerminalJob()
    {
        var currentJob = MakeJob(prId: 723, iterationId: 2);
        currentJob.SetReviewRevision(new ReviewRevision("cur-head", "base", null, "cur", "base...cur"));
        await this._repo.AddAsync(currentJob);

        var superseded = MakeJob(currentJob.ClientId, currentJob.OrganizationUrl, currentJob.ProjectId, currentJob.RepositoryId, 723, 1);
        superseded.SetReviewRevision(new ReviewRevision("old-head", "base", null, "old", "base...old"));
        await this._repo.AddAsync(superseded);
        await this._repo.TryTransitionAsync(superseded.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetSupersededAsync(superseded.Id);
        await this._repo.AddFileResultAsync(CreateCompletedFileResult(superseded.Id, "src/A.cs"));

        var found = await this._repo.GetLatestReusableTerminalJobAsync(
            currentJob.ClientId,
            currentJob.OrganizationUrl,
            currentJob.ProjectId,
            currentJob.RepositoryId,
            currentJob.PullRequestId,
            currentJob.Id,
            "cur");

        Assert.NotNull(found);
        Assert.Equal(superseded.Id, found!.Id);
        Assert.Equal(JobStatus.Superseded, found.Status);
    }

    [Fact]
    public async Task TryAddIfNoActiveDuplicateAsync_NewRevision_SupersedesActivePriorJob()
    {
        var priorJob = MakeJob(prId: 722, iterationId: 1);
        priorJob.SetReviewRevision(new ReviewRevision("old-head", "base", null, "old", "base...old"));
        await this._repo.AddAsync(priorJob);
        await this._repo.TryTransitionAsync(priorJob.Id, JobStatus.Pending, JobStatus.Processing);

        var newJob = MakeJob(priorJob.ClientId, priorJob.OrganizationUrl, priorJob.ProjectId, priorJob.RepositoryId, 722, 2);
        newJob.SetReviewRevision(new ReviewRevision("new-head", "base", null, "new", "base...new"));

        var result = await this._repo.TryAddIfNoActiveDuplicateAsync(newJob);

        Assert.True(result.WasAdded);
        Assert.Equal(1, result.CancelledSupersededJobCount);

        var reloaded = this._repo.GetById(priorJob.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(JobStatus.Superseded, reloaded!.Status);
    }

    [Fact]
    public async Task FindActiveJob_ReturnsNullForFailedJob()
    {
        // T039 / T009: Failed job should return null to allow retry
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetFailedAsync(job.Id, "test error");

        var found = this._repo.FindActiveJob(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        Assert.Null(found);
    }


    [Fact]
    public async Task FindActiveJob_ReturnsPendingJob()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var found = this._repo.FindActiveJob(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            job.IterationId);
        Assert.NotNull(found);
        Assert.Equal(job.Id, found.Id);
    }

    [Fact]
    public async Task TryAddIfNoActiveDuplicateAsync_WithMatchingRevision_ReturnsExistingDuplicate()
    {
        var job = MakeJob(prId: 42, iterationId: 11);
        job.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.com"), "repo", "acme", "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                42));
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"));
        await this._repo.AddAsync(job);

        var duplicate = MakeJob(job.ClientId, job.OrganizationUrl, job.ProjectId, job.RepositoryId, job.PullRequestId, 99);
        duplicate.SetProviderReviewContext(job.CodeReviewReference);
        duplicate.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"));

        var result = await this._repo.TryAddIfNoActiveDuplicateAsync(duplicate);

        Assert.False(result.WasAdded);
        Assert.NotNull(result.DuplicateJob);
        Assert.Equal(job.Id, result.DuplicateJob!.Id);
        Assert.Equal(0, result.CancelledSupersededJobCount);
        Assert.Equal(1, await this._dbContext.ReviewJobs.CountAsync());
    }

    [Fact]
    public async Task TryAddIfNoActiveDuplicateAsync_WithMatchingRevisionAndAlternateRepositoryIdShape_ReturnsExistingDuplicate()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var storedRepository = new RepositoryRef(host, "101", "acme", "acme/repo");
        var incomingRepository = new RepositoryRef(host, "acme/repo", "acme", "acme/repo");

        var job = MakeJob(prId: 42, iterationId: 11, repoId: storedRepository.ExternalRepositoryId, projectId: "acme");
        job.SetProviderReviewContext(new CodeReviewRef(storedRepository, CodeReviewPlatformKind.PullRequest, "42", 42));
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"));
        await this._repo.AddAsync(job);

        var duplicate = MakeJob(job.ClientId, job.OrganizationUrl, job.ProjectId, incomingRepository.ExternalRepositoryId, job.PullRequestId, 99);
        duplicate.SetProviderReviewContext(new CodeReviewRef(incomingRepository, CodeReviewPlatformKind.PullRequest, "42", 42));
        duplicate.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1"));

        var result = await this._repo.TryAddIfNoActiveDuplicateAsync(duplicate);

        Assert.False(result.WasAdded);
        Assert.NotNull(result.DuplicateJob);
        Assert.Equal(job.Id, result.DuplicateJob!.Id);
        Assert.Equal(1, await this._dbContext.ReviewJobs.CountAsync());
    }

    [Fact]
    public async Task TryAddIfNoActiveDuplicateAsync_WithSupersededRevision_CancelsOlderActiveJobAndAddsNewJob()
    {
        var older = MakeJob(prId: 42, iterationId: 10);
        older.SetProviderReviewContext(
            new CodeReviewRef(
                new RepositoryRef(new ProviderHostRef(ScmProvider.GitHub, "https://github.com"), "repo", "acme", "acme/repo"),
                CodeReviewPlatformKind.PullRequest,
                "42",
                42));
        older.SetReviewRevision(new ReviewRevision("old-head", "base-sha", "start-sha", "revision-0", "patch-0"));
        older.Status = JobStatus.Processing;
        await this._repo.AddAsync(older);

        var newer = MakeJob(older.ClientId, older.OrganizationUrl, older.ProjectId, older.RepositoryId, older.PullRequestId, 11);
        newer.SetProviderReviewContext(older.CodeReviewReference);
        newer.SetReviewRevision(new ReviewRevision("new-head", "base-sha", "start-sha", "revision-1", "patch-1"));

        var result = await this._repo.TryAddIfNoActiveDuplicateAsync(newer);

        Assert.True(result.WasAdded);
        Assert.Null(result.DuplicateJob);
        Assert.Equal(1, result.CancelledSupersededJobCount);

        var persistedOlder = await this._dbContext.ReviewJobs.FirstAsync(candidate => candidate.Id == older.Id);
        var persistedNewer = await this._dbContext.ReviewJobs.FirstAsync(candidate => candidate.Id == newer.Id);
        Assert.Equal(JobStatus.Superseded, persistedOlder.Status);
        Assert.Equal(JobStatus.Pending, persistedNewer.Status);
    }


    [Fact]
    public async Task GetAllForClient_ReturnsOnlyMatchingClientJobs()
    {
        var clientA = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        await this._repo.AddAsync(MakeJob(clientA, prId: 1));
        await this._repo.AddAsync(MakeJob(clientB, prId: 2));
        await this._repo.AddAsync(MakeJob(clientA, prId: 3));

        var result = this._repo.GetAllForClient(clientA);
        Assert.Equal(2, result.Count);
        Assert.All(result, j => Assert.Equal(clientA, j.ClientId));
    }

    [Fact]
    public async Task GetAllJobsAsync_Pagination_Works()
    {
        for (var i = 1; i <= 5; i++)
        {
            await this._repo.AddAsync(MakeJob(prId: i));
        }

        var (total, page1) = await this._repo.GetAllJobsAsync(2, 0, null);
        Assert.Equal(5, total);
        Assert.Equal(2, page1.Count);

        var (_, page2) = await this._repo.GetAllJobsAsync(2, 2, null);
        Assert.Equal(2, page2.Count);

        var (_, page3) = await this._repo.GetAllJobsAsync(2, 4, null);
        Assert.Single(page3);
    }


    [Fact]
    public async Task GetAllJobsAsync_ReturnsAllJobsNewestFirst()
    {
        var job1 = MakeJob(prId: 100);
        await this._repo.AddAsync(job1);
        // Brief delay to ensure job2 gets a strictly later SubmittedAt timestamp.
        await Task.Delay(10);
        var job2 = MakeJob(prId: 101);
        await this._repo.AddAsync(job2);

        var (total, items) = await this._repo.GetAllJobsAsync(100, 0, null);
        Assert.Equal(2, total);
        // newest first — job2 was added last
        Assert.Equal(job2.Id, items[0].Id);
    }

    [Fact]
    public async Task GetAllJobsAsync_StatusFilter_ReturnsOnlyMatchingJobs()
    {
        var pending = MakeJob(prId: 200);
        var processing = MakeJob(prId: 201);
        await this._repo.AddAsync(pending);
        await this._repo.AddAsync(processing);
        await this._repo.TryTransitionAsync(processing.Id, JobStatus.Pending, JobStatus.Processing);

        var (total, items) = await this._repo.GetAllJobsAsync(100, 0, JobStatus.Processing);
        Assert.Equal(1, total);
        Assert.Equal(processing.Id, items[0].Id);
    }

    [Fact]
    public void GetById_UnknownId_ReturnsNull()
    {
        var result = this._repo.GetById(Guid.NewGuid());
        Assert.Null(result);
    }


    [Fact]
    public async Task GetPendingJobs_OrderedOldestFirst()
    {
        var job1 = MakeJob(prId: 10);
        var job2 = MakeJob(prId: 20);
        await this._repo.AddAsync(job1);
        await this._repo.AddAsync(job2);

        var pending = this._repo.GetPendingJobs();
        Assert.Equal(2, pending.Count);
        // oldest first — job1 was added first so SubmittedAt is earlier
        Assert.Equal(job1.Id, pending[0].Id);
    }

    [Fact]
    public async Task GetProcessingJobsAsync_EmptyWhenNoneProcessing()
    {
        await this._repo.AddAsync(MakeJob(prId: 400));
        var result = await this._repo.GetProcessingJobsAsync();
        Assert.Empty(result);
    }


    [Fact]
    public async Task GetProcessingJobsAsync_ReturnsOnlyProcessingJobs()
    {
        var j1 = MakeJob(prId: 300);
        var j2 = MakeJob(prId: 301);
        await this._repo.AddAsync(j1);
        await this._repo.AddAsync(j2);
        await this._repo.TryTransitionAsync(j1.Id, JobStatus.Pending, JobStatus.Processing);

        var result = await this._repo.GetProcessingJobsAsync();
        Assert.Single(result);
        Assert.Equal(j1.Id, result[0].Id);
    }


    [Fact]
    public async Task SetFailed_TransitionsToFailed()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        await this._repo.SetFailedAsync(job.Id, "ADO API error");

        var fetched = this._repo.GetById(job.Id);
        Assert.Equal(JobStatus.Failed, fetched!.Status);
        Assert.Equal("ADO API error", fetched.ErrorMessage);
        Assert.NotNull(fetched.CompletedAt);
    }


    [Fact]
    public async Task SetResult_TransitionsToCompleted()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var result = new ReviewResult("Looks good", [new ReviewComment(null, null, CommentSeverity.Info, "No issues")]);
        await this._repo.SetResultAsync(job.Id, result);

        var fetched = this._repo.GetById(job.Id);
        Assert.Equal(JobStatus.Completed, fetched!.Status);
        Assert.NotNull(fetched.Result);
        Assert.Equal("Looks good", fetched.Result.Summary);
        Assert.NotNull(fetched.CompletedAt);
    }


    [Fact]
    public async Task TryTransition_PendingToProcessing_ReturnsTrue()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var result = await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        Assert.True(result);

        var fetched = this._repo.GetById(job.Id);
        Assert.Equal(JobStatus.Processing, fetched!.Status);
        Assert.NotNull(fetched.ProcessingStartedAt);
    }

    [Fact]
    public async Task TryTransition_WrongFromStatus_ReturnsFalse()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        // job is Pending; trying to transition from Processing should fail
        var result = await this._repo.TryTransitionAsync(job.Id, JobStatus.Processing, JobStatus.Completed);
        Assert.False(result);

        var fetched = this._repo.GetById(job.Id);
        Assert.Equal(JobStatus.Pending, fetched!.Status);
    }

    [Fact]
    public async Task TryTransition_ProcessingToPending_ClosesOnlyOpenProtocolsAsAbandoned()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);

        // Truncate to microsecond precision: PostgreSQL timestamptz stores microseconds, so a raw
        // DateTimeOffset (100 ns ticks) would not round-trip exactly and the "unchanged" assertion
        // below would fail on the lost sub-microsecond tick rather than on any real modification.
        var stampedAt = TruncateToMicroseconds(DateTimeOffset.UtcNow.AddMinutes(-5));
        var open1 = MakeProtocol(job.Id);
        var open2 = MakeProtocol(job.Id);
        var open3 = MakeProtocol(job.Id);
        var done1 = MakeProtocol(job.Id, stampedAt, "Completed");
        var done2 = MakeProtocol(job.Id, stampedAt, "Completed");
        this._dbContext.ReviewJobProtocols.AddRange(open1, open2, open3, done1, done2);
        await this._dbContext.SaveChangesAsync();
        // Detach so the bulk ExecuteUpdateAsync effect is observed via a fresh query, not the tracker.
        this._dbContext.ChangeTracker.Clear();

        var transitioned = await this._repo.TryTransitionAsync(job.Id, JobStatus.Processing, JobStatus.Pending);
        Assert.True(transitioned);

        var protocols = await this._dbContext.ReviewJobProtocols
            .AsNoTracking()
            .Where(p => p.JobId == job.Id)
            .ToListAsync();

        var openIds = new[] { open1.Id, open2.Id, open3.Id };
        foreach (var closed in protocols.Where(p => openIds.Contains(p.Id)))
        {
            Assert.NotNull(closed.CompletedAt);
            Assert.Equal("Abandoned", closed.Outcome);
        }

        var doneIds = new[] { done1.Id, done2.Id };
        foreach (var untouched in protocols.Where(p => doneIds.Contains(p.Id)))
        {
            Assert.Equal(stampedAt, untouched.CompletedAt);
            Assert.Equal("Completed", untouched.Outcome);
        }
    }

    [Fact]
    public async Task SetResult_ClosesOpenProtocolsAsAbandoned_AndCompletesJob()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);

        var open1 = MakeProtocol(job.Id);
        var open2 = MakeProtocol(job.Id);
        this._dbContext.ReviewJobProtocols.AddRange(open1, open2);
        await this._dbContext.SaveChangesAsync();
        this._dbContext.ChangeTracker.Clear();

        await this._repo.SetResultAsync(job.Id, new ReviewResult("done", []));

        var protocols = await this._dbContext.ReviewJobProtocols
            .AsNoTracking()
            .Where(p => p.JobId == job.Id)
            .ToListAsync();
        Assert.Equal(2, protocols.Count);
        Assert.All(
            protocols, p =>
            {
                Assert.NotNull(p.CompletedAt);
                Assert.Equal("Abandoned", p.Outcome);
            });

        var fetched = this._repo.GetById(job.Id);
        Assert.Equal(JobStatus.Completed, fetched!.Status);
    }

    [Fact]
    public async Task TryTransition_PendingToProcessing_DoesNotCloseProtocols()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var open1 = MakeProtocol(job.Id);
        this._dbContext.ReviewJobProtocols.Add(open1);
        await this._dbContext.SaveChangesAsync();
        this._dbContext.ChangeTracker.Clear();

        var transitioned = await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        Assert.True(transitioned);

        var protocol = await this._dbContext.ReviewJobProtocols
            .AsNoTracking()
            .SingleAsync(p => p.Id == open1.Id);
        Assert.Null(protocol.CompletedAt);
        Assert.Null(protocol.Outcome);
    }

    private static ReviewJobProtocol MakeProtocolWithTokens(Guid jobId, long inputTokens, long outputTokens)
    {
        return new ReviewJobProtocol
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            AttemptNumber = 1,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            Outcome = "Completed",
            TotalInputTokens = inputTokens,
            TotalOutputTokens = outputTokens,
        };
    }

    [Fact]
    public async Task GetJobListPageAsync_DoesNotMaterializeResultJson_AndSumsProtocolTokensInSql()
    {
        var job = MakeJob(prId: 900);
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("sql-summary", []));

        // Run the projection through a context that logs its SQL so we can assert what it touches.
        var sql = new List<string>();
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .LogTo(sql.Add, [RelationalEventId.CommandExecuted])
            .Options;
        await using var loggingContext = new MeisterProPRDbContext(options);
        var loggingRepo = new JobRepository(loggingContext, new TestDbContextFactory(options), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

        var (_, items) = await loggingRepo.GetJobListPageAsync(100, 0, null);

        Assert.NotEmpty(items);
        var combined = string.Join("\n", sql);
        // The blob (summary + every comment) must never be selected by the overview query.
        Assert.DoesNotContain("result_json", combined);
        // The summary comes from its own denormalized column instead.
        Assert.Contains("result_summary", combined);
        // Token totals are a correlated SUM subquery, not a protocol-entity include.
        Assert.Contains("SUM(", combined.ToUpperInvariant());
    }

    [Fact]
    public async Task GetJobListPageAsync_ProjectsWithoutTrackingEntities()
    {
        var job = MakeJob(prId: 901);
        await this._repo.AddAsync(job);
        this._dbContext.ChangeTracker.Clear();

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);

        Assert.NotEmpty(items);
        Assert.Empty(this._dbContext.ChangeTracker.Entries());
    }

    [Fact]
    public async Task GetJobListPageAsync_NullAggregateAndNoProtocols_ReturnsZeroTokensNotNull()
    {
        var job = MakeJob(prId: 902);
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("no-protocols", []));

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);
        var dto = items.Single(i => i.Id == job.Id);

        // SQL SUM over an empty set is null; the projection must coalesce to 0, matching the in-memory path.
        Assert.Equal(0L, dto.TotalInputTokens);
        Assert.Equal(0L, dto.TotalOutputTokens);
    }

    [Fact]
    public async Task GetJobListPageAsync_WithProtocolsAndNullAggregate_SumsProtocolTokens()
    {
        var job = MakeJob(prId: 903);
        await this._repo.AddAsync(job);
        this._dbContext.ReviewJobProtocols.AddRange(
            MakeProtocolWithTokens(job.Id, 100, 10),
            MakeProtocolWithTokens(job.Id, 200, 20));
        await this._dbContext.SaveChangesAsync();

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);
        var dto = items.Single(i => i.Id == job.Id);

        Assert.Equal(300L, dto.TotalInputTokens);
        Assert.Equal(30L, dto.TotalOutputTokens);
    }

    [Fact]
    public async Task GetJobListPageAsync_WithAggregateColumns_UsesAggregateOverProtocolSum()
    {
        var job = MakeJob(prId: 904);
        job.AccumulateTokens(1000, 500);
        await this._repo.AddAsync(job);
        // Protocols carry different token values; the aggregate columns must win.
        this._dbContext.ReviewJobProtocols.Add(MakeProtocolWithTokens(job.Id, 7, 7));
        await this._dbContext.SaveChangesAsync();

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);
        var dto = items.Single(i => i.Id == job.Id);

        Assert.Equal(1000L, dto.TotalInputTokens);
        Assert.Equal(500L, dto.TotalOutputTokens);
    }

    [Fact]
    public async Task GetJobListPageAsync_MatchesEntityPath_AcrossStates()
    {
        var completed = MakeJob(prId: 910);
        await this._repo.AddAsync(completed);
        await this._repo.TryTransitionAsync(completed.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(completed.Id, new ReviewResult("done well", []));

        var emptySummary = MakeJob(prId: 911);
        await this._repo.AddAsync(emptySummary);
        await this._repo.TryTransitionAsync(emptySummary.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(emptySummary.Id, new ReviewResult(string.Empty, []));

        var processing = MakeJob(prId: 912);
        await this._repo.AddAsync(processing);
        await this._repo.TryTransitionAsync(processing.Id, JobStatus.Pending, JobStatus.Processing);

        var failed = MakeJob(prId: 913);
        await this._repo.AddAsync(failed);
        await this._repo.SetFailedAsync(failed.Id, "kaboom");

        var (_, entities) = await this._repo.GetAllJobsAsync(100, 0, null);
        var (_, dtos) = await this._repo.GetJobListPageAsync(100, 0, null);

        // The projected DTO must carry byte-identical values to the full-entity path for every state.
        foreach (var entity in entities)
        {
            var dto = dtos.Single(d => d.Id == entity.Id);

            // The list carries a bounded excerpt of the summary rather than the whole text, plus a flag
            // saying whether one exists at all. Both have to agree with the full entity.
            var summary = entity.Result?.Summary;
            Assert.Equal(!string.IsNullOrEmpty(summary), dto.HasResultSummary);
            Assert.Equal(
                summary is { Length: > 200 } ? summary[..200] : summary,
                dto.ResultSummaryExcerpt);
            Assert.Equal(entity.ErrorMessage, dto.ErrorMessage);
            Assert.Equal(entity.Status, dto.Status);
            Assert.Equal(entity.OrganizationUrl, dto.OrganizationUrl);
            Assert.Equal(entity.PullRequestId, dto.PullRequestId);
            var expectedInput = entity.TotalInputTokensAggregated ?? entity.Protocols.Sum(p => p.TotalInputTokens) ?? 0;
            var expectedOutput = entity.TotalOutputTokensAggregated ?? entity.Protocols.Sum(p => p.TotalOutputTokens) ?? 0;
            Assert.Equal(expectedInput, dto.TotalInputTokens);
            Assert.Equal(expectedOutput, dto.TotalOutputTokens);
        }
    }

    [Fact]
    public async Task SetResultAsync_PopulatesResultSummary()
    {
        var job = MakeJob(prId: 920);
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("first run summary", []));

        var fetched = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal("first run summary", fetched.ResultSummary);
    }

    [Fact]
    public async Task SetResultAsync_Refinalize_UpdatesResultSummary()
    {
        // Restart and resume re-finalize the result through the same seam; the denormalized summary follows.
        var job = MakeJob(prId: 921);
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("initial", []));
        await this._repo.SetResultAsync(job.Id, new ReviewResult("after resume", []));

        var fetched = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal("after resume", fetched.ResultSummary);
    }

    // The completion writes the status and clears the lease in one statement. A process that stops before the
    // statement is committed leaves the job in the executing status with its expiry still recorded, and the expiry
    // sweep can take it back. A cleared lease without the completed status would hold a concurrency slot that the sweep
    // cannot select, because that sweep requires a recorded expiry.
    [Fact]
    public async Task SetResultAsync_WhenTheCompletionStatementFails_LeavesTheJobRecoverableByTheExpirySweep()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        var job = MakeJob(prId: 950);
        var waiting = MakeJob(prId: 951);
        await this._repo.AddAsync(job);
        await this._repo.AddAsync(waiting);

        var store = new ReviewJobLeaseStore(
            this._dbContext,
            this._repo,
            Microsoft.Extensions.Options.Options.Create(new ReviewLeaseOptions()),
            NullLogger<ReviewJobLeaseStore>.Instance);
        // The negative duration stamps an expiry that is already past, which is the row a host that stopped
        // renewing leaves behind. No test time is spent waiting for one to lapse.
        Assert.NotNull(await store.TryClaimAsync(job.Id, "host-a", TimeSpan.FromSeconds(-1)));

        // The interceptor stands in for a process that stops during the completion: the statement throws, so the
        // database stores nothing that the statement would have written.
        var interceptedOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(new ThrowingCompletionStatementInterceptor())
            .Options;
        await using var interceptedContext = new MeisterProPRDbContext(interceptedOptions);
        var interceptedRepo = new JobRepository(
            interceptedContext,
            new TestDbContextFactory(interceptedOptions),
            NullLogger<JobRepository>.Instance,
            LocalScmPolicies.Policies);

        await Assert.ThrowsAsync<InvalidOperationException>(() => interceptedRepo.SetResultAsync(job.Id, new ReviewResult("summary", [])));

        await using var readContext = new MeisterProPRDbContext(options);
        var stored = await readContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(JobStatus.Processing, stored.Status);
        Assert.NotNull(stored.LeaseExpiresAt);

        var expired = await store.GetExpiredLeasesAsync(10, TimeSpan.Zero, TimeSpan.FromMinutes(30));
        Assert.Single(expired);
        Assert.Equal(job.Id, expired[0].JobId);
        Assert.Equal(ReviewJobReclaimOutcome.Requeued, await store.TryReclaimAsync(expired[0], 3, 12));

        // The slot the interrupted job held is available again at the same ceiling.
        var claim = await store.TryClaimWithinProcessingCapAsync(waiting.Id, "host-b", TimeSpan.FromMinutes(2), 1);
        Assert.Equal(ReviewJobCappedClaimOutcome.Granted, claim.Outcome);
    }

    [Fact]
    public async Task SetResultAsync_WhenUsageMarkerFails_KeepsTheCompletedReview()
    {
        var job = MakeJob(prId: 952);
        await this._repo.AddAsync(job);
        var interceptor = new ThrowingUsageMarkerInterceptor();
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new MeisterProPRDbContext(options);
        var repository = new JobRepository(context, new TestDbContextFactory(options), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

        await repository.SetResultAsync(job.Id, new ReviewResult("completed", []));

        await using var readContext = new MeisterProPRDbContext(
            new DbContextOptionsBuilder<MeisterProPRDbContext>()
                .UseNpgsql(fixture.ConnectionString, o => o.UseVector()).Options);
        var stored = await readContext.ReviewJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id);
        Assert.True(interceptor.MarkerAttempted);
        Assert.Equal(JobStatus.Completed, stored.Status);
        Assert.Equal("completed", stored.Result?.Summary);
        Assert.Equal("completed", stored.ResultSummary);
        Assert.Null(stored.UsageFinalizedAt);
    }

    private sealed class ThrowingUsageMarkerInterceptor : DbCommandInterceptor
    {
        public bool MarkerAttempted { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("usage_finalized_at", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                this.MarkerAttempted = true;
                throw new InvalidOperationException("Usage marker persistence failed in the test.");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    ///     Fails the statement that writes the result of a job on the context it is attached to. Reads and other
    ///     statements run normally.
    /// </summary>
    private sealed class ThrowingCompletionStatementInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("result_json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The completion statement was stopped by the test interceptor.");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // ---- Progress metric: "X/Y files reviewed" ----

    private static ReviewFileResult ExcludedFileResult(Guid jobId, string path)
    {
        var result = new ReviewFileResult(jobId, path);
        result.MarkExcluded("*.md");
        return result;
    }

    private static ReviewFileResult FailedFileResult(Guid jobId, string path)
    {
        var result = new ReviewFileResult(jobId, path);
        result.MarkFailed("boom");
        return result;
    }

    private static ReviewFileResult CarriedForwardFileResult(Guid jobId, string path)
    {
        var prior = new ReviewFileResult(Guid.NewGuid(), path);
        prior.MarkCompleted("prior", []);
        return ReviewFileResult.CreateCarriedForward(jobId, prior);
    }

    private static ReviewFileResult ResumedFileResult(Guid jobId, string path)
    {
        var prior = new ReviewFileResult(Guid.NewGuid(), path);
        prior.MarkCompleted("prior", []);
        return ReviewFileResult.CreateResumed(jobId, prior);
    }

    private async Task SeedFileResultsAsync(params ReviewFileResult[] results)
    {
        this._dbContext.ReviewFileResults.AddRange(results);
        await this._dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task CountReviewedFilesAsync_CountsSuccessfulAndResumed_ExcludesExcludedFailedAndCarriedForward()
    {
        var job = MakeJob(prId: 940);
        await this._repo.AddAsync(job);
        await this.SeedFileResultsAsync(
            CreateCompletedFileResult(job.Id, "a.cs"),
            CreateCompletedFileResult(job.Id, "b.cs"),
            ResumedFileResult(job.Id, "c.cs"), // resumed same-revision file counts as reviewed
            CarriedForwardFileResult(job.Id, "d.cs"), // carried-forward does NOT (current-iteration semantics)
            ExcludedFileResult(job.Id, "e.md"), // excluded does NOT
            FailedFileResult(job.Id, "f.cs")); // failed does NOT

        var reviewed = await this._repo.CountReviewedFilesAsync(job.Id);

        Assert.Equal(3, reviewed);
    }

    [Fact]
    public async Task CountReviewedFilesAsync_IgnoresProtocolRows_SoMultiPassAndPrWideDoNotInflate()
    {
        // One reviewed file, but several protocol passes (baseline + multi-pass + pr-wide) — the counter
        // is over file-result rows only, so it stays at 1.
        var job = MakeJob(prId: 941);
        await this._repo.AddAsync(job);
        await this.SeedFileResultsAsync(CreateCompletedFileResult(job.Id, "a.cs"));
        this._dbContext.ReviewJobProtocols.AddRange(
            MakeProtocol(job.Id, DateTimeOffset.UtcNow, "Completed"),
            MakeProtocol(job.Id, DateTimeOffset.UtcNow, "Completed"),
            MakeProtocol(job.Id, DateTimeOffset.UtcNow, "Completed"));
        await this._dbContext.SaveChangesAsync();

        Assert.Equal(1, await this._repo.CountReviewedFilesAsync(job.Id));
    }

    [Fact]
    public async Task CountReviewedFilesAsync_UnknownJob_ReturnsZero()
    {
        Assert.Equal(0, await this._repo.CountReviewedFilesAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task UpdateInScopeChangedFileCountAsync_PersistsDenominator_AndClampsNegative()
    {
        var job = MakeJob(prId: 942);
        await this._repo.AddAsync(job);

        await this._repo.UpdateInScopeChangedFileCountAsync(job.Id, 40);
        Assert.Equal(40, this._repo.GetById(job.Id)!.InScopeChangedFileCount);

        await this._repo.UpdateInScopeChangedFileCountAsync(job.Id, -5);
        Assert.Equal(0, this._repo.GetById(job.Id)!.InScopeChangedFileCount);
    }

    [Fact]
    public async Task GetJobListPageAsync_ProjectsFilesReviewedAndInScope()
    {
        var job = MakeJob(prId: 943);
        await this._repo.AddAsync(job);
        await this._repo.UpdateInScopeChangedFileCountAsync(job.Id, 3);
        await this.SeedFileResultsAsync(
            CreateCompletedFileResult(job.Id, "a.cs"),
            CreateCompletedFileResult(job.Id, "b.cs"),
            FailedFileResult(job.Id, "c.cs"));

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);
        var dto = items.Single(i => i.Id == job.Id);

        Assert.Equal(2, dto.FilesReviewed);
        Assert.Equal(3, dto.FilesInScope);
    }

    [Fact]
    public async Task GetJobListPageAsync_FilesInScope_NullBeforeDispatchPlanning()
    {
        var job = MakeJob(prId: 944);
        await this._repo.AddAsync(job);

        var (_, items) = await this._repo.GetJobListPageAsync(100, 0, null);
        var dto = items.Single(i => i.Id == job.Id);

        Assert.Null(dto.FilesInScope);
        Assert.Equal(0, dto.FilesReviewed);
    }

    [Fact]
    public async Task BackfillSql_PopulatesResultSummaryFromPascalCaseSummaryKey()
    {
        var job = MakeJob(prId: 930);
        await this._repo.AddAsync(job);
        await this._repo.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);
        await this._repo.SetResultAsync(job.Id, new ReviewResult("backfill me", []));

        // Simulate a pre-migration row: result_json is set but result_summary is still null.
        await this._dbContext.Database.ExecuteSqlRawAsync("UPDATE review_jobs SET result_summary = NULL WHERE id = {0}", job.Id);

        // The migration backfill expression: stored JSONB uses the PascalCase 'Summary' key.
        await this._dbContext.Database.ExecuteSqlRawAsync("UPDATE review_jobs SET result_summary = result_json ->> 'Summary' WHERE result_json IS NOT NULL;");

        var fetched = await this._dbContext.ReviewJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal("backfill me", fetched.ResultSummary);
    }
}
