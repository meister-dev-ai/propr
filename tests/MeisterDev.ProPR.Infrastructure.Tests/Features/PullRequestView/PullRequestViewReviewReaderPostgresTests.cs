// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Data.Common;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

/// <summary>
///     The reads of the PR view against PostgreSQL: the review jobs, thread passes, contribution samples, coordinates and
///     watermarks of a pull request by its identity across clients, and the index sources of the clients that list its
///     repository. Every test works with its own host, so rows of other tests never match.
/// </summary>
[Collection("PostgresIntegration1")]
public sealed class PullRequestViewReviewReaderPostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private string _host = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._host = $"https://git-{Guid.NewGuid():N}.example.com";
        this._tenantId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Tenants.Add(
            new TenantRecord
            {
                Id = this._tenantId,
                Slug = $"tenant-{this._tenantId:N}",
                DisplayName = "Tenant",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Client A reviewed the pull request through a crawl configuration that spelled the project by its identifier and
    // the repository in upper case; client B through a job written before ProPR recorded the host, whose scope
    // coordinate lies on the host. Neither the spelling of the coordinates nor the missing host hides a job. Jobs of
    // another number, another host, another provider family or a client outside the set stay out, and so does a job
    // without host whose scope coordinate lies on another host.
    [Fact]
    public async Task ReadJobs_FindsTheJobsOfSeveralClientsByIdentity_AndPagesThroughThem()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var outsider = await this.SeedClientAsync("Outsider");
        var now = DateTimeOffset.UtcNow;
        var first = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-30));
        var second = await this.AddJobAsync(alpha, this._host.ToUpperInvariant() + "/", "8d5f1e0a-project-id", "ACME/SHOP", 42, now.AddMinutes(-20));
        var third = await this.AddJobAsync(beta, this._host, "Acme", "acme/shop", 42, now.AddMinutes(-10), withoutHost: true);
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 43, now);
        await this.AddJobAsync(alpha, "https://other.example.com", "acme", "acme/shop", 42, now);
        await this.AddJobAsync(beta, "https://other.example.com", "acme", "acme/shop", 42, now, withoutHost: true);
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now, ScmProvider.GitHub);
        await this.AddJobAsync(outsider, this._host, "acme", "acme/shop", 42, now);
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await this.Jobs(db).SetResultAsync(first, new ReviewResult("summary", []));
        }

        var reader = this.Reader();
        var firstPage = await reader.ReadJobsAsync([alpha, beta], this.Identity(), 0, 2, default);
        var secondPage = await reader.ReadJobsAsync([alpha, beta], this.Identity(), 2, 2, default);

        Assert.Equal(3, firstPage.Totals.Count);
        Assert.Equal(new[] { alpha, beta }.Order(), firstPage.Totals.ClientIds.Order());
        Assert.Equal(new[] { third, second }, firstPage.Page.Select(job => job.Summary.JobId));
        Assert.Equal(new[] { beta, alpha }, firstPage.Page.Select(job => job.ClientId));
        var last = Assert.Single(secondPage.Page);
        Assert.Equal(first, last.Summary.JobId);
        Assert.Equal(0, last.Summary.FindingCount);
        Assert.Equal(JobStatus.Completed, last.Summary.Status);
        Assert.Null(firstPage.Page[0].Summary.FindingCount);
        Assert.Empty((await reader.ReadJobsAsync([alpha, beta], this.Identity(), int.MaxValue, 100, default)).Page);

        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE review_jobs SET revision_head_sha = 'head-of-third' WHERE id = {third}");
        }

        Assert.Equal(["head-of-third", null], (await reader.ReadJobsAsync([alpha, beta], this.Identity(), 0, 2, default)).Page.Select(job => job.HeadSha));
    }

    // The totals are computed in the database over every job. Breakdown entries of the same category and model merge,
    // and a merge of priced and unpriced entries is approximate. A stored breakdown that is no array, an entry of another
    // shape, a number field of another type and an entry with a number that its field cannot hold fail neither the totals
    // nor the page.
    [Fact]
    public async Task ReadJobs_ComputesTheTotalsOverEveryJobInTheDatabase_AndSkipsBreakdownsOfAnotherShape()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        var priced = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-40));
        var unpriced = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-30));
        var objectBreakdown = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-20));
        var odd = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-10));
        var outOfRange = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-50));
        await this.SetUsageAsync(
            outOfRange, 0, 0,
            """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":9223372036854775808},{"ConnectionCategory":2,"ModelId":"model","TotalOutputTokens":-9223372036854775809},{"ConnectionCategory":1e40,"ModelId":"model","TotalInputTokens":1},{"ConnectionCategory":2,"ModelId":"model","EstimatedCostUsd":1e40},{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":1.5},{"ConnectionCategory":2.5,"ModelId":"model","TotalInputTokens":1}]""");
        await this.SetUsageAsync(
            priced, 100, 10, """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":100,"TotalOutputTokens":10,"EstimatedCostUsd":0.5}]""");
        await this.SetUsageAsync(
            unpriced, 70, 7,
            """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":50,"TotalOutputTokens":5},{"ConnectionCategory":0,"ModelId":"mini","TotalInputTokens":20,"TotalOutputTokens":2,"EstimatedCostUsd":0.1,"CostIsApproximate":true}]""");
        await this.SetUsageAsync(objectBreakdown, 5, 1, """{"ConnectionCategory":2}""");
        await this.SetUsageAsync(
            odd, 0, 0,
            """[{"ConnectionCategory":"High","ModelId":"model"},{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":"many"},"text"]""");

        var jobs = await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 2, default);

        Assert.Equal(5, jobs.Totals.Count);
        Assert.Equal(175, jobs.Totals.TotalInputTokens);
        Assert.Equal(18, jobs.Totals.TotalOutputTokens);
        Assert.Collection(
            jobs.Totals.Breakdown,
            low =>
            {
                Assert.Equal(
                    (AiConnectionModelCategory.LowEffort, "mini", 20L, 2L), (low.ConnectionCategory, low.ModelId, low.TotalInputTokens, low.TotalOutputTokens));
                Assert.Equal(0.1m, low.EstimatedCostUsd);
                Assert.True(low.CostIsApproximate);
            },
            high =>
            {
                Assert.Equal(
                    (AiConnectionModelCategory.HighEffort, "model", 150L, 15L),
                    (high.ConnectionCategory, high.ModelId, high.TotalInputTokens, high.TotalOutputTokens));
                Assert.Equal(0.5m, high.EstimatedCostUsd);
                Assert.True(high.CostIsApproximate);
            });
        Assert.Equal(new[] { odd, objectBreakdown }, jobs.Page.Select(job => job.Summary.JobId));
        Assert.All(jobs.Page, job => Assert.Empty(job.Summary.TokenBreakdown));
    }

    // Two logical models on the same model, and the same model used directly, stay three entries of the totals, each
    // with its own label. Entries of the same logical model merge across jobs.
    // The cost of a job is complete only when the tokens of its usable breakdown entries add up to the tokens it
    // recorded. A job without tokens leaves nothing out. A job with tokens and an empty breakdown, a job whose rejected
    // entry held part of its tokens, and a job whose breakdown covers 100 of its 1,000 input tokens each leave out spend.
    [Theory]
    [InlineData(70, 7, "[]")]
    [InlineData(
        150, 15,
        """[{"ConnectionCategory":0,"ModelId":"mini","TotalInputTokens":100,"TotalOutputTokens":10,"EstimatedCostUsd":0.1},{"ConnectionCategory":2.5,"ModelId":"mini","TotalInputTokens":50,"TotalOutputTokens":5}]""")]
    [InlineData(1000, 10, """[{"ConnectionCategory":0,"ModelId":"mini","TotalInputTokens":100,"TotalOutputTokens":10,"EstimatedCostUsd":0.1}]""")]
    public async Task ReadJobs_ReportsUsageMissingFromTheBreakdown_WhenTheUsableEntriesOfAJobCoverPartOfItsTokens(long input, long output, string breakdown)
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        var priced = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-30));
        var idle = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-20));
        await this.SetUsageAsync(
            priced, 100, 10, """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":100,"TotalOutputTokens":10,"EstimatedCostUsd":0.5}]""");
        await this.SetUsageAsync(idle, 0, 0, "[]");

        var exact = await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default);

        Assert.False(exact.Totals.UsageMissingFromBreakdown);
        Assert.False(Assert.Single(exact.Totals.Breakdown).CostIsApproximate);

        var partial = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-10));
        await this.SetUsageAsync(partial, input, output, breakdown);

        var incomplete = await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default);

        Assert.True(incomplete.Totals.UsageMissingFromBreakdown);
        Assert.Contains(incomplete.Totals.Breakdown, entry => entry.ModelId == "model" && entry.EstimatedCostUsd == 0.5m);
    }

    [Fact]
    public async Task ReadJobs_MergesTheBreakdownByLogicalModel_AndKeepsDirectUsageApart()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        var named = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-20));
        var mixed = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-10));
        await this.SetUsageAsync(
            named, 150, 15,
            """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":100,"TotalOutputTokens":10,"LogicalModelName":"reviewer"},{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":50,"TotalOutputTokens":5,"LogicalModelName":"verifier"}]""");
        await this.SetUsageAsync(
            mixed, 50, 5,
            """[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":20,"TotalOutputTokens":2},{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":30,"TotalOutputTokens":3,"LogicalModelName":"reviewer"}]""");

        var jobs = await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default);

        Assert.Equal(
            new[] { ("reviewer", 130L, 13L), ("verifier", 50L, 5L), ((string?)null, 20L, 2L) },
            jobs.Totals.Breakdown.Select(entry => (entry.LogicalModelName, entry.TotalInputTokens, entry.TotalOutputTokens)));
    }

    // The breakdown of the first job covers half of its tokens and the breakdown of the second job covers twice its
    // tokens, so the sums over both jobs are equal. The breakdown is inconsistent because the check runs per job.
    [Fact]
    public async Task ReadJobs_ReportsAnInconsistentBreakdown_WhenTheDifferencesOfTwoJobsCancelOut()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        var under = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-20));
        var over = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-10));
        await this.SetUsageAsync(under, 100, 10, Breakdown(50, 5));
        await this.SetUsageAsync(over, 50, 5, Breakdown(100, 10));

        var cancelling = await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default);

        Assert.Equal((150L, 15L), (cancelling.Totals.TotalInputTokens, cancelling.Totals.TotalOutputTokens));
        var entry = Assert.Single(cancelling.Totals.Breakdown);
        Assert.Equal((150L, 15L), (entry.TotalInputTokens, entry.TotalOutputTokens));
        Assert.False(cancelling.Totals.BreakdownConsistent);
        Assert.True(cancelling.Totals.UsageMissingFromBreakdown);

        await this.SetUsageAsync(under, 50, 5, Breakdown(50, 5));
        await this.SetUsageAsync(over, 100, 10, Breakdown(100, 10));

        Assert.True((await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default)).Totals.BreakdownConsistent);
    }

    // After every query of the reader, a second connection records more tokens and a matching breakdown for the job, as
    // a running review does. The job list, the totals, the breakdown and the page come from the snapshot of the first
    // query, so they agree with each other and with the usage before the first write.
    [Fact]
    public async Task ReadJobs_ReadsTheTotalsTheBreakdownAndThePageFromOneSnapshot()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var job = await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, DateTimeOffset.UtcNow);
        await this.SetUsageAsync(job, 100, 10, Breakdown(100, 10));
        var writer = new WriterAfterEachQuery(writes =>
        {
            var input = 100L * (writes + 1);
            var output = 10L * (writes + 1);
            var update = new NpgsqlCommand(
                "UPDATE review_jobs SET total_input_tokens_aggregated = @input, total_output_tokens_aggregated = @output, token_breakdown = @breakdown::jsonb WHERE id = @id");
            update.Parameters.AddWithValue("input", input);
            update.Parameters.AddWithValue("output", output);
            update.Parameters.AddWithValue("breakdown", Breakdown(input, output));
            update.Parameters.AddWithValue("id", job);
            return this.ExecuteAsync(update);
        });

        var jobs = await this.Reader(writer).ReadJobsAsync([alpha], this.Identity(), 0, 20, default);

        Assert.True(writer.Writes >= 3);
        Assert.Equal((100L, 10L), (jobs.Totals.TotalInputTokens, jobs.Totals.TotalOutputTokens));
        var entry = Assert.Single(jobs.Totals.Breakdown);
        Assert.Equal((100L, 10L), (entry.TotalInputTokens, entry.TotalOutputTokens));
        Assert.True(jobs.Totals.BreakdownConsistent);
        var summary = Assert.Single(jobs.Page).Summary;
        Assert.Equal((100L, 10L), (summary.TotalInputTokens, summary.TotalOutputTokens));
    }

    // After every query of the reader, a second connection records more spend for the pass, as a running pass does. The
    // count, the cost and the newest passes come from the snapshot of the first query, so the cost of the list agrees
    // with the total cost.
    [Fact]
    public async Task ReadThreadPasses_ReadsTheCountTheCostAndTheNewestPassesFromOneSnapshot()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var pass = await this.AddPassAsync(alpha, this._host, DateTimeOffset.UtcNow, 0.25m);
        var writer = new WriterAfterEachQuery(writes =>
        {
            var update = new NpgsqlCommand("UPDATE thread_pass_jobs SET total_estimated_cost_usd = @cost WHERE id = @id");
            update.Parameters.AddWithValue("cost", 0.25m * (writes + 1));
            update.Parameters.AddWithValue("id", pass);
            return this.ExecuteAsync(update);
        });

        var passes = await this.Reader(writer).ReadThreadPassesAsync([alpha], this.Identity(), 50, default);

        Assert.True(writer.Writes >= 2);
        Assert.Equal(1, passes.Total);
        Assert.Equal(0.25m, passes.TotalEstimatedCostUsd);
        Assert.Equal(0.25m, Assert.Single(passes.Newest).Summary.TotalEstimatedCostUsd);
    }

    // After the first query of the reader, a second connection records a new pass of the pull request, as a pass that
    // starts at that moment does. The count, the cost and the newest passes come from the snapshot of the first query, so
    // the list holds the passes that the count and the cost cover.
    [Fact]
    public async Task ReadThreadPasses_LeavesOutAPassThatStartsBetweenItsQueries()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var pass = await this.AddPassAsync(alpha, this._host, DateTimeOffset.UtcNow.AddMinutes(-5), 0.25m);
        var writer = new WriterAfterEachQuery(async writes =>
        {
            if (writes == 1)
            {
                await this.AddPassAsync(alpha, this._host, DateTimeOffset.UtcNow, 0.5m);
            }
        });

        var passes = await this.Reader(writer).ReadThreadPassesAsync([alpha], this.Identity(), 50, default);

        Assert.True(writer.Writes >= 2);
        Assert.Equal(1, passes.Total);
        Assert.Equal(0.25m, passes.TotalEstimatedCostUsd);
        Assert.Equal(pass, Assert.Single(passes.Newest).Summary.ThreadPassId);
    }

    // A job has a protocol when the job page shows one. The page shows the protocol rows of the job and, for a file that
    // the job took over from an earlier attempt, the pass of that attempt that it selects for the file. The cases cover a
    // matching pass, an earlier attempt without a matching pass and a chain of two resumes. The diagnostics reader, which
    // serves the job page, gives the same answer for every job.
    [Fact]
    public async Task ReadJobs_ReportsWhetherTheJobPageHasAProtocolOfAJob()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var context = new CodeReviewSourceContext(ScmProvider.Forgejo, this._host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, "42");
        var cases = InheritedProtocolCases.Create(at => new ReviewJob(context, Guid.NewGuid(), alpha, this._host, "acme", "acme/shop", 42, 1)
            { SubmittedAt = at });
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.ReviewJobs.AddRange(cases.Jobs.Select(entry => entry.Job));
            await db.SaveChangesAsync();
        }

        var jobs = (await this.Reader().ReadJobsAsync([alpha], this.Identity(), 0, 20, default)).Page;

        Assert.Equal(cases.Expected, jobs.ToDictionary(job => job.Summary.JobId, job => job.HasProtocol));
        await using var read = new MeisterProPRDbContext(this._dbOptions);
        var factory = new TestDbContextFactory(this._dbOptions);
        var diagnostics = new EfReviewDiagnosticsReader(
            new JobRepository(read, factory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies), factory);
        foreach (var (job, showsProtocol) in cases.Jobs)
        {
            Assert.Equal(showsProtocol, (await diagnostics.GetJobProtocolAsync(job.Id, includeEvents: false))!.Protocols.Count > 0);
        }
    }

    // A pass that evaluated a thread recorded a protocol row under its own identifier. A pass that failed before it
    // evaluated a thread recorded none.
    [Fact]
    public async Task ReadThreadPasses_ReportsWhetherAPassRecordedAProtocol()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        var evaluated = await this.AddPassAsync(alpha, this._host, now.AddMinutes(-10), 0.25m);
        var failedEarly = await this.AddPassAsync(alpha, this._host, now, null);
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.ReviewJobProtocols.Add(
                new ReviewJobProtocol { Id = Guid.NewGuid(), ThreadPassJobId = evaluated, AttemptNumber = 1, StartedAt = now.AddMinutes(-10) });
            await db.SaveChangesAsync();
        }

        var passes = (await this.Reader().ReadThreadPassesAsync([alpha], this.Identity(), 50, default)).Newest.ToDictionary(pass => pass.Summary.ThreadPassId);

        Assert.True(passes[evaluated].HasProtocol);
        Assert.False(passes[failedEarly].HasProtocol);
    }

    // The newer review of Alpha completed while the older one still runs, so Alpha has an active review. A review held by
    // a budget is active but waits for an administrator, so it does not count as running. The running review of Beta does
    // not count for Alpha. A running review of Gamma from before ProPR recorded the host of a job has a scope coordinate
    // on another host, so it belongs to another pull request, as for the stop of the reviews and the pull request list.
    [Fact]
    public async Task ReadReviewActivity_CoversEveryJobOfThePullRequestInTheClient()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var gamma = await this.SeedClientAsync("Gamma");
        var now = DateTimeOffset.UtcNow;
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "Acme", "Acme/Shop", 42, now.AddMinutes(-10)), "Processing", null);
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now), "Completed", "aaa111");
        await this.SetReviewAsync(await this.AddJobAsync(beta, this._host, "acme", "acme/shop", 42, now.AddMinutes(-5)), "BudgetHeld", null);
        await this.SetReviewAsync(await this.AddJobAsync(beta, this._host, "acme", "acme/shop", 42, now), "Completed", "aaa111");
        await this.SetReviewAsync(await this.AddJobAsync(gamma, this._host, "acme", "acme/shop", 42, now), "Completed", "aaa111");
        await this.SetReviewAsync(await this.AddJobAsync(gamma, this._host, "acme", "acme/shop", 43, now), "Processing", null);
        await this.SetReviewAsync(
            await this.AddJobAsync(gamma, "https://other.example.com/acme", "acme", "acme/shop", 42, now, withoutHost: true), "Processing", null);

        var reader = this.Reader();

        Assert.Equal(new PullRequestReviewActivity(true, true), await reader.ReadReviewActivityAsync(alpha, this.Identity(), null, default));
        Assert.Equal(new PullRequestReviewActivity(true, false), await reader.ReadReviewActivityAsync(beta, this.Identity(), null, default));
        Assert.Equal(PullRequestReviewActivity.None, await reader.ReadReviewActivityAsync(gamma, this.Identity(), null, default));
    }

    // Without an index source, the repository identifier of the PR view can be a bare repository name, which another
    // project on the host can hold as well. With the scope and project coordinates of the client, the activity counts the
    // job of the client's project that waits for budget and leaves out the running job of the other project. Without
    // them, the repository identifier names one repository, and both jobs count.
    [Fact]
    public async Task ReadReviewActivity_ComparesTheScopeAndProject_WhenTheRepositoryIdentifierCanBeABareName()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var now = DateTimeOffset.UtcNow;
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "Acme ", "acme/shop", 42, now), "BudgetHeld", null);
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "other", "acme/shop", 42, now), "Processing", null);

        var reader = this.Reader();

        Assert.Equal(
            new PullRequestReviewActivity(true, false),
            await reader.ReadReviewActivityAsync(alpha, this.Identity(), new PullRequestRepositoryScope(this._host + "/", "acme"), default));
        Assert.Equal(new PullRequestReviewActivity(true, true), await reader.ReadReviewActivityAsync(alpha, this.Identity(), null, default));
    }

    // The newest passes come with the count and the cost of every matching pass. A pass of a client outside the set
    // stays out, and so does a pass without host whose scope coordinate lies on another host.
    [Fact]
    public async Task ReadThreadPasses_ListsTheNewestPasses_AndCountsAndPricesEveryMatchingPass()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var now = DateTimeOffset.UtcNow;
        var oldest = await this.AddPassAsync(alpha, this._host, now.AddMinutes(-30), 0.25m);
        var unpriced = await this.AddPassAsync(alpha, this._host.ToUpperInvariant() + "/", now.AddMinutes(-20), null);
        var hostless = await this.AddPassAsync(alpha, this._host, now.AddMinutes(-10), 0.5m, withoutHost: true);
        var ofBeta = await this.AddPassAsync(beta, this._host, now, 2m);
        await this.AddPassAsync(alpha, "https://other.example.com", now, 4m, withoutHost: true);

        var both = await this.Reader().ReadThreadPassesAsync([alpha, beta], this.Identity(), 2, default);
        var onlyAlpha = await this.Reader().ReadThreadPassesAsync([alpha], this.Identity(), 50, default);

        Assert.Equal(new[] { ofBeta, hostless }, both.Newest.Select(pass => pass.Summary.ThreadPassId));
        Assert.Equal(4, both.Total);
        Assert.Equal(2.75m, both.TotalEstimatedCostUsd);
        Assert.True(both.CostIsApproximate);
        Assert.Equal(new[] { alpha, beta }.Order(), both.ClientIds.Order());
        Assert.Equal(new[] { hostless, unpriced, oldest }, onlyAlpha.Newest.Select(pass => pass.Summary.ThreadPassId));
        Assert.Equal(0.75m, onlyAlpha.TotalEstimatedCostUsd);
        Assert.Equal(new[] { alpha }, onlyAlpha.ClientIds);
    }

    // With a limit of one job, the older job of Alpha is left out, and the samples say so.
    [Fact]
    public async Task ReadContributionPayloads_ReadsTheSamplesOfTheNewestJobsOfTheClient_NewestJobFirst()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var now = DateTimeOffset.UtcNow;
        await this.AddJobWithSamplesAsync(alpha, now.AddMinutes(-20), "older");
        await this.AddJobWithSamplesAsync(alpha, now.AddMinutes(-10), "newer");
        await this.AddJobWithSamplesAsync(beta, now, "of beta");

        var payloads = await this.Reader().ReadContributionPayloadsAsync(alpha, this.Identity(), 20, default);
        var newestOnly = await this.Reader().ReadContributionPayloadsAsync(alpha, this.Identity(), 1, default);

        Assert.Equal(new[] { "newer", "older" }, payloads.Payloads);
        Assert.False(payloads.JobsLeftOut);
        Assert.Equal(new[] { "newer" }, newestOnly.Payloads);
        Assert.True(newestOnly.JobsLeftOut);
    }

    [Fact]
    public async Task ReadJobCoordinates_ReturnsEveryDistinctSpellingOfTheJobsOfTheClient()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var now = DateTimeOffset.UtcNow;
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-3));
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-2));
        await this.AddJobAsync(alpha, this._host + "/", "Acme", "Acme/Shop", 42, now.AddMinutes(-1));
        await this.AddJobAsync(beta, this._host, "beta-project", "acme/shop", 42, now);

        var coordinates = await this.Reader().ReadJobCoordinatesAsync(alpha, this.Identity(), default);

        Assert.Equal(2, coordinates.Count);
        Assert.Contains(new PrCoordinates(this._host, "acme", "acme/shop"), coordinates);
        Assert.Contains(new PrCoordinates(this._host + "/", "Acme", "Acme/Shop"), coordinates);
    }

    // A comparison of the PR view takes the head commit of a completed review of the client. Jobs that did not complete,
    // jobs without a head commit and jobs of another client are left out, and the newest head comes first.
    [Fact]
    public async Task ReadReviewedHeads_ListsTheHeadsOfTheCompletedJobsOfTheClient_NewestFirst()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var now = DateTimeOffset.UtcNow;
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-4)), "Completed", "AAA111");
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-3)), "Completed", "bbb222");
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-2)), "Failed", "ccc333");
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-1)), "Completed", null);
        await this.SetReviewAsync(await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now), "Completed", "aaa111");
        await this.SetReviewAsync(await this.AddJobAsync(beta, this._host, "acme", "acme/shop", 42, now), "Completed", "ddd444");

        var heads = await this.Reader().ReadReviewedHeadsAsync(alpha, this.Identity(), default);

        Assert.Equal(new[] { "aaa111", "bbb222" }, heads);
    }

    // The watermark is looked up under every given spelling, compared exactly; the one that changed last counts.
    [Fact]
    public async Task ReadWatermark_ReadsTheNewestWatermarkUnderTheGivenCoordinates()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var detectedAt = DateTimeOffset.Parse("2026-11-30T12:00:00+00:00");
        await this.AddScanAsync(alpha, this._host, "acme", "older", DateTimeOffset.UtcNow.AddHours(-2), detectedAt);
        await this.AddScanAsync(alpha, this._host + "/", "Acme", "newer", DateTimeOffset.UtcNow.AddHours(-1), detectedAt);
        await this.AddScanAsync(beta, this._host, "acme", "of beta", DateTimeOffset.UtcNow, detectedAt);
        var reader = this.Reader();

        var both = await reader.ReadWatermarkAsync(
            alpha, [new PrCoordinates(this._host, "acme", "acme/shop"), new PrCoordinates(this._host + "/", "Acme", "acme/shop")], 42, default);
        var index = await reader.ReadWatermarkAsync(alpha, [new PrCoordinates(this._host, "acme", "acme/shop")], 42, default);
        var otherCase = await reader.ReadWatermarkAsync(alpha, [new PrCoordinates(this._host, "ACME", "acme/shop")], 42, default);

        Assert.Equal(new PrReviewWatermark("newer", "reviewed", detectedAt), both);
        Assert.Equal("older", index?.PendingReviewRevisionKey);
        Assert.Null(otherCase);
    }

    [Fact]
    public async Task GetLatestJobs_ReturnsTheNewestJobOfEachClient_WithItsCoordinates()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var now = DateTimeOffset.UtcNow;
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, now.AddMinutes(-30));
        var newest = await this.AddJobAsync(alpha, this._host, "Acme", "Acme/Shop", 42, now.AddMinutes(-5));
        var onlyOfBeta = await this.AddJobAsync(beta, this._host, "acme", "acme/shop", 42, now.AddMinutes(-20), withoutHost: true);

        var latest = await this.Reader().GetLatestJobsAsync([alpha, beta], this.Identity(), default);

        Assert.Equal(2, latest.Count);
        var ofAlpha = latest.Single(job => job.ClientId == alpha);
        Assert.Equal(newest, ofAlpha.JobId);
        Assert.Equal(("Acme", "Acme/Shop"), (ofAlpha.ProviderProjectKey, ofAlpha.RepositoryId));
        Assert.Equal("Discount codes", ofAlpha.Title);
        Assert.Equal(onlyOfBeta, latest.Single(job => job.ClientId == beta).JobId);
    }

    [Fact]
    public async Task FindLegacyJob_ComparesTheCoordinatesWithoutCase_AndReportsTheHostTheJobRecorded()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        await this.AddJobAsync(alpha, this._host, "Acme", "Acme/Shop", 42, DateTimeOffset.UtcNow);

        var found = await this.Reader().FindLegacyJobAsync(alpha, this._host.ToUpperInvariant() + "/", "ACME", "acme/shop", 42, default);
        var missing = await this.Reader().FindLegacyJobAsync(alpha, this._host, "other", "acme/shop", 42, default);

        Assert.NotNull(found);
        Assert.Equal(ScmProvider.Forgejo, found.Provider);
        Assert.Equal(this._host, found.HostBaseUrl);
        Assert.Equal("Acme/Shop", found.RepositoryId);
        Assert.Null(missing);
    }

    [Fact]
    public async Task ReadContributionPayloads_ReadsNothing_ForJobsWithoutProtocol()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        await this.AddJobAsync(alpha, this._host, "acme", "acme/shop", 42, DateTimeOffset.UtcNow);

        Assert.Empty((await this.Reader().ReadContributionPayloadsAsync(alpha, this.Identity(), 20, default)).Payloads);
        Assert.Empty((await this.Reader().ReadThreadPassesAsync([alpha], this.Identity(), 50, default)).Newest);
    }

    // The index stored the host of one source with a trailing slash and in upper case. A source that lists the
    // repository without the pull request still shows that its client reaches the repository.
    [Fact]
    public async Task FindPullRequest_ReadsTheSourcesOfTheClients_WithTheStoredPullRequest()
    {
        var alpha = await this.SeedClientAsync("Alpha");
        var beta = await this.SeedClientAsync("Beta");
        var outsider = await this.SeedClientAsync("Outsider");
        var alphaSource = await this.AddSourceAsync(alpha, this._host.ToUpperInvariant() + "/", "ACME/SHOP", withEntry: true);
        var betaSource = await this.AddSourceAsync(beta, this._host, "acme/shop", withEntry: false);
        await this.AddSourceAsync(outsider, this._host, "acme/shop", withEntry: true);

        var matches = await new PullRequestIndexStore(new TestDbContextFactory(this._dbOptions))
            .FindPullRequestAsync([alpha, beta], ScmProvider.Forgejo, this._host, "acme/shop", 42, default);

        Assert.Equal(2, matches.Count);
        var ofAlpha = matches.Single(match => match.Source.Id == alphaSource);
        Assert.Equal("Discount codes", ofAlpha.Entry?.Item.Title);
        Assert.Null(matches.Single(match => match.Source.Id == betaSource).Entry);
    }

    private PullRequestIdentity Identity() => new(ScmProvider.Forgejo, this._host, "acme/shop", 42);

    private EfPullRequestViewReviewReader Reader() => new(new TestDbContextFactory(this._dbOptions));

    // A reader whose queries the interceptor observes.
    private EfPullRequestViewReviewReader Reader(IInterceptor interceptor) =>
        new(
            new TestDbContextFactory(
                new DbContextOptionsBuilder<MeisterProPRDbContext>()
                    .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
                    .AddInterceptors(interceptor)
                    .Options));

    private JobRepository Jobs(MeisterProPRDbContext db) =>
        new(db, new TestDbContextFactory(this._dbOptions), NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);

    private async Task<Guid> AddJobAsync(
        Guid clientId,
        string host,
        string project,
        string repository,
        int number,
        DateTimeOffset submittedAt,
        ScmProvider provider = ScmProvider.Forgejo,
        bool withoutHost = false)
    {
        var context = new CodeReviewSourceContext(provider, host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, number.ToString());
        var job = new ReviewJob(context, Guid.NewGuid(), clientId, host, project, repository, number, 1) { SubmittedAt = submittedAt };
        job.SetPrContext("Discount codes", "shop", "feature/discount-codes", "main");
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await this.Jobs(db).AddAsync(job);
        if (withoutHost)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE review_jobs SET host_base_url = NULL WHERE id = {job.Id}");
        }

        return job.Id;
    }

    private async Task SetReviewAsync(Guid jobId, string status, string? headSha)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await db.Database.ExecuteSqlAsync($"UPDATE review_jobs SET status = {status}, revision_head_sha = {headSha} WHERE id = {jobId}");
    }

    private async Task SetUsageAsync(Guid jobId, long input, long output, string breakdown)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE review_jobs SET total_input_tokens_aggregated = {input}, total_output_tokens_aggregated = {output}, token_breakdown = {breakdown}::jsonb WHERE id = {jobId}");
    }

    private async Task<Guid> AddPassAsync(Guid clientId, string host, DateTimeOffset createdAt, decimal? cost, bool withoutHost = false)
    {
        var context = new CodeReviewSourceContext(ScmProvider.Forgejo, host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, "42");
        var pass = new ThreadPassJob(context, Guid.NewGuid(), clientId, host, "acme", "acme/shop", 42, 1, "head", Guid.NewGuid().ToString())
        {
            Status = ThreadPassJobStatus.Completed,
            CreatedAt = createdAt,
        };
        pass.AccumulateSpend(100, 10, cost);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ThreadPassJobs.Add(pass);
        await db.SaveChangesAsync();
        if (withoutHost)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE thread_pass_jobs SET host_base_url = NULL WHERE id = {pass.Id}");
        }

        return pass.Id;
    }

    private static string Breakdown(long input, long output) =>
        $$"""[{"ConnectionCategory":2,"ModelId":"model","TotalInputTokens":{{input}},"TotalOutputTokens":{{output}}}]""";


    private async Task AddJobWithSamplesAsync(Guid clientId, DateTimeOffset submittedAt, string sample)
    {
        var context = new CodeReviewSourceContext(ScmProvider.Forgejo, this._host, "acme", "acme/shop", CodeReviewPlatformKind.PullRequest, "42");
        var job = new ReviewJob(context, Guid.NewGuid(), clientId, this._host, "acme", "acme/shop", 42, 1) { SubmittedAt = submittedAt };
        var protocol = new ReviewJobProtocol { Id = Guid.NewGuid(), JobId = job.Id, AttemptNumber = 1, StartedAt = submittedAt };
        protocol.Events.Add(
            new ProtocolEvent
            {
                Id = Guid.NewGuid(), ProtocolId = protocol.Id, Name = "memory_reconsideration_completed", InputTextSample = sample,
                OccurredAt = submittedAt,
            });
        protocol.Events.Add(
            new ProtocolEvent { Id = Guid.NewGuid(), ProtocolId = protocol.Id, Name = "ai_call", InputTextSample = "unrelated", OccurredAt = submittedAt });
        job.Protocols.Add(protocol);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ReviewJobs.Add(job);
        await db.SaveChangesAsync();
    }

    private async Task AddScanAsync(Guid clientId, string scope, string project, string pending, DateTimeOffset updatedAt, DateTimeOffset detectedAt)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ReviewPrScans.Add(
            new ReviewPrScan(Guid.NewGuid(), clientId, scope, project, "acme/shop", 42, "reviewed")
            {
                PendingReviewRevisionKey = pending, PendingReviewDetectedAt = detectedAt, UpdatedAt = updatedAt,
            });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> AddSourceAsync(Guid clientId, string host, string repositoryId, bool withEntry)
    {
        var sourceId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var connectionId = await db.ClientScmConnections.Where(connection => connection.ClientId == clientId).Select(connection => connection.Id).SingleAsync();
        db.PullRequestIndexSources.Add(
            new PullRequestIndexSourceRecord
            {
                Id = sourceId,
                ClientId = clientId,
                ConnectionId = connectionId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = host,
                ProviderScopePath = host,
                ProviderProjectKey = "acme",
                RepositoryId = repositoryId,
                RepositoryOwner = "acme",
                RepositoryPath = "acme/shop",
                RepositoryName = "shop",
                OwnerDisplayName = "acme",
                DisplayPath = "acme/shop",
                NextRefreshAt = DateTimeOffset.UtcNow.AddMinutes(5),
            });
        if (withEntry)
        {
            db.PullRequestIndexEntries.Add(
                new PullRequestIndexEntryRecord
                {
                    SourceId = sourceId,
                    Number = 42,
                    ExternalId = "42",
                    Title = "Discount codes",
                    State = CodeReviewState.Open,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
        }

        await db.SaveChangesAsync();
        return sourceId;
    }

    // Writes after every query of the reader, outside the transaction of the reader. The write receives its number. Each
    // write commits before the next query of the reader starts.
    private sealed class WriterAfterEachQuery(Func<int, Task> write) : DbCommandInterceptor
    {
        public int Writes { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await this.WriteAsync();
            return result;
        }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            this.WriteAsync().GetAwaiter().GetResult();
            return result;
        }

        private Task WriteAsync()
        {
            this.Writes++;
            return write(this.Writes);
        }
    }

    // Runs a statement through its own connection, outside the transaction of a reader.
    private async Task ExecuteAsync(NpgsqlCommand statement)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (statement)
        {
            statement.Connection = connection;
            await statement.ExecuteNonQueryAsync();
        }
    }

    private async Task<Guid> SeedClientAsync(string name)
    {
        var clientId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Clients.Add(new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = name, IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = Guid.NewGuid(),
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = this._host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Forgejo",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return clientId;
    }
}
