// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.ProCursor.Core;
using MeisterDev.ProPR.ProCursor.Options;
using MeisterDev.ProPR.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services.ProCursor;

/// <summary>
///     Unit tests for review-target ProCursor overlay construction.
/// </summary>
public sealed class ProCursorMiniIndexBuilderTests
{
    private static readonly Guid ClientId = Guid.Parse("50000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task BuildAsync_WithReviewTargetContext_ReturnsOverlayAndCleansTempWorkspace()
    {
        var sourceRepository = Substitute.For<IProCursorKnowledgeSourceRepository>();
        var snapshotRepository = Substitute.For<IProCursorIndexSnapshotRepository>();
        var materializer = Substitute.For<IProCursorMaterializer>();
        var symbolExtractor = Substitute.For<IProCursorSymbolExtractor>();
        var source = CreateSource();
        var baseSnapshot = CreateReadySnapshot(source, source.TrackedBranches.Single(), "commit-base", true);
        // The code under test deletes the materialized directory. Disposing the temporary directory deletes it
        // when the test fails before that.
        using var temporaryRoot = TemporaryDirectory.Create("propr-procursor-overlay-tests-");
        var rootDirectory = temporaryRoot.Path;

        sourceRepository.ListByClientAsync(ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ProCursorKnowledgeSource>>([source]));
        snapshotRepository.GetLatestReadyAsync(source.Id, null, Arg.Any<CancellationToken>())
            .Returns(baseSnapshot);
        materializer.SourceKind.Returns(ProCursorSourceKind.Repository);
        materializer.MaterializeAsync(source, Arg.Any<ProCursorTrackedBranch>(), null, Arg.Any<CancellationToken>())
            .Returns(
                new ProCursorMaterializedSource(
                    source.Id,
                    Guid.NewGuid(),
                    "feature/branch",
                    "commit-overlay",
                    rootDirectory,
                    ["/src/Greeter.cs"]));
        symbolExtractor.ExtractAsync(
                Arg.Any<ProCursorMaterializedSource>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var snapshotId = call.ArgAt<Guid>(1);
                return new ProCursorSymbolExtractionResult(
                    [
                        new ProCursorSymbolRecord(
                            Guid.NewGuid(),
                            snapshotId,
                            "csharp",
                            "T:Demo.Greeter",
                            "Greeter",
                            "type",
                            null,
                            "src/Greeter.cs",
                            3,
                            12,
                            "Demo.Greeter",
                            "Greeter Demo.Greeter"),
                    ],
                    [],
                    true);
            });

        var builder = new ProCursorMiniIndexBuilder(
            sourceRepository,
            snapshotRepository,
            [materializer],
            symbolExtractor,
            Microsoft.Extensions.Options.Options.Create(new ProCursorOptions { MiniIndexTtlMinutes = 30 }),
            NullLogger<ProCursorMiniIndexBuilder>.Instance);

        var overlay = await builder.BuildAsync(
            new ProCursorSymbolQueryRequest(
                ClientId,
                "Greeter",
                StateMode: "reviewTarget",
                ReviewContext: new ProCursorReviewContextDto("repo-app", "feature/branch", 17, 3)),
            CancellationToken.None);

        Assert.NotNull(overlay);
        Assert.Equal(baseSnapshot.Id, overlay!.BaseSnapshotId);
        Assert.True(overlay.SupportsSymbolQueries);
        Assert.Equal("fresh", overlay.FreshnessStatus);
        Assert.Single(overlay.Symbols);
        Assert.True(overlay.ExpiresAt > overlay.BuiltAt);
        Assert.False(Directory.Exists(rootDirectory));
    }

    private static ProCursorKnowledgeSource CreateSource()
    {
        var source = new ProCursorKnowledgeSource(
            Guid.NewGuid(),
            ClientId,
            "App Repository",
            ProCursorSourceKind.Repository,
            "https://dev.azure.com/test-org",
            "project-a",
            "repo-app",
            "main",
            null,
            true,
            "auto");
        source.AddTrackedBranch(Guid.NewGuid(), "main", ProCursorRefreshTriggerMode.BranchUpdate, true);
        return source;
    }

    private static ProCursorIndexSnapshot CreateReadySnapshot(
        ProCursorKnowledgeSource source,
        ProCursorTrackedBranch branch,
        string commitSha,
        bool supportsSymbolQueries)
    {
        branch.RecordSeenCommit(commitSha);
        branch.RecordIndexedCommit(commitSha);
        var snapshot = new ProCursorIndexSnapshot(Guid.NewGuid(), source.Id, branch.Id, commitSha, "full");
        snapshot.MarkReady(1, 1, 2, supportsSymbolQueries);
        return snapshot;
    }
}
