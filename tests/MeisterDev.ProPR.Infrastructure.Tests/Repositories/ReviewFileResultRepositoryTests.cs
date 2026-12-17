// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using FactAttribute = Xunit.SkippableFactAttribute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

/// <summary>
///     Integration tests for <see cref="ReviewFileResult" /> CRUD via <see cref="JobRepository" />
///     against a real PostgreSQL instance (Testcontainers).
/// </summary>
[Collection("PostgresIntegration1")]
public sealed class ReviewFileResultRepositoryTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private MeisterProPRDbContext _dbContext = null!;
    private JobRepository _repo = null!;

    public async Task DisposeAsync()
    {
        if (this._dbContext is not null)
        {
            await this._dbContext.DisposeAsync();
        }
    }

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();

        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._dbContext = new MeisterProPRDbContext(options);
        await this._dbContext.ReviewJobs.ExecuteDeleteAsync();
        var contextFactory = new TestDbContextFactory(options);
        this._repo = new JobRepository(this._dbContext, contextFactory, NullLogger<JobRepository>.Instance, LocalScmPolicies.Policies);
    }

    private static ReviewJob MakeJob()
    {
        return new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 1, 1);
    }

    [Fact]
    public async Task CompletedCheckpoint_RoundTripsWithheldEvidenceThroughPostgres()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);
        var result = new ReviewFileResult(job.Id, "src/Withheld.cs");
        await this._repo.AddFileResultAsync(result);
        var withheld = new WithheldReviewFinding(
            new ReviewComment("src/Withheld.cs", 17, CommentSeverity.Warning, "Potential issue.")
            {
                OriginModelId = "review-model", OriginLogicalModelName = "reviewer", OriginPassIndex = 2,
                OriginPassLens = "security", OriginSymbolName = "Execute", ScopeRelation = ReviewCommentScopeRelation.OnChangedLine,
            }, "judge_output_limit");
        result.MarkCompleted("Summary", [], ["baseline"], [withheld]);
        await this._repo.UpdateFileResultAsync(result);

        this._dbContext.ChangeTracker.Clear();
        var loaded = await this._repo.GetByIdWithFileResultsAsync(job.Id);

        var checkpoint = Assert.Single(loaded!.FileReviewResults);
        Assert.Empty(checkpoint.Comments!);
        Assert.Equal(withheld, Assert.Single(checkpoint.WithheldFindings!));
    }

    // T036 — AddFileResultAsync persists the file result
    [Fact]
    public async Task AddFileResultAsync_PersistsResult()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var fileResult = new ReviewFileResult(job.Id, "src/Foo.cs");
        await this._repo.AddFileResultAsync(fileResult);

        var loaded = await this._repo.GetByIdWithFileResultsAsync(job.Id);
        Assert.NotNull(loaded);
        Assert.Single(loaded!.FileReviewResults);
        Assert.Equal("src/Foo.cs", loaded.FileReviewResults.First().FilePath);
        Assert.False(loaded.FileReviewResults.First().IsComplete);
    }

    // T036 — UpdateFileResultAsync updates IsComplete and PerFileSummary
    [Fact]
    public async Task UpdateFileResultAsync_UpdatesCompletionState()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var fileResult = new ReviewFileResult(job.Id, "src/Bar.cs");
        await this._repo.AddFileResultAsync(fileResult);

        fileResult.MarkCompleted("summary text", new List<ReviewComment>().AsReadOnly());
        await this._repo.UpdateFileResultAsync(fileResult);

        var loaded = await this._repo.GetByIdWithFileResultsAsync(job.Id);
        var storedResult = loaded!.FileReviewResults.First();
        Assert.True(storedResult.IsComplete);
        Assert.Equal("summary text", storedResult.PerFileSummary);
    }

    // T036 — GetByIdWithFileResultsAsync returns all file results for a job
    [Fact]
    public async Task GetByIdWithFileResultsAsync_ReturnsAllFileResults()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        await this._repo.AddFileResultAsync(new ReviewFileResult(job.Id, "src/A.cs"));
        await this._repo.AddFileResultAsync(new ReviewFileResult(job.Id, "src/B.cs"));

        var loaded = await this._repo.GetByIdWithFileResultsAsync(job.Id);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.FileReviewResults.Count);
    }

    // T036 — UpdateFileResultAsync updates IsFailed and ErrorMessage
    [Fact]
    public async Task UpdateFileResultAsync_UpdatesFailureState()
    {
        var job = MakeJob();
        await this._repo.AddAsync(job);

        var fileResult = new ReviewFileResult(job.Id, "src/C.cs");
        await this._repo.AddFileResultAsync(fileResult);

        fileResult.MarkFailed("AI timed out");
        await this._repo.UpdateFileResultAsync(fileResult);

        var loaded = await this._repo.GetByIdWithFileResultsAsync(job.Id);
        var storedResult = loaded!.FileReviewResults.First();
        Assert.True(storedResult.IsFailed);
        Assert.Equal("AI timed out", storedResult.ErrorMessage);
    }
}
