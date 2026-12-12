// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.ProCursor.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;

namespace MeisterDev.ProPR.Application.Tests.Services.ProCursor;

/// <summary>
///     Unit tests for <see cref="ProCursorGateway" />.
/// </summary>
public sealed class ProCursorGatewayTests
{
    [Fact]
    public void SavedCanonicalSourceFallbackHasAnExplicitCompatibilityOwner()
    {
        Assert.Equal(
            new MeisterDev.ProPR.ProCursor.Contracts.Sources.CanonicalSourceReferenceDto("azureDevOps", "repository"),
            HistoricalProCursorSourceProjection.GetCanonicalReference("github", null, "repository"));
        Assert.Equal(
            new MeisterDev.ProPR.ProCursor.Contracts.Sources.CanonicalSourceReferenceDto("azureDevOps", "repository"),
            HistoricalProCursorSourceProjection.GetCanonicalReference(" ", "value", "repository"));
        Assert.Equal(
            new MeisterDev.ProPR.ProCursor.Contracts.Sources.CanonicalSourceReferenceDto(" github ", " value "),
            HistoricalProCursorSourceProjection.GetCanonicalReference(" github ", " value ", "repository"));
        Assert.False(
            typeof(ProCursorGateway).Assembly.GetReferencedAssemblies()
                .Any(assembly => assembly.Name!.EndsWith(".Infrastructure", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null, null, "azureDevOps", "repository")]
    [InlineData("github", "repo", "github", "repo")]
    public async Task SavedSourceProjectionRetainsItsCanonicalReference(string? provider, string? value, string expectedProvider, string expectedValue)
    {
        var clientId = Guid.NewGuid();
        var source = new ProCursorKnowledgeSource(
            Guid.NewGuid(), clientId, "Source", ProCursorSourceKind.Repository,
            "https://host.test", "project", "repository", "main", null, true, "auto",
            canonicalSourceProvider: provider, canonicalSourceValue: value);
        var repository = Substitute.For<IProCursorKnowledgeSourceRepository>();
        repository.ListByClientAsync(clientId, Arg.Any<CancellationToken>()).Returns(new[] { source });

        var projected = Assert.Single(await CreateGateway(repository).ListSourcesAsync(clientId));

        Assert.Equal(expectedProvider, projected.CanonicalSourceRef!.Provider);
        Assert.Equal(expectedValue, projected.CanonicalSourceRef.Value);
    }

    [Fact]
    public async Task ListSourcesAsync_WithMultipleSources_AvoidsConcurrentSnapshotRepositoryAccess()
    {
        var clientId = Guid.NewGuid();
        var knowledgeSourceRepository = Substitute.For<IProCursorKnowledgeSourceRepository>();

        var firstSource = CreateSource(clientId, "Repo A", "repo-a");
        var secondSource = CreateSource(clientId, "Repo B", "repo-b");
        var firstBranch = firstSource.AddTrackedBranch(
            Guid.NewGuid(),
            "main",
            ProCursorRefreshTriggerMode.BranchUpdate,
            true);
        var secondBranch = secondSource.AddTrackedBranch(
            Guid.NewGuid(),
            "main",
            ProCursorRefreshTriggerMode.BranchUpdate,
            true);
        var firstSnapshot = CreateReadySnapshot(firstSource.Id, firstBranch.Id, "commit-a");
        var secondSnapshot = CreateReadySnapshot(secondSource.Id, secondBranch.Id, "commit-b");

        knowledgeSourceRepository.ListByClientAsync(clientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ProCursorKnowledgeSource>>([firstSource, secondSource]));

        var snapshotRepository = new ConcurrencyDetectingSnapshotRepository(
            new Dictionary<Guid, IReadOnlyList<ProCursorIndexSnapshot>>
            {
                [firstSource.Id] = [firstSnapshot],
                [secondSource.Id] = [secondSnapshot],
            });

        var gateway = new ProCursorGateway(
            knowledgeSourceRepository,
            snapshotRepository,
            null!,
            null!,
            NullLogger<ProCursorGateway>.Instance);

        var result = await gateway.ListSourcesAsync(clientId, CancellationToken.None);

        Assert.Collection(
            result,
            first =>
            {
                Assert.Equal(firstSource.Id, first.Id);
                Assert.NotNull(first.LatestSnapshot);
                Assert.Equal(firstSnapshot.Id, first.LatestSnapshot!.Id);
                Assert.Single(first.TrackedBranches);
                Assert.Equal(firstBranch.Id, first.TrackedBranches[0].Id);
            },
            second =>
            {
                Assert.Equal(secondSource.Id, second.Id);
                Assert.NotNull(second.LatestSnapshot);
                Assert.Equal(secondSnapshot.Id, second.LatestSnapshot!.Id);
                Assert.Single(second.TrackedBranches);
                Assert.Equal(secondBranch.Id, second.TrackedBranches[0].Id);
            });
    }

    private static ProCursorKnowledgeSource CreateSource(Guid clientId, string displayName, string repositoryId)
    {
        return new ProCursorKnowledgeSource(
            Guid.NewGuid(),
            clientId,
            displayName,
            ProCursorSourceKind.Repository,
            "https://dev.azure.com/test-org",
            "project-a",
            repositoryId,
            "main",
            null,
            true,
            "auto");
    }

    private static ProCursorGateway CreateGateway(IProCursorKnowledgeSourceRepository knowledgeSourceRepository)
    {
        return new ProCursorGateway(
            knowledgeSourceRepository,
            Substitute.For<IProCursorIndexSnapshotRepository>(),
            null!,
            null!,
            NullLogger<ProCursorGateway>.Instance);
    }

    private static ProCursorIndexSnapshot CreateReadySnapshot(Guid sourceId, Guid trackedBranchId, string commitSha)
    {
        var snapshot = new ProCursorIndexSnapshot(
            Guid.NewGuid(),
            sourceId,
            trackedBranchId,
            commitSha,
            "full");

        snapshot.MarkReady(5, 8, 2, true);
        return snapshot;
    }

    private sealed class ConcurrencyDetectingSnapshotRepository(IReadOnlyDictionary<Guid, IReadOnlyList<ProCursorIndexSnapshot>> snapshotsBySource)
        : IProCursorIndexSnapshotRepository
    {
        private int _activeOperations;

        public Task AddAsync(ProCursorIndexSnapshot snapshot, CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task<ProCursorIndexSnapshot?> GetByIdAsync(Guid snapshotId, CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task<ProCursorIndexSnapshot?> GetLatestAsync(
            Guid knowledgeSourceId,
            Guid? trackedBranchId = null,
            CancellationToken ct = default)
        {
            return this.RunWithoutOverlapAsync(() =>
            {
                var snapshots = this.GetSnapshots(knowledgeSourceId);
                var latestSnapshot = snapshots
                    .Where(snapshot => !trackedBranchId.HasValue || snapshot.TrackedBranchId == trackedBranchId.Value)
                    .OrderByDescending(snapshot => snapshot.CreatedAt)
                    .ThenByDescending(snapshot => snapshot.CompletedAt)
                    .FirstOrDefault();

                return latestSnapshot;
            });
        }

        public Task<ProCursorIndexSnapshot?> GetLatestReadyAsync(
            Guid knowledgeSourceId,
            Guid? trackedBranchId = null,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<ProCursorKnowledgeChunk>> ListKnowledgeChunksAsync(
            Guid snapshotId,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<ProCursorIndexSnapshot>> ListBySourceAsync(
            Guid knowledgeSourceId,
            CancellationToken ct = default)
        {
            return this.RunWithoutOverlapAsync(() => this.GetSnapshots(knowledgeSourceId));
        }

        public Task ReplaceKnowledgeChunksAsync(
            Guid snapshotId,
            IReadOnlyList<ProCursorKnowledgeChunk> chunks,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task ReplaceSymbolGraphAsync(
            Guid snapshotId,
            IReadOnlyList<ProCursorSymbolRecord> symbols,
            IReadOnlyList<ProCursorSymbolEdge> edges,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task UpdateAsync(ProCursorIndexSnapshot snapshot, CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        private IReadOnlyList<ProCursorIndexSnapshot> GetSnapshots(Guid knowledgeSourceId)
        {
            return snapshotsBySource.TryGetValue(knowledgeSourceId, out var snapshots)
                ? snapshots
                : [];
        }

        private async Task<T> RunWithoutOverlapAsync<T>(Func<T> operation)
        {
            if (Interlocked.Increment(ref this._activeOperations) != 1)
            {
                Interlocked.Decrement(ref this._activeOperations);
                throw new InvalidOperationException("Concurrent snapshot access detected.");
            }

            try
            {
                await Task.Yield();
                return operation();
            }
            finally
            {
                Interlocked.Decrement(ref this._activeOperations);
            }
        }
    }
}
