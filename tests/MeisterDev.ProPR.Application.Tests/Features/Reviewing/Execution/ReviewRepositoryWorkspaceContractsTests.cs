// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Execution;

public sealed class ReviewRepositoryWorkspaceContractsTests
{
    [Fact]
    public void ReviewContextToolsRequest_PreservesWorkspaceMetadata()
    {
        var host = new ProviderHostRef(ScmProvider.GitHub, "https://github.com");
        var repository = new RepositoryRef(host, "101", "acme", "acme/propr");
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, "42", 42);
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.NewGuid(),
            "workspace-key",
            "/tmp/mirror",
            "/tmp/head",
            "head-sha",
            "base-sha",
            "merge-base-sha",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Active");
        var workspace = new StubReviewRepositoryWorkspace(lease);
        var failure = new ReviewWorkspaceFailure("prepare", "test_failure", "Test failure", true, false);

        var request = new ReviewContextToolsRequest(
            review,
            "feature/test",
            7,
            Guid.NewGuid(),
            Workspace: workspace,
            WorkspaceLease: lease,
            WorkspaceFailure: failure);

        Assert.Same(workspace, request.Workspace);
        Assert.Same(lease, request.WorkspaceLease);
        Assert.Same(failure, request.WorkspaceFailure);
    }

    [Fact]
    public void ReviewRepositoryWorkspacePreparationResult_SucceededReflectsWorkspacePresence()
    {
        var lease = new ReviewRepositoryWorkspaceLease(
            Guid.NewGuid(),
            "workspace-key",
            "/tmp/mirror",
            "/tmp/head",
            "head-sha",
            "base-sha",
            "merge-base-sha",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Active");
        var workspace = new StubReviewRepositoryWorkspace(lease);

        Assert.True(new ReviewRepositoryWorkspacePreparationResult(workspace, null).Succeeded);
        Assert.False(
            new ReviewRepositoryWorkspacePreparationResult(
                null,
                new ReviewWorkspaceFailure("prepare", "failed", "failure", false, true)).Succeeded);
    }

    private sealed class StubReviewRepositoryWorkspace(ReviewRepositoryWorkspaceLease lease) : IReviewRepositoryWorkspace
    {
        public ReviewRepositoryWorkspaceLease Lease { get; } = lease;

        public Task<IReadOnlyList<ChangedFileSummary>> GetChangedFilesAsync(CancellationToken ct)
        {
            return Task.FromResult<IReadOnlyList<ChangedFileSummary>>([]);
        }

        public Task<IReadOnlyList<string>> GetFileTreeAsync(string branchSide, CancellationToken ct)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<string?> ReadFileAsync(string path, string branchSide, CancellationToken ct)
        {
            return Task.FromResult<string?>(null);
        }

        public Task<int> CountChangedLinesAsync(IReadOnlyCollection<string> paths, IReadOnlyCollection<string> originalPaths, CancellationToken ct) =>
            Task.FromResult(0);

        public Task<long> CountDiffBytesAsync(IReadOnlyCollection<string> paths, IReadOnlyCollection<string> originalPaths, CancellationToken ct) =>
            Task.FromResult(0L);

        public Task<IReadOnlySet<string>?> GetPathsChangedSinceAsync(string revision, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>?>(null);


        public Task<string?> GetUnifiedDiffAsync(string path, string? originalPath, CancellationToken ct)
        {
            return Task.FromResult<string?>(null);
        }

        public Task<bool> IsUnchangedMoveAsync(string originalPath, string path, CancellationToken ct)
        {
            return Task.FromResult(false);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
