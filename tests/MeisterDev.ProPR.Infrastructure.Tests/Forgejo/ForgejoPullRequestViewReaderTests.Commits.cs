// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

// The answers follow the documented answers of "Get commits for a pull request" and "Get a single commit from a
// repository" of the Forgejo API.
public sealed partial class ForgejoPullRequestViewReaderTests
{
    private const string MergeCommit = "9a0b84b92f6d3e4c5b6a7f8e9d0c1b2a3f4e5d6c";
    private const string FeatureCommit = "4f2e1d0c9b8a7f6e5d4c3b2a1f0e9d8c7b6a5f4e";
    private const string MainCommit = "1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d";

    [Fact]
    public async Task ReadCommitsAsync_ListsTheCommitsNewestFirstWithParents_WithoutFilesAndVerification()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == Pull + "/commits?limit=100&page=1&files=false&verification=false"
            ? Paged(
                2,
                ListedCommit(MergeCommit, "Merge branch 'main' into feature", FeatureCommit, MainCommit),
                ListedCommit(FeatureCommit, "Add the codes\n\nEach code has a percentage.", MainCommit))
            : null);

        var commits = await sut.ReadCommitsAsync(this.Target(), CancellationToken.None);

        Assert.Equal([MergeCommit, FeatureCommit], commits.Commits.Select(commit => commit.Sha));
        Assert.Equal([FeatureCommit, MainCommit], commits.Commits[0].Parents);
        Assert.Equal("Add the codes\n\nEach code has a percentage.", commits.Commits[1].Message);
        Assert.Equal("Alice", commits.Commits[1].AuthorName);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), commits.Commits[1].AuthoredAt);
        Assert.False(commits.Truncated);
    }

    // The commit lists its files against its first parent without renames and without line counts, in no fixed order, so
    // the reader orders them by path.
    [Fact]
    public async Task ReadCommitChangesAsync_ListsTheFilesOfTheCommitAgainstItsFirstParent()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == Repo + $"/git/commits/{MergeCommit}?stat=false&verification=false&files=true"
            ? ForgejoTestHelpers.CreateJsonResponse(
                new
                {
                    sha = MergeCommit,
                    parents = new[] { new { sha = FeatureCommit }, new { sha = MainCommit } },
                    files = new[]
                    {
                        new { filename = "src/reader.go", status = "added" },
                        new { filename = "src/codes.go", status = "modified" },
                        new { filename = "src/old_reader.go", status = "removed" },
                    },
                })
            : null);

        var changes = await sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(MergeCommit, [], null, false, null, null), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision(MergeCommit, FeatureCommit), changes.Revision);
        Assert.Equal(
        [
            new PullRequestViewChangedFile("src/codes.go", null, ChangeType.Edit),
            new PullRequestViewChangedFile("src/old_reader.go", null, ChangeType.Delete),
            new PullRequestViewChangedFile("src/reader.go", null, ChangeType.Add),
        ], changes.Files);
        Assert.Empty(changes.Diffs);
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithoutParent_FailsWithAMessage()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsolutePath == $"/api/v1/repos/team/repo/git/commits/{MainCommit}"
            ? ForgejoTestHelpers.CreateJsonResponse(
                new { sha = MainCommit, parents = Array.Empty<object>(), files = new[] { new { filename = "README.md", status = "added" } } })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(MainCommit, [], null, false, null, null), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no parent commit", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitUnknownToForgejo_ThrowsNotFound()
    {
        var sut = this.CreateReader(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(MergeCommit, [FeatureCommit], null, false, null, null), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    // The diff of a file of a commit compares its content at the first parent with its content at the commit.
    [Fact]
    public async Task ReadCommitFileDiffAsync_ComparesTheContentAtTheParentWithTheContentAtTheCommit()
    {
        var sut = this.CreateReader(request => request.RequestUri!.PathAndQuery switch
        {
            $"/api/v1/repos/team/repo/raw/src/codes.go?ref={FeatureCommit}" => Text("package src\nconst Rate = 10\n"),
            $"/api/v1/repos/team/repo/raw/src/codes.go?ref={MergeCommit}" => Text("package src\nconst Rate = 15\n"),
            _ => null,
        });

        var diff = await sut.ReadCommitFileDiffAsync(
            this.Target(),
            new PullRequestViewRevision(MergeCommit, FeatureCommit),
            new PullRequestViewChangedFile("src/codes.go", null, ChangeType.Edit),
            CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.Contains("-const Rate = 10", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+const Rate = 15", diff.UnifiedDiff, StringComparison.Ordinal);
    }

    private static object ListedCommit(string sha, string message, params string[] parents) =>
        new
        {
            sha,
            created = "2026-12-01T10:00:00Z",
            commit = new
            {
                message,
                author = new { name = "Alice", date = "2026-12-01T09:00:00Z" },
                committer = new { name = "Alice", date = "2026-12-01T10:00:00Z" },
            },
            parents = parents.Select(parent => new { sha = parent }).ToArray(),
        };
}
