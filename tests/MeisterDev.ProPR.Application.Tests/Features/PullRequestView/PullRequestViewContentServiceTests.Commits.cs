// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

// The Commits tab lists the commits of the pull request and shows the changes of one commit against its first parent.
// The commit list, the files of a commit and their diffs belong to the revision of the pull request at which ProPR read
// them, and ProPR reads the changes only of a commit in the commit list.
public sealed partial class PullRequestViewContentServiceTests
{
    private const string NewerCommit = "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2";
    private const string OlderCommit = "c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1";
    private const string BaseCommit = "b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0";

    [Fact]
    public async Task ListsTheCommitsInTheOrderOfTheProvider_AndKeepsThemUntilANewRevision()
    {
        var service = this.Service();

        var first = await service.GetCommitsAsync(ClientId, Identity, default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        var second = await service.GetCommitsAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, second!.Source);
        Assert.Equal([NewerCommit, OlderCommit], second.Commits.Select(commit => commit.Sha));
        Assert.Equal(new PullRequestViewRevision("head", "base"), second.Revision);
        Assert.Equal(1, this._reader.CommitsReads);
    }

    [Fact]
    public async Task ReturnsAnEmptyCommitListWithTheFailure_WhenTheProviderRefusesTheRead()
    {
        this._reader.CommitsFailure = new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "The provider refused the read.");
        var service = this.Service();

