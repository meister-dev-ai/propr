// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

// The answers follow the documented answers of "List commits on a pull request" and "Compare two commits" of the GitHub
// REST API.
public sealed partial class GitHubPullRequestViewReaderTests
{
    private const string CommitsPath = "/repos/acme/shop/pulls/7/commits?per_page=100&page=1";
    private const string FirstCommit = "6dcb09b5b57875f334f61aebed695e2e4193db5e";
    private const string SecondCommit = "7638417db6d59f3c431d3e1f261cc637155684cd";
    private const string ParentCommit = "553c2077f0edc3d5dc5d17262f6aa498e69d6f8e";

    [Fact]
    public async Task ReadCommitsAsync_ListsTheCommitsInTheOrderOfGitHubWithParentsMessageAndAuthor()
    {
        var fixture = new Fixture();
        fixture.Route(
            CommitsPath,
            () => Json(
                new object[]
                {
                    Commit(FirstCommit, [ParentCommit], "Fix all the bugs", "Monalisa Octocat", "2011-04-14T16:00:49Z"),
                    Commit(SecondCommit, [FirstCommit, ParentCommit], "Merge branch 'main'\n\nKeeps the branch current.", "Hubot", "2011-04-15T08:00:00Z"),
                }));

        var commits = await fixture.Reader.ReadCommitsAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal([FirstCommit, SecondCommit], commits.Commits.Select(commit => commit.Sha));
        Assert.Equal([ParentCommit], commits.Commits[0].Parents);
        Assert.Equal([FirstCommit, ParentCommit], commits.Commits[1].Parents);
        Assert.Equal("Merge branch 'main'\n\nKeeps the branch current.", commits.Commits[1].Message);
        Assert.Equal("Hubot", commits.Commits[1].AuthorName);
        Assert.Equal(new DateTimeOffset(2011, 4, 15, 8, 0, 0, TimeSpan.Zero), commits.Commits[1].AuthoredAt);
        Assert.False(commits.Commits[1].MessageTruncated);
        Assert.False(commits.Truncated);
    }

    // GitHub lists at most 250 commits of a pull request and does not tell whether there are more.
    [Fact]
    public async Task ReadCommitsAsync_TheLimitOfGitHub_ReportsTheListAsTruncated()
    {
        var fixture = new Fixture();
        foreach (var (page, count) in new[] { (1, 100), (2, 100), (3, 50) })
        {
            var commits = Enumerable.Range((page - 1) * 100, count)
                .Select(index => Commit($"c{index}", [ParentCommit], $"Commit {index}", "Bob", "2026-12-01T09:00:00Z"))
                .ToArray();
            fixture.Route($"/repos/acme/shop/pulls/7/commits?per_page=100&page={page}", () => Json(commits));
        }

        var commitList = await fixture.Reader.ReadCommitsAsync(fixture.Target(), CancellationToken.None);

        Assert.Equal(PullRequestViewCommits.MaxCommits, commitList.Commits.Count);
        Assert.True(commitList.Truncated);
    }

    [Fact]
    public async Task ReadCommitsAsync_PullRequestUnknownToGitHub_ThrowsNotFound()
    {
        var fixture = new Fixture();

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            fixture.Reader.ReadCommitsAsync(fixture.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    // A commit descends from its first parent, so the comparison of the parent with the commit holds the changes of the
    // commit, with the patch of each file.
    [Fact]
    public async Task ReadCommitChangesAsync_ComparesTheFirstParentWithTheCommit()
    {
        var fixture = new Fixture();
        fixture.Route($"/repos/acme/shop/compare/{FirstCommit}...{SecondCommit}", () => Json(new { status = "ahead", files = ChangedFiles() }));

        var changes = await fixture.Reader.ReadCommitChangesAsync(
            fixture.Target(), ListedCommit(SecondCommit, FirstCommit, ParentCommit), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision(SecondCommit, FirstCommit), changes.Revision);
        Assert.Equal(["src/Totals.cs", "src/Sums.cs", "src/Legacy.cs", "docs/logo.png", "data/huge.json"], changes.Files.Select(file => file.Path));
        Assert.Equal("src/Totals/Sum.cs", changes.Files[1].OriginalPath);
        Assert.Equal(ChangeType.Rename, changes.Files[1].ChangeType);
        Assert.Equal("--- a/src/Totals.cs\n+++ b/src/Totals.cs\n@@ -1 +1 @@\n-old\n+new", changes.Diffs[0].UnifiedDiff);
        Assert.DoesNotContain(fixture.Requests, request => request.Uri.Contains("/pulls/7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithoutParent_FailsWithAMessage()
    {
        var fixture = new Fixture();

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadCommitChangesAsync(
            fixture.Target(), ListedCommit(FirstCommit), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no parent commit", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Requests, request => request.Uri.Contains("/compare/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadCommitChangesAsync_ComparisonOf300Files_FailsWithAMessage()
    {
        var fixture = new Fixture();
        var files = Enumerable.Range(0, 300).Select(index => new { filename = $"src/File{index}.cs", status = "modified", patch = "@@ -1 +1 @@\n-a\n+b" })
            .ToArray();
        fixture.Route($"/repos/acme/shop/compare/{ParentCommit}...{FirstCommit}", () => Json(new { status = "ahead", files }));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => fixture.Reader.ReadCommitChangesAsync(
            fixture.Target(), ListedCommit(FirstCommit, ParentCommit), CancellationToken.None));

        Assert.Equal("GitHub lists at most 300 changed files of a comparison, so ProPR cannot list the changes of this commit.", failure.Message);
    }

    [Fact]
    public async Task ReadCommitFileDiffAsync_TakesThePatchOfTheFileFromTheComparison()
    {
        var fixture = new Fixture();
        fixture.Route($"/repos/acme/shop/compare/{ParentCommit}...{FirstCommit}", () => Json(new { status = "ahead", files = ChangedFiles() }));

        var diff = await fixture.Reader.ReadCommitFileDiffAsync(
            fixture.Target(),
            new PullRequestViewRevision(FirstCommit, ParentCommit),
            new PullRequestViewChangedFile("src/Sums.cs", "src/Totals/Sum.cs", ChangeType.Rename),
            CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.Equal("--- a/src/Totals/Sum.cs\n+++ b/src/Sums.cs\n@@ -3,0 +4 @@\n+added", diff.UnifiedDiff);
    }

    [Fact]
    public async Task ReadCommitFileDiffAsync_FileNotInTheComparison_IsUnavailable()
    {
        var fixture = new Fixture();
        fixture.Route($"/repos/acme/shop/compare/{ParentCommit}...{FirstCommit}", () => Json(new { status = "ahead", files = ChangedFiles() }));

        var diff = await fixture.Reader.ReadCommitFileDiffAsync(
            fixture.Target(),
            new PullRequestViewRevision(FirstCommit, ParentCommit),
            new PullRequestViewChangedFile("src/Other.cs", null, ChangeType.Edit),
            CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, diff.Availability);
    }

    private static object Commit(string sha, string[] parents, string message, string author, string date) => new
    {
        sha,
        commit = new
        {
            message,
            author = new { name = author, date },
            committer = new { name = "GitHub", date },
        },
        parents = parents.Select(parent => new { sha = parent }).ToArray(),
    };

    private static PullRequestViewCommit ListedCommit(string sha, params string[] parents) => new(sha, parents, null, false, null, null);
}
