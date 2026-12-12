// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

// The answers follow the documented answers of "Pull Request Commits - Get Pull Request Commits", "Commits - Get" and
// "Commits - Get Changes" of the Azure DevOps REST API, as the client library returns them.
public sealed partial class AdoPullRequestViewReaderTests
{
    private const string NewestCommit = "be67f8871a4d2c75f13a51c1d3c30ac0d74d4ef4";
    private const string OlderCommit = "c823e5ab9f5b9b4a8a7b5d4c3b2a1f0e9d8c7b6a";
    private const string ParentCommit = "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678";

    // Azure DevOps lists the commits newest first, page by page with a continuation token, without parents and with a
    // shortened message marked as truncated.
    [Fact]
    public async Task ReadCommitsAsync_FollowsTheContinuationTokenAndKeepsTheOrderOfAzureDevOps()
    {
        this._git.GetPullRequestCommitsPagedAsync("project", this._repositoryId, 42, 100, null, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IPagedList<GitCommitRef>>(
                    new PagedList<GitCommitRef>(
                        [CommitRef(NewestCommit, "Apply the discount to the subtotal of the cart before taxes are added", true)], "page-2")));
        this._git.GetPullRequestCommitsPagedAsync("project", this._repositoryId, 42, 100, "page-2", Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPagedList<GitCommitRef>>(new PagedList<GitCommitRef>([CommitRef(OlderCommit, "Start\n", false)], null)));

        var commits = await this.CreateReader().ReadCommitsAsync(this.Target(), CancellationToken.None);

        Assert.Equal([NewestCommit, OlderCommit], commits.Commits.Select(commit => commit.Sha));
        Assert.True(commits.Commits[0].MessageTruncated);
        Assert.Equal("Start", commits.Commits[1].Message);
        Assert.Equal("Norman Paulk", commits.Commits[1].AuthorName);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero), commits.Commits[1].AuthoredAt);
        Assert.Empty(commits.Commits[1].Parents);
        Assert.False(commits.Truncated);
    }

    [Fact]
    public async Task ReadCommitsAsync_MoreCommitsThanTheLimit_ReportsTheListAsTruncated()
    {
        for (var page = 0; page < 3; page++)
        {
            var commits = Enumerable.Range(page * 100, 100).Select(index => CommitRef(
                index.ToString("x40", System.Globalization.CultureInfo.InvariantCulture), $"Commit {index}", false));
            var token = page == 0 ? null : $"page-{page}";
            this._git.GetPullRequestCommitsPagedAsync("project", this._repositoryId, 42, 100, token, Arg.Any<object>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IPagedList<GitCommitRef>>(new PagedList<GitCommitRef>(commits, $"page-{page + 1}")));
        }

        var list = await this.CreateReader().ReadCommitsAsync(this.Target(), CancellationToken.None);

        Assert.Equal(PullRequestViewCommits.MaxCommits, list.Commits.Count);
        Assert.True(list.Truncated);
    }

    // A page that repeats the continuation token ends the read, and the list counts as truncated because Azure DevOps
    // announced more commits.
    [Fact]
    public async Task ReadCommitsAsync_PageRepeatsTheContinuationToken_ReportsTheListAsTruncated()
    {
        this._git.GetPullRequestCommitsPagedAsync("project", this._repositoryId, 42, 100, null, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPagedList<GitCommitRef>>(new PagedList<GitCommitRef>([CommitRef(NewestCommit, "Newest", false)], "page-2")));
        this._git.GetPullRequestCommitsPagedAsync("project", this._repositoryId, 42, 100, "page-2", Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPagedList<GitCommitRef>>(new PagedList<GitCommitRef>([CommitRef(OlderCommit, "Older", false)], "page-2")));

        var list = await this.CreateReader().ReadCommitsAsync(this.Target(), CancellationToken.None);

        Assert.Equal([NewestCommit, OlderCommit], list.Commits.Select(commit => commit.Sha));
        Assert.True(list.Truncated);
    }

    [Fact]
    public async Task ReadCommitsAsync_PullRequestUnknownToAzureDevOps_ThrowsNotFound()
    {
        this._git.GetPullRequestCommitsPagedAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new VssServiceResponseException(HttpStatusCode.NotFound, "not found", null));

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() =>
            this.CreateReader().ReadCommitsAsync(this.Target(), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.NotFound, failure.Failure);
    }

    // The commit list names no parents, so the reader reads the commit for its first parent and lists its changes page
    // by page. A folder has no diff.
    [Fact]
    public async Task ReadCommitChangesAsync_ReadsTheParentsOfTheCommitAndListsItsChanges()
    {
        this._git.GetCommitAsync("project", NewestCommit, this._repositoryId, 0, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new GitCommit { CommitId = NewestCommit, Parents = [OlderCommit, ParentCommit] });
        this._git.GetChangesAsync("project", NewestCommit, this._repositoryId, 1000, 0, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(
                new GitCommitChanges
                {
                    Changes =
                    [
                        Change("/src", VersionControlChangeType.Edit, folder: true),
                        Change("/src/Totals.cs", VersionControlChangeType.Edit),
                        Change("/src/Sums.cs", VersionControlChangeType.Rename | VersionControlChangeType.Edit, sourceServerItem: "/src/Sum.cs"),
                        Change("/docs/notes.md", VersionControlChangeType.Add),
                    ],
                });

        var changes = await this.CreateReader().ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(NewestCommit, [], null, false, null, null), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision(NewestCommit, OlderCommit), changes.Revision);
        Assert.Equal(["src/Totals.cs", "src/Sums.cs", "docs/notes.md"], changes.Files.Select(file => file.Path));
        Assert.Equal("src/Sum.cs", changes.Files[1].OriginalPath);
        Assert.Equal(ChangeType.Rename, changes.Files[1].ChangeType);
        Assert.Equal(ChangeType.Add, changes.Files[2].ChangeType);
        Assert.Empty(changes.Diffs);
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithoutParent_FailsWithAMessage()
    {
        this._git.GetCommitAsync("project", NewestCommit, this._repositoryId, 0, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(new GitCommit { CommitId = NewestCommit, Parents = [] });

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => this.CreateReader().ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(NewestCommit, [], null, false, null, null), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no parent commit", failure.Message, StringComparison.Ordinal);
        await this._git.DidNotReceive().GetChangesAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    // The diff of a file of a commit is built from its content at the first parent and at the commit.
    [Fact]
    public async Task ReadCommitFileDiffAsync_BuildsTheDiffFromTheContentAtTheParentAndAtTheCommit()
    {
        this.StubContent(
            new Dictionary<(string Path, string Version), string>
            {
                [("/src/Totals.cs", OlderCommit)] = "namespace Shop;\nclass Totals { int Rate = 10; }\n",
                [("/src/Totals.cs", NewestCommit)] = "namespace Shop;\nclass Totals { int Rate = 15; }\n",
            });

        var diff = await this.CreateReader().ReadCommitFileDiffAsync(
            this.Target(),
            new PullRequestViewRevision(NewestCommit, OlderCommit),
            new PullRequestViewChangedFile("src/Totals.cs", null, ChangeType.Edit),
            CancellationToken.None);

        Assert.Equal(FileDiffAvailability.Available, diff.Availability);
        Assert.Contains("-class Totals { int Rate = 10; }", diff.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+class Totals { int Rate = 15; }", diff.UnifiedDiff, StringComparison.Ordinal);
    }

    private static GitCommitRef CommitRef(string commitId, string comment, bool truncated) => new()
    {
        CommitId = commitId,
        Comment = comment,
        CommentTruncated = truncated,
        Author = new GitUserDate { Name = "Norman Paulk", Email = "norman@example.com", Date = Created },
        Committer = new GitUserDate { Name = "Norman Paulk", Email = "norman@example.com", Date = Created },
    };

    private static GitChange Change(string path, VersionControlChangeType changeType, bool folder = false, string? sourceServerItem = null) => new()
    {
        Item = new GitItem { Path = path, IsFolder = folder },
        ChangeType = changeType,
        SourceServerItem = sourceServerItem,
    };
}