        var commits = await service.GetCommitsAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewContentSource.Unavailable, commits!.Source);
        Assert.Equal(PullRequestViewLiveFailure.Refused, commits.LiveFailure);
        Assert.Equal("The provider refused the read.", commits.LiveFailureMessage);
        Assert.Empty(commits.Commits);
    }

    // GitHub and GitLab list the diff of every file with the changes of a commit, so a diff request needs no second read.
    [Fact]
    public async Task ListsTheFilesOfACommitAgainstItsFirstParent_AndAnswersTheDiffFromTheListing()
    {
        this._reader.ListsDiffs = true;
        var service = this.Service();

        var files = await service.GetCommitFilesAsync(ClientId, Identity, NewerCommit, default);
        var diff = await service.GetCommitFileDiffAsync(ClientId, Identity, files!.Revision.Key, NewerCommit, "src/codes.ts", default);

        Assert.Equal(PullRequestViewChangesOutcome.Answered, files.Outcome);
        Assert.Equal(new PullRequestViewRevision("head", "base"), files.Revision);
        Assert.Equal(NewerCommit, files.Commit);
        Assert.Equal(OlderCommit, files.CommitParent);
        Assert.Null(files.CompareTo);
        Assert.Equal(["src/codes.ts"], files.Files.Select(file => file.Path));
        Assert.Equal(PullRequestViewChangesOutcome.Answered, diff!.Outcome);
        Assert.Equal(PullRequestViewContentSource.Copy, diff.Source);
        Assert.Equal(NewerCommit, diff.Commit);
        Assert.Equal(0, this._reader.CommitFileDiffReads);
        Assert.Equal(0, this._reader.ChangesReads);
    }

    // Azure DevOps and Forgejo list no diffs, so ProPR reads the diff of a file of a commit when it is requested and keeps it.
    [Fact]
    public async Task ReadsTheDiffOfAFileOfACommitOnRequestAndKeepsIt()
    {
        var service = this.Service();
        var files = await service.GetCommitFilesAsync(ClientId, Identity, OlderCommit, default);

        var first = await service.GetCommitFileDiffAsync(ClientId, Identity, files!.Revision.Key, OlderCommit, "src/cart.ts", default);
        var second = await service.GetCommitFileDiffAsync(ClientId, Identity, files.Revision.Key, OlderCommit, "src/cart.ts", default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, second!.Source);
        Assert.Equal(1, this._reader.CommitFileDiffReads);
        Assert.Equal(new PullRequestViewRevision(OlderCommit, BaseCommit), this._reader.LastCommitRevision);
    }

    // A commit that the commit list of the pull request does not hold is refused before ProPR reads its changes, so a
    // request reads no content outside the history of the pull request.
    [Fact]
    public async Task RefusesACommitOutsideTheCommitList()
    {
        var service = this.Service();
        const string Outside = "dddddddddddddddddddddddddddddddddddddddd";

        var files = await service.GetCommitFilesAsync(ClientId, Identity, Outside, default);
        var diff = await service.GetCommitFileDiffAsync(ClientId, Identity, "head:base:", Outside, "src/cart.ts", default);

        Assert.Equal(PullRequestViewChangesOutcome.UnknownCommit, files!.Outcome);
        Assert.Equal(PullRequestViewChangesOutcome.UnknownCommit, diff!.Outcome);
        Assert.Equal(0, this._reader.CommitChangesReads);
        Assert.Equal(0, this._reader.CommitFileDiffReads);
    }

    [Fact]
    public async Task AnswersFileNotChanged_ForAPathOutsideTheFilesOfTheCommit()
    {
        var service = this.Service();

        var diff = await service.GetCommitFileDiffAsync(ClientId, Identity, "head:base:", NewerCommit, "src/cart.ts", default);

        Assert.Equal(PullRequestViewChangesOutcome.FileNotChanged, diff!.Outcome);
        Assert.Equal(0, this._reader.CommitFileDiffReads);
    }

    // A push gives the pull request a new revision. The diff request of a commit at the earlier revision receives the
    // current revision, and the copy no longer holds the commit list and the changes of the commits of the earlier one.
    [Fact]
    public async Task AnswersRevisionChanged_AndDeletesTheCommitPartsOfTheEarlierRevision_WhenTheHeadChanges()
    {
        this._reader.ListsDiffs = true;
        var service = this.Service();
        var files = await service.GetCommitFilesAsync(ClientId, Identity, NewerCommit, default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        this._reader.Head = "new-head";

        var diff = await service.GetCommitFileDiffAsync(ClientId, Identity, files!.Revision.Key, NewerCommit, "src/codes.ts", default);
        var again = await service.GetCommitsAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewChangesOutcome.RevisionChanged, diff!.Outcome);
        Assert.Equal("new-head", diff.Revision.HeadSha);
        Assert.Equal(PullRequestViewContentSource.Live, again!.Source);
        Assert.Equal(2, this._reader.CommitsReads);
        Assert.DoesNotContain(this._store.Parts, part => part.RevisionKey == files.Revision.Key);
    }

    private sealed partial class RecordingReader
    {
        public int CommitsReads { get; private set; }

        public int CommitChangesReads { get; private set; }

        public int CommitFileDiffReads { get; private set; }

        public PullRequestViewRevision? LastCommitRevision { get; private set; }

        // Thrown by the read of the commit list only.
        public PullRequestViewReadException? CommitsFailure { get; set; }

        public Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct)
        {
            this.CommitsReads++;
            if (this.CommitsFailure is { } failure)
            {
                throw failure;
            }

            return Task.FromResult(
                new PullRequestViewCommits(
                    [
                        new PullRequestViewCommit(NewerCommit, [OlderCommit], "Add the codes", false, "Bob", DateTimeOffset.UnixEpoch),
                        new PullRequestViewCommit(OlderCommit, [], "Start", false, "Bob", DateTimeOffset.UnixEpoch),
                    ],
                    false));
        }

        // The newer commit adds src/codes.ts. The older commit, whose listing names no parent, changes src/cart.ts against
        // the base commit.
        public Task<PullRequestViewChanges> ReadCommitChangesAsync(PullRequestViewTarget target, PullRequestViewCommit commit, CancellationToken ct)
        {
            this.CommitChangesReads++;
            var revision = new PullRequestViewRevision(commit.Sha, commit.Parents.Count > 0 ? commit.Parents[0] : BaseCommit);
            List<PullRequestViewChangedFile> files = commit.Sha == NewerCommit
                ? [new("src/codes.ts", null, ChangeType.Add, 3, 0)]
                : [new("src/cart.ts", null, ChangeType.Edit, 1, 1)];
            return Task.FromResult(new PullRequestViewChanges(revision, files, this.ListsDiffs ? files.Select(this.Diff).ToList() : []));
        }

        public Task<PullRequestViewFileDiff> ReadCommitFileDiffAsync(
            PullRequestViewTarget target,
            PullRequestViewRevision commit,
            PullRequestViewChangedFile file,
            CancellationToken ct)
        {
            this.CommitFileDiffReads++;
            this.LastCommitRevision = commit;
            return Task.FromResult(this.Diff(file));
        }
    }
}
