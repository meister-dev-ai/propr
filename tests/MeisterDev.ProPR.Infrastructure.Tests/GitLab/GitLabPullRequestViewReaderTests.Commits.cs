// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

// The answers follow the documented answers of "Get single merge request commits", "Get a single commit" and "Compare
// branches, tags or commits" of the GitLab REST API.
public sealed partial class GitLabPullRequestViewReaderTests
{
    private const string NewerCommit = "ed899a2f4b50b4370feeea94676502b42383c746";
    private const string OlderCommit = "6104942438c14ec7bd21c6cd5bd995272b3faff6";
    private const string ParentOfOlder = "ae1d9fb46aa2b07ee9836d49862ec4e2c46fbbba";

    [Fact]
    public async Task ReadCommitsAsync_ListsTheCommitsNewestFirstWithMessageAuthorAndDate()
    {
        var sut = this.CreateReader(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/commits?per_page=100&page=1"
            ? GitLabTestHelpers.CreateJsonResponse(
                new object[]
                {
                    new
                    {
                        id = NewerCommit, short_id = "ed899a2f4b5", title = "Replace sanitize with escape once",
                        message = "Replace sanitize with escape once\n\nEscaping is enough for titles.\n", author_name = "Example User",
                        authored_date = "2012-09-20T09:06:12+03:00", committed_date = "2012-09-21T10:00:00+03:00",
                        created_at = "2012-09-21T10:00:00+03:00",
                    },
                    new
                    {
                        id = OlderCommit, short_id = "6104942438c", title = "Sanitize for network graph", message = "Sanitize for network graph",
                        author_name = "Example User", authored_date = "2012-09-20T09:01:12+03:00", committed_date = "2012-09-20T09:01:12+03:00",
                        created_at = "2012-09-20T09:01:12+03:00", parent_ids = new[] { ParentOfOlder },
                    },
                })
            : null);

        var commits = await sut.ReadCommitsAsync(this.Target(), CancellationToken.None);

        Assert.Equal([NewerCommit, OlderCommit], commits.Commits.Select(commit => commit.Sha));
        Assert.Equal("Replace sanitize with escape once\n\nEscaping is enough for titles.", commits.Commits[0].Message);
        Assert.Equal("Example User", commits.Commits[0].AuthorName);
        Assert.Equal(new DateTimeOffset(2012, 9, 20, 9, 6, 12, TimeSpan.FromHours(3)), commits.Commits[0].AuthoredAt);
        Assert.Empty(commits.Commits[0].Parents);
        Assert.Equal([ParentOfOlder], commits.Commits[1].Parents);
        Assert.False(commits.Truncated);
    }

    // The documented answer of the commit list names no parents, so the reader reads them from the commit before it
    // compares the first parent with the commit, straight and not from the merge base.
    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithoutListedParents_ReadsTheParentsAndComparesTheFirstParentWithTheCommit()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            ApiBase + "/projects/101/repository/commits/" + NewerCommit => GitLabTestHelpers.CreateJsonResponse(
                new { id = NewerCommit, parent_ids = new[] { OlderCommit, ParentOfOlder } }),
            ApiBase + "/projects/101/repository/compare" when request.RequestUri!.Query == $"?from={OlderCommit}&to={NewerCommit}&straight=true" =>
                GitLabTestHelpers.CreateJsonResponse(
                    new
                    {
                        diffs = new[]
                        {
                            Change("lib/parser.rb", diff: "@@ -1 +1 @@\n-a\n+b\n"),
                            Change("lib/reader.rb", "lib/old_reader.rb", renamed: true, diff: "@@ -1 +1 @@\n-x\n+y\n"),
                        },
                        compare_timeout = false,
                    }),
            _ => null,
        });

        var changes = await sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(NewerCommit, [], null, false, null, null), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision(NewerCommit, OlderCommit), changes.Revision);
        Assert.Equal(["lib/parser.rb", "lib/reader.rb"], changes.Files.Select(file => file.Path));
        Assert.Equal("lib/old_reader.rb", changes.Files[1].OriginalPath);
        Assert.Equal(1, changes.Files[0].Additions);
        Assert.Equal("--- a/lib/parser.rb\n+++ b/lib/parser.rb\n@@ -1 +1 @@\n-a\n+b\n", changes.Diffs[0].UnifiedDiff);
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithListedParents_ReadsNoCommit()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == ApiBase + "/projects/101/repository/compare"
            ? GitLabTestHelpers.CreateJsonResponse(new { diffs = new[] { Change("lib/parser.rb", diff: "@@ -1 +1 @@\n-a\n+b\n") }, compare_timeout = false })
            : null);

        var changes = await sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(OlderCommit, [ParentOfOlder], null, false, null, null), CancellationToken.None);

        Assert.Equal(new PullRequestViewRevision(OlderCommit, ParentOfOlder), changes.Revision);
        Assert.DoesNotContain(this._requests, request => request.Uri.Contains("/repository/commits/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadCommitChangesAsync_CommitWithoutParent_FailsWithAMessage()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == ApiBase + "/projects/101/repository/commits/" + NewerCommit
            ? GitLabTestHelpers.CreateJsonResponse(new { id = NewerCommit, parent_ids = Array.Empty<string>() })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestViewReadException>(() => sut.ReadCommitChangesAsync(
            this.Target(), new PullRequestViewCommit(NewerCommit, [], null, false, null, null), CancellationToken.None));

        Assert.Equal(PullRequestViewReadFailure.Failed, failure.Failure);
        Assert.Contains("no parent commit", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadCommitFileDiffAsync_TakesTheDiffOfTheFileFromTheComparison()
    {
        var sut = this.CreateReader(request => request.RequestUri!.GetLeftPart(UriPartial.Path) == ApiBase + "/projects/101/repository/compare"
            ? GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    diffs = new[]
                    {
                        Change("lib/parser.rb", diff: "@@ -1 +1 @@\n-a\n+b\n"),
                        Change("db/dump.sql", added: true, tooLarge: true),
                    },
                    compare_timeout = false,
                })
            : null);

        var diff = await sut.ReadCommitFileDiffAsync(
            this.Target(),
            new PullRequestViewRevision(OlderCommit, ParentOfOlder),
            new PullRequestViewChangedFile("db/dump.sql", null, ChangeType.Add),
            CancellationToken.None);

        Assert.Equal(FileDiffAvailability.ProviderUnavailable, diff.Availability);
        Assert.Equal("GitLab reports the diff of this file as too large and does not return it.", diff.Message);
    }
}
