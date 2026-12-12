// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories.ProCursor;

/// <summary>
///     Integration tests for the ProCursor repository layer against PostgreSQL + pgvector.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class ProCursorRepositoryTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private static readonly Guid ClientId = Guid.Parse("cccccccc-1000-0000-0000-000000000001");

    private MeisterProPRDbContext _controlDb = null!;
    private ProCursorIndexJobRepository _jobs = null!;
    private ProCursorKnowledgeSourceRepository _knowledgeSources = null!;
    private ProCursorOperationalDbContext _operationalDb = null!;
    private ProCursorIndexSnapshotRepository _snapshots = null!;
    private ProCursorSymbolGraphRepository _symbolGraph = null!;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        await ProCursorDatabase.MigrateAsync(fixture.ConnectionString);

        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._controlDb = new MeisterProPRDbContext(options);
        var operationalOptions = new DbContextOptionsBuilder<ProCursorOperationalDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._operationalDb = new ProCursorOperationalDbContext(operationalOptions);

        if (!await this._controlDb.Clients.AnyAsync(client => client.Id == ClientId))
        {
            this._controlDb.Clients.Add(
                new ClientRecord
                {
                    Id = ClientId,
                    TenantId = TenantCatalog.SystemTenantId,
                    DisplayName = "ProCursor Test Client",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            await this._controlDb.SaveChangesAsync();
        }

        await this._operationalDb.ProCursorSymbolEdges.ExecuteDeleteAsync();
        await this._operationalDb.ProCursorSymbolRecords.ExecuteDeleteAsync();
        await this._operationalDb.ProCursorKnowledgeChunks.ExecuteDeleteAsync();
        await this._operationalDb.ProCursorIndexSnapshots.ExecuteDeleteAsync();
        await this._operationalDb.ProCursorIndexJobs.ExecuteDeleteAsync();
        await this._controlDb.ProCursorTrackedBranches.ExecuteDeleteAsync();
        await this._controlDb.ProCursorKnowledgeSources.ExecuteDeleteAsync();

        this._knowledgeSources = new ProCursorKnowledgeSourceRepository(this._controlDb);
        this._jobs = new ProCursorIndexJobRepository(this._operationalDb);
        this._snapshots = new ProCursorIndexSnapshotRepository(this._operationalDb);
        this._symbolGraph = new ProCursorSymbolGraphRepository(this._operationalDb);
    }

    public async Task DisposeAsync()
    {
        if (this._operationalDb is not null)
        {
            await this._operationalDb.DisposeAsync();
        }

        if (this._controlDb is not null)
        {
            await this._controlDb.DisposeAsync();
        }
    }

    [Fact]
    public async Task KnowledgeSourceRepository_AddAsync_PersistsSourceAndTrackedBranch()
    {
        var source = CreateSource();
        source.AddTrackedBranch(Guid.NewGuid(), "main", ProCursorRefreshTriggerMode.BranchUpdate, true);

        await this._knowledgeSources.AddAsync(source);

        var stored = await this._knowledgeSources.GetByIdAsync(ClientId, source.Id);
        Assert.NotNull(stored);
        Assert.Single(stored.TrackedBranches);
    }

    // ProCursor schedules no indexing for a deactivated client.
    [Fact]
    public async Task KnowledgeSourceRepository_ListEnabledAsync_LeavesOutTheSourcesOfADeactivatedClient()
    {
        var source = await this.PersistSourceWithBranchAsync();
        await this.SetClientActiveAsync(false);
        try
        {
            Assert.DoesNotContain(await this._knowledgeSources.ListEnabledAsync(), listed => listed.Id == source.Id);
        }
        finally
        {
            await this.SetClientActiveAsync(true);
        }

        Assert.Contains(await this._knowledgeSources.ListEnabledAsync(), listed => listed.Id == source.Id);
    }

    [Fact]
    public async Task IndexJobRepository_GetNextPendingAsync_ReturnsOldestPendingJob()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        var first = new ProCursorIndexJob(Guid.NewGuid(), source.Id, branch.Id, null, "refresh", "source/main/1");
        var second = new ProCursorIndexJob(Guid.NewGuid(), source.Id, branch.Id, null, "refresh", "source/main/2");

        await this._jobs.AddAsync(first);
        await this._jobs.AddAsync(second);

        var next = await this._jobs.GetNextPendingAsync();

        Assert.NotNull(next);
        Assert.Equal(first.Id, next.Id);
    }

    [Fact]
    public async Task IndexJobRepository_HasActiveJobAsync_IgnoresCompletedJobs()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        var job = new ProCursorIndexJob(Guid.NewGuid(), source.Id, branch.Id, null, "refresh", "source/main/active");

        await this._jobs.AddAsync(job);
        Assert.True(await this._jobs.HasActiveJobAsync(branch.Id, job.DedupKey));

        job.MarkProcessing(DateTimeOffset.UtcNow.AddMinutes(5));
        job.MarkCompleted();
        await this._jobs.UpdateAsync(job);

        Assert.False(await this._jobs.HasActiveJobAsync(branch.Id, job.DedupKey));
    }

    // Two ProCursor services can read the same pending job. The update of the second service is refused, so the job
    // runs once.
    [Fact]
    public async Task IndexJobRepository_UpdateAsync_RefusesAClaimOfAJobThatAnotherServiceClaimedFirst()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        await this._jobs.AddAsync(new ProCursorIndexJob(Guid.NewGuid(), source.Id, branch.Id, null, "refresh", "source/main/claim"));
        await using var otherDb = new ProCursorOperationalDbContext(
            new DbContextOptionsBuilder<ProCursorOperationalDbContext>().UseNpgsql(fixture.ConnectionString, o => o.UseVector()).Options);
        var otherJobs = new ProCursorIndexJobRepository(otherDb);
        var first = (await this._jobs.GetNextPendingAsync())!;
        var second = (await otherJobs.GetNextPendingAsync())!;

        first.MarkProcessing(DateTimeOffset.UtcNow.AddMinutes(5));
        second.MarkProcessing(DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.True(await this._jobs.UpdateAsync(first));
        Assert.False(await otherJobs.UpdateAsync(second));
        Assert.Null(await otherJobs.GetNextPendingAsync());
        Assert.Equal(1, (await otherJobs.GetByIdAsync(first.Id))!.AttemptCount);
    }

    [Fact]
    public async Task IndexJobRepository_ListExpiredLeasesAsync_ReturnsTheProcessingJobsWithoutAValidLease()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        var now = DateTimeOffset.UtcNow;
        var expired = await this.AddProcessingJobAsync(source.Id, branch.Id, "expired", now.AddSeconds(-1));
        var held = await this.AddProcessingJobAsync(source.Id, branch.Id, "held", now.AddMinutes(5));
        var excluded = await this.AddProcessingJobAsync(source.Id, branch.Id, "excluded", now.AddSeconds(-1));
        await this._jobs.AddAsync(new ProCursorIndexJob(Guid.NewGuid(), source.Id, branch.Id, null, "refresh", "source/main/pending"));

        // A job that was started before the lease was recorded has none.
        var unleased = await this.AddProcessingJobAsync(source.Id, branch.Id, "unleased", now.AddMinutes(5));
        await this._operationalDb.ProCursorIndexJobs.Where(job => job.Id == unleased)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.LeaseExpiresAt, (DateTimeOffset?)null));

        var listed = await this._jobs.ListExpiredLeasesAsync(now, [excluded]);

        Assert.Equal(new[] { expired, unleased }.Order(), listed.Select(job => job.Id).Order());
        Assert.DoesNotContain(held, listed.Select(job => job.Id));
    }

    // The service that runs a job can renew its lease after another service read the job as expired. The recovery
    // then leaves the job to the service that runs it.
    [Fact]
    public async Task IndexJobRepository_RecoverExpiredLeaseAsync_LeavesAJobWhoseLeaseWasRenewedAfterItWasRead()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        var now = DateTimeOffset.UtcNow;
        var renewedId = await this.AddProcessingJobAsync(source.Id, branch.Id, "renewed", now.AddSeconds(-1));
        var expiredId = await this.AddProcessingJobAsync(source.Id, branch.Id, "expired", now.AddSeconds(-1));
        var listed = await this._jobs.ListExpiredLeasesAsync(now, []);

        await using var ownerDb = new ProCursorOperationalDbContext(
            new DbContextOptionsBuilder<ProCursorOperationalDbContext>().UseNpgsql(fixture.ConnectionString, o => o.UseVector()).Options);
        var ownerJobs = new ProCursorIndexJobRepository(ownerDb);
        var owned = (await ownerJobs.GetByIdAsync(renewedId))!;
        owned.RenewLease(now.AddMinutes(5));
        Assert.True(await ownerJobs.UpdateAsync(owned));

        var renewed = listed.Single(job => job.Id == renewedId);
        renewed.MarkPendingForRetry("The lease expired.");
        var expired = listed.Single(job => job.Id == expiredId);
        expired.MarkPendingForRetry("The lease expired.");

        Assert.False(await this._jobs.RecoverExpiredLeaseAsync(renewed, now));
        Assert.True(await this._jobs.RecoverExpiredLeaseAsync(expired, now));

        var storedRenewed = (await this._jobs.GetByIdAsync(renewedId))!;
        Assert.Equal(ProCursorIndexJobStatus.Processing, storedRenewed.Status);
        Assert.True(storedRenewed.LeaseExpiresAt > now);
        var storedExpired = (await this._jobs.GetByIdAsync(expiredId))!;
        Assert.Equal(ProCursorIndexJobStatus.Pending, storedExpired.Status);
        Assert.Null(storedExpired.LeaseExpiresAt);
        Assert.Equal("The lease expired.", storedExpired.FailureReason);
    }

    [Fact]
    public async Task IndexSnapshotRepository_ReplaceKnowledgeChunksAsync_ReplacesPersistedChunkSet()
    {
        var snapshot = await this.PersistReadySnapshotAsync();

        await this._snapshots.ReplaceKnowledgeChunksAsync(
            snapshot.Id,
            [
                CreateChunk(snapshot.Id, 0, "docs/first.md", V(1f, 0f)),
            ]);
        await this._snapshots.ReplaceKnowledgeChunksAsync(
            snapshot.Id,
            [
                CreateChunk(snapshot.Id, 0, "docs/second.md", V(0f, 1f)),
            ]);

        var chunks = await this._operationalDb.ProCursorKnowledgeChunks
            .Where(chunk => chunk.SnapshotId == snapshot.Id)
            .ToListAsync();

        Assert.Single(chunks);
        Assert.Equal("docs/second.md", chunks[0].SourcePath);
    }

    [Fact]
    public async Task ProCursorKnowledgeChunks_SupportCosineOrderingAgainstPersistedVectors()
    {
        var snapshot = await this.PersistReadySnapshotAsync();
        await this._snapshots.ReplaceKnowledgeChunksAsync(
            snapshot.Id,
            [
                CreateChunk(snapshot.Id, 0, "docs/near.md", V(1f, 0f, 0f)),
                CreateChunk(snapshot.Id, 1, "docs/far.md", V(0f, 0f, 1f)),
            ]);

        var queryVector = new Vector(V(0.99f, 0.01f, 0f));

        var nearest = await this._operationalDb.ProCursorKnowledgeChunks
            .OrderBy(chunk => chunk.EmbeddingVector.CosineDistance(queryVector))
            .FirstAsync();

        Assert.Equal("docs/near.md", nearest.SourcePath);
    }

    [Fact]
    public async Task IndexSnapshotRepository_GetLatestReadyAsync_ReturnsNewestReadySnapshot()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();

        var older = new ProCursorIndexSnapshot(Guid.NewGuid(), source.Id, branch.Id, "commit-a", "full");
        older.MarkReady(1, 1, 0, false);
        await this._snapshots.AddAsync(older);

        var newer = new ProCursorIndexSnapshot(Guid.NewGuid(), source.Id, branch.Id, "commit-b", "full");
        newer.MarkReady(2, 2, 0, false);
        await this._snapshots.AddAsync(newer);

        var latest = await this._snapshots.GetLatestReadyAsync(source.Id, branch.Id);

        Assert.NotNull(latest);
        Assert.Equal(newer.Id, latest.Id);
    }

    [Fact]
    public async Task SymbolGraphRepository_ReplaceAsync_PersistsSymbolsAndEdges()
    {
        var snapshot = await this.PersistReadySnapshotAsync();
        var symbol = new ProCursorSymbolRecord(
            Guid.NewGuid(),
            snapshot.Id,
            "csharp",
            "M:Demo.Widget.Run",
            "Run",
            "method",
            null,
            "src/Widget.cs",
            10,
            12,
            "void Demo.Widget.Run()",
            "Demo.Widget.Run");
        var edge = new ProCursorSymbolEdge(
            Guid.NewGuid(),
            snapshot.Id,
            symbol.SymbolKey,
            "M:Demo.Widget.Helper",
            "calls",
            "src/Widget.cs",
            11,
            11);

        await this._symbolGraph.ReplaceAsync(snapshot.Id, [symbol], [edge]);

        Assert.Equal(1, await this._operationalDb.ProCursorSymbolRecords.CountAsync(record => record.SnapshotId == snapshot.Id));
        Assert.Equal(1, await this._operationalDb.ProCursorSymbolEdges.CountAsync(record => record.SnapshotId == snapshot.Id));
    }

    private Task SetClientActiveAsync(bool active) =>
        this._controlDb.Clients.Where(client => client.Id == ClientId)
            .ExecuteUpdateAsync(set => set.SetProperty(client => client.IsActive, active));

    private async Task<ProCursorKnowledgeSource> PersistSourceWithBranchAsync()
    {
        var source = CreateSource();
        source.AddTrackedBranch(Guid.NewGuid(), "main", ProCursorRefreshTriggerMode.BranchUpdate, true);
        await this._knowledgeSources.AddAsync(source);
        return source;
    }

    private async Task<Guid> AddProcessingJobAsync(Guid sourceId, Guid branchId, string name, DateTimeOffset leaseExpiresAt)
    {
        var job = new ProCursorIndexJob(Guid.NewGuid(), sourceId, branchId, null, "refresh", $"source/main/{name}");
        job.MarkProcessing(leaseExpiresAt);
        await this._jobs.AddAsync(job);
        return job.Id;
    }

    private async Task<ProCursorIndexSnapshot> PersistReadySnapshotAsync()
    {
        var source = await this.PersistSourceWithBranchAsync();
        var branch = source.TrackedBranches.Single();
        var snapshot = new ProCursorIndexSnapshot(
            Guid.NewGuid(),
            source.Id,
            branch.Id,
            Guid.NewGuid().ToString("N"),
            "full");
        snapshot.MarkReady(1, 0, 0, false);
        await this._snapshots.AddAsync(snapshot);
        return snapshot;
    }

    private static ProCursorKnowledgeSource CreateSource()
    {
        return new ProCursorKnowledgeSource(
            Guid.NewGuid(),
            ClientId,
            "Repo Source",
            ProCursorSourceKind.Repository,
            "https://dev.azure.com/test-org",
            "test-project",
            Guid.NewGuid().ToString("N"),
            "main",
            null,
            true,
            "auto");
    }

    private static ProCursorKnowledgeChunk CreateChunk(Guid snapshotId, int ordinal, string path, float[] vector)
    {
        return new ProCursorKnowledgeChunk(
            Guid.NewGuid(),
            snapshotId,
            path,
            "wiki_page",
            null,
            ordinal,
            null,
            null,
            Guid.NewGuid().ToString("N"),
            $"chunk for {path}",
            vector);
    }

    private static float[] V(params float[] seed)
    {
        var vector = new float[1536];
        for (var i = 0; i < seed.Length && i < vector.Length; i++)
        {
            vector[i] = seed[i];
        }

        return vector;
    }
}
