// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

// The commit list and the changes of a commit belong to the revision of the pull request at which ProPR read them.
public sealed partial class PullRequestViewCopyStorePostgresTests
{
    private const string Commit = "2222222222222222222222222222222222222222";

    // The diffs that the listing of the files of a commit held are stored as diff parts of the commit, not as diffs of the
    // pull request. A diff above its limit keeps its size without content.
    [Fact]
    public async Task StoresTheDiffsOfTheFilesOfACommitAsDiffPartsOfTheCommit()
    {
        var key = await this.KeyAsync();
        var store = this.Store();

        await this.CompleteAsync(
            store,
            key,
            PullRequestViewCopyPart.CommitFiles(First.Key, Commit),
            new(
                "commit files",
                Diffs:
                [
                    new("src/cart.ts", "commit diff"),
                    new("src/large.ts", new string('x', (int)PullRequestViewCopyOptions.MaxDiffBytes + 1)),
                ]));
        var commitDiff = await store.ClaimAsync(
            key, PullRequestViewCopyPart.CommitDiff(First.Key, Commit, "src/cart.ts"), DateTimeOffset.MinValue, withContent: true, default);
        var large = await store.ClaimAsync(
            key, PullRequestViewCopyPart.CommitDiff(First.Key, Commit, "src/large.ts"), DateTimeOffset.MinValue, withContent: true, default);
        var pullRequestDiff = await store.ClaimAsync(key, CartDiff, DateTimeOffset.MinValue, withContent: true, default);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, commitDiff.Outcome);
        Assert.Equal("commit diff", commitDiff.Content);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, large.Outcome);
        Assert.False(large.ContentStored);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, pullRequestDiff.Outcome);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var kinds = await db.PullRequestViewCopyParts.Where(part => part.Copy!.ClientId == key.ClientId && part.FilePath != "")
            .Select(part => new { part.Kind, part.CompareTo })
            .ToListAsync();
        Assert.All(kinds, part => Assert.Equal((PullRequestViewCopyParts.CommitDiff, Commit), (part.Kind, part.CompareTo)));
    }

    // A new revision makes the commit list and the changes of the commits of the earlier revision useless, so a file list of
    // the new revision deletes them with the other parts of that revision.
    [Fact]
    public async Task AFileListOfANewRevisionDeletesTheCommitListAndTheChangesOfTheCommitsOfTheEarlierRevision()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Overview, new("overview", Revision: First, OverviewStamp: "stamp"));
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Commits(First.Key), new("commits"));
        await this.CompleteAsync(
            store, key, PullRequestViewCopyPart.CommitFiles(First.Key, Commit), new("commit files", Diffs: [new("src/cart.ts", "commit diff")]));
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.CommitDiff(First.Key, Commit, "src/codes.ts"), new("codes diff"));

        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Files(Second.Key, null), new("files", Revision: Second));

        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var parts = await db.PullRequestViewCopyParts.Where(part => part.Copy!.ClientId == key.ClientId)
            .Select(part => new { part.Kind, part.RevisionKey })
            .ToListAsync();
        Assert.Equal(new[] { (PullRequestViewCopyParts.Files, Second.Key) }, parts.Select(part => (part.Kind, part.RevisionKey)));
    }
}
