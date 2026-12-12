// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

// The reviewed marks of a user and the comparisons with the revisions of a pull request. The reader's current head is
// "head"; a mark at an earlier head commit is checked with the comparison of that commit, which the reader lists per
// commit.
public sealed partial class PullRequestViewContentServiceTests
{
    private static readonly Guid UserId = Guid.Parse("0f0f0f0f-0000-4000-8000-000000000006");

    [Fact]
    public async Task ReviewMarks_WithoutMarks_ReadNoProvider()
    {
        var marks = await this.Service(marks: new MemoryMarkStore()).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Empty(marks!.Marks);
        Assert.Null(marks.LastMarkedHeadSha);
        Assert.Equal(0, this._reader.OverviewReads);
    }

    [Fact]
    public async Task ReviewMarks_MarkAtTheCurrentHead_IsValidWithoutAComparison()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "head", 1);

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        var mark = Assert.Single(marks!.Marks);
        Assert.Equal(PullRequestReviewMarkStatus.Valid, mark.Status);
        Assert.Equal("head", marks.Revision.HeadSha);
        Assert.Null(marks.LastMarkedHeadSha);
        Assert.Equal(0, this._reader.ChangesReads);
    }

    // A push that changes a file ends its mark, under its path and as the old path of a renamed file. The other marks of
    // the same head stay valid, and the comparison is kept in the copy, so a second request reads no provider.
    [Fact]
    public async Task ReviewMarks_MarkAtAnEarlierHead_StaysValidUnlessTheComparisonListsItsFile()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "earlier", 1);
        store.Add("src/discounts.ts", "earlier", 2);
        store.Add("src/prices.ts", "earlier", 3);
        this._reader.Comparisons["earlier"] =
        [
            new PullRequestViewChangedFile("src/cart.ts", null, ChangeType.Edit, 1, 1),
            new PullRequestViewChangedFile("src/pricing.ts", "src/prices.ts", ChangeType.Rename, 0, 0),
        ];
        var service = this.Service(marks: store);

        var marks = await service.GetReviewMarksAsync(UserId, ClientId, Identity, true, default);
        await service.GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(
            [
                ("src/cart.ts", PullRequestReviewMarkStatus.Outdated),
                ("src/discounts.ts", PullRequestReviewMarkStatus.Valid),
                ("src/prices.ts", PullRequestReviewMarkStatus.Outdated),
            ],
            marks!.Marks.Select(mark => (mark.FilePath, mark.Status)));
        Assert.Equal("earlier", marks.LastMarkedHeadSha);
        Assert.Equal("earlier", this._reader.LastComparison);
        Assert.Equal(1, this._reader.ChangesReads);
    }

    [Fact]
    public async Task ReviewMarks_ComparisonFails_MarksAtTheEarlierHeadAreOutdated()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "earlier", 1);
        store.Add("src/discounts.ts", "head", 2);
        this._reader.ChangesFailure = new PullRequestViewReadException(
            PullRequestViewReadFailure.Failed, "The commit to compare with is no longer part of the history of the branch.");

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(
            [("src/cart.ts", PullRequestReviewMarkStatus.Outdated), ("src/discounts.ts", PullRequestReviewMarkStatus.Valid)],
            marks!.Marks.Select(mark => (mark.FilePath, mark.Status)));
        Assert.Equal(PullRequestViewLiveFailure.Failed, marks.LiveFailure);
        Assert.Equal("The commit to compare with is no longer part of the history of the branch.", marks.LiveFailureMessage);
    }

    [Fact]
    public async Task ReviewMarks_ProviderUnavailable_EveryMarkIsOutdated()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "head", 1);
        this._reader.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "The connection was refused.");

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(PullRequestReviewMarkStatus.Outdated, Assert.Single(marks!.Marks).Status);
        Assert.Equal(PullRequestViewLiveFailure.Refused, marks.LiveFailure);
    }

    // ProPR compares the ten newest earlier head commits. The mark at the oldest one is outdated without a comparison,
    // although no push changed its file.
    [Fact]
    public async Task ReviewMarks_ComparesTheTenNewestEarlierHeadsOnly()
    {
        var store = new MemoryMarkStore();
        for (var push = 1; push <= 11; push++)
        {
            store.Add($"src/file{push:00}.ts", $"push-{push:00}", push);
            this._reader.Comparisons[$"push-{push:00}"] = [];
        }

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(10, this._reader.ChangesReads);
        Assert.Equal(PullRequestReviewMarkStatus.Outdated, marks!.Marks.Single(mark => mark.HeadSha == "push-01").Status);
        Assert.All(marks.Marks.Where(mark => mark.HeadSha != "push-01"), mark => Assert.Equal(PullRequestReviewMarkStatus.Valid, mark.Status));
        Assert.Equal("push-11", marks.LastMarkedHeadSha);
    }

    // "Since my last review" compares with the newest mark that is not at the current head, so a mark set at the new head
    // keeps the comparison with the review before the push.
    [Fact]
    public async Task ReviewMarks_LastMarkedHead_IsTheNewestMarkBeforeTheCurrentHead()
    {
        var store = new MemoryMarkStore();
        store.Add("src/a.ts", "first", 1);
        store.Add("src/b.ts", "second", 2);
        store.Add("src/c.ts", "head", 3);
        this._reader.Comparisons["first"] = [];
        this._reader.Comparisons["second"] = [];

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal("second", marks!.LastMarkedHeadSha);
    }

    // A platform administrator without access to the content of the client reads no provider. The revision comes from
    // the copy, and the marks at earlier head commits are outdated.
    [Fact]
    public async Task ReviewMarks_WithoutProviderRead_TakeTheRevisionOfTheCopyAndCompareNothing()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "head", 1);
        store.Add("src/discounts.ts", "earlier", 2);
        this._reader.Comparisons["earlier"] = [];
        var service = this.Service(marks: store);
        await service.GetFilesAsync(null, ClientId, Identity, null, default);
        var reads = (this._reader.OverviewReads, this._reader.ChangesReads);

        var marks = await service.GetReviewMarksAsync(UserId, ClientId, Identity, false, default);

        Assert.Equal(
            [("src/cart.ts", PullRequestReviewMarkStatus.Valid), ("src/discounts.ts", PullRequestReviewMarkStatus.Outdated)],
            marks!.Marks.Select(mark => (mark.FilePath, mark.Status)));
        Assert.Equal(reads, (this._reader.OverviewReads, this._reader.ChangesReads));
    }

    // A rebase or a force push gives the pull request a new head, while the pull request changes the file in the same
    // way. The mark keeps its diff version and stays valid, and ProPR reads the file list of the current head but no
    // comparison.
    [Fact]
    public async Task ReviewMarks_MarkWithTheSameDiffVersionAfterARebase_IsValidWithoutAComparison()
    {
        var store = new MemoryMarkStore();
        this._reader.DiffVersions["src/cart.ts"] = "blob-before:blob-after";
        store.Add("src/cart.ts", "before-rebase", 1, CartVersion("blob-before:blob-after"));

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(PullRequestReviewMarkStatus.Valid, Assert.Single(marks!.Marks).Status);
        Assert.Empty(this._reader.ComparedWith);
        Assert.Equal(1, this._reader.ChangesReads);
    }

    // The pull request changes src/cart.ts differently than at the head commit of the mark, and the file list gives
    // src/discounts.ts no diff version any more. Both marks are outdated without a comparison, although the comparison
    // would not list the files.
    [Fact]
    public async Task ReviewMarks_MarkWithAnotherDiffVersion_IsOutdatedWithoutAComparison()
    {
        var store = new MemoryMarkStore();
        this._reader.DiffVersions["src/cart.ts"] = "blob-before:blob-changed";
        this._reader.Comparisons["earlier"] = [];
        store.Add("src/cart.ts", "earlier", 1, CartVersion("blob-before:blob-after"));
        store.Add(
            "src/discounts.ts", "earlier", 2,
            PullRequestReviewMarks.DiffVersionOf(new PullRequestViewChangedFile("src/discounts.ts", null, ChangeType.Add, DiffVersion: "-:blob-added")));

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(
            [("src/cart.ts", PullRequestReviewMarkStatus.Outdated), ("src/discounts.ts", PullRequestReviewMarkStatus.Outdated)],
            marks!.Marks.Select(mark => (mark.FilePath, mark.Status)));
        Assert.Empty(this._reader.ComparedWith);
    }

    [Fact]
    public async Task ReviewMarks_FileListFails_MarksWithADiffVersionAreOutdated()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "earlier", 1, CartVersion("blob-before:blob-after"));
        this._reader.ChangesFailure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab returned only part of the changes.");

        var marks = await this.Service(marks: store).GetReviewMarksAsync(UserId, ClientId, Identity, true, default);

        Assert.Equal(PullRequestReviewMarkStatus.Outdated, Assert.Single(marks!.Marks).Status);
        Assert.Equal("GitLab returned only part of the changes.", marks.LiveFailureMessage);
    }

    // A change of the marks at the current head takes the diff version of each file from the file list of the pull
    // request, and a file without a diff version gets none. A change at an earlier head commit of the revision list stores
    // no diff version.
    [Fact]
    public async Task SetReviewMarks_AtTheCurrentHead_StoresTheDiffVersionOfTheFileList()
    {
        var store = new MemoryMarkStore();
        this._reader.DiffVersions["src/cart.ts"] = "blob-before:blob-after";
        this._reader.Revisions.Add("earlier");
        var service = this.Service(marks: store);

        await service.SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/cart.ts", "src/discounts.ts"], [], true, default);
        await service.SetReviewMarksAsync(UserId, ClientId, Identity, "earlier", ["src/pricing.ts"], [], true, default);

        Assert.Equal(
            [
                ("src/cart.ts", "head", CartVersion("blob-before:blob-after")),
                ("src/discounts.ts", "head", null),
                ("src/pricing.ts", "earlier", null),
            ],
            store.Marks.OrderBy(mark => mark.FilePath, StringComparer.Ordinal).Select(mark => (mark.FilePath, mark.HeadSha, mark.DiffVersion)));
        Assert.Equal(1, this._reader.ChangesReads);
    }

    [Fact]
    public async Task SetReviewMarks_StoresTheChange_AndAnswersNotReachedForAPullRequestOutsideTheClient()
    {
        var store = new MemoryMarkStore();
        var service = this.Service(marks: store);

        var stored = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/cart.ts"], ["src/discounts.ts"], true, default);
        store.Full = true;
        var full = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/pricing.ts"], [], true, default);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs([]);
        var outside = await service.SetReviewMarksAsync(UserId, ClientId, Identity with { Number = 43 }, "head", ["src/cart.ts"], [], true, default);

        Assert.Equal(PullRequestReviewMarksUpdate.Stored, stored);
        Assert.Equal(PullRequestReviewMarksUpdate.NotReached, outside);
        Assert.Equal(PullRequestReviewMarksUpdate.TooManyMarks, full);
        Assert.Equal(["src/cart.ts"], store.Marks.Select(mark => mark.FilePath));
    }

    // A mark compares only commits of the pull request, so a change of the marks names the current head or a revision of
    // the revision list. Another commit is refused, and a change that only removes marks needs no check.
    [Fact]
    public async Task SetReviewMarks_AtACommitOutsideTheRevisions_IsRefused()
    {
        var store = new MemoryMarkStore();
        store.Add("src/discounts.ts", "head", 1);
        this._reader.Revisions.Add("c1");
        var service = this.Service(marks: store);

        var listed = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "c1", ["src/cart.ts"], [], true, default);
        var unknown = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "c9", ["src/pricing.ts"], [], true, default);
        var unmarked = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "c9", [], ["src/discounts.ts"], true, default);

        Assert.Equal(PullRequestReviewMarksUpdate.Stored, listed);
        Assert.Equal(PullRequestReviewMarksUpdate.UnknownRevision, unknown);
        Assert.Equal(PullRequestReviewMarksUpdate.Stored, unmarked);
        Assert.Equal([("src/cart.ts", "c1")], store.Marks.Select(mark => (mark.FilePath, mark.HeadSha)));
        Assert.Equal(1, this._reader.RevisionsReads);
    }

    [Fact]
    public async Task SetReviewMarks_RevisionsUnreadable_IsRefused()
    {
        var store = new MemoryMarkStore();
        this._reader.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo is not reachable.");

        var update = await this.Service(marks: store).SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/cart.ts"], [], true, default);

        Assert.Equal(PullRequestReviewMarksUpdate.RevisionUnreadable, update);
        Assert.Empty(store.Marks);
    }

    // Without a provider read, ProPR accepts only the head commit of the revision in the copy, which a content read
    // stored, and the change reads no provider.
    [Fact]
    public async Task SetReviewMarks_WithoutProviderRead_AcceptsOnlyTheHeadOfTheCopy()
    {
        var store = new MemoryMarkStore();
        this._reader.Revisions.Add("c1");
        var service = this.Service(marks: store);

        var beforeCopy = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/cart.ts"], [], false, default);
        await service.GetFilesAsync(null, ClientId, Identity, null, default);
        var reads = (this._reader.OverviewReads, this._reader.ChangesReads, this._reader.RevisionsReads);
        var head = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "head", ["src/cart.ts"], [], false, default);
        var listed = await service.SetReviewMarksAsync(UserId, ClientId, Identity, "c1", ["src/pricing.ts"], [], false, default);

        Assert.Equal(PullRequestReviewMarksUpdate.UnknownRevision, beforeCopy);
        Assert.Equal(PullRequestReviewMarksUpdate.Stored, head);
        Assert.Equal(PullRequestReviewMarksUpdate.UnknownRevision, listed);
        Assert.Equal([("src/cart.ts", "head", (string?)null)], store.Marks.Select(mark => (mark.FilePath, mark.HeadSha, mark.DiffVersion)));
        Assert.Equal(reads, (this._reader.OverviewReads, this._reader.ChangesReads, this._reader.RevisionsReads));
    }

    // A force push can remove the head commit of a mark from the revision list. The head was a revision when the user
    // marked the file, so the comparison with it stays accepted for that user, without a read of the revision list, and
    // stays refused for a caller without marks.
    [Fact]
    public async Task Files_ComparisonWithTheHeadOfAMarkOfTheCaller_IsAccepted()
    {
        var store = new MemoryMarkStore();
        store.Add("src/cart.ts", "gone", 1);
        this._reader.Comparisons["gone"] = [new PullRequestViewChangedFile("src/cart.ts", null, ChangeType.Edit, 1, 1)];
        var service = this.Service(marks: store);

        var files = await service.GetFilesAsync(UserId, ClientId, Identity, "gone", default);
        var diff = await service.GetFileDiffAsync(UserId, ClientId, Identity, files!.Revision.Key, "src/cart.ts", "gone", default);
        var readsByTheUser = this._reader.RevisionsReads;
        var withoutUser = await service.GetFilesAsync(null, ClientId, Identity, "gone", default);

        Assert.Equal(PullRequestViewChangesOutcome.Answered, files.Outcome);
        Assert.Equal("gone", files.CompareTo);
        Assert.Equal(PullRequestViewChangesOutcome.Answered, diff!.Outcome);
        Assert.Equal("src/cart.ts", diff.Diff!.Path);
        Assert.Equal(0, readsByTheUser);
        Assert.Equal(PullRequestViewChangesOutcome.UnknownComparison, withoutUser!.Outcome);
    }

    // The revision list of the pull request admits a comparison with any of its commits. The list is read once and kept in
    // the copy, and a reviewed head needs no revision list.
    [Fact]
    public async Task Files_ComparisonWithARevisionOfThePullRequest_IsAccepted_AndAnotherCommitIsRefused()
    {
        this._reviews.ReadReviewedHeadsAsync(ClientId, Identity, Arg.Any<CancellationToken>()).Returns([ReviewedHead]);
        this._reader.Revisions.AddRange(["c2", "c1"]);
        var service = this.Service();

        var reviewed = await service.GetFilesAsync(null, ClientId, Identity, ReviewedHead, default);
        var readsAfterReviewed = this._reader.RevisionsReads;
        var listed = await service.GetFilesAsync(null, ClientId, Identity, "c1", default);
        var unknown = await service.GetFilesAsync(null, ClientId, Identity, "c9", default);
        var revisions = await service.GetRevisionsAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewChangesOutcome.Answered, reviewed!.Outcome);
        Assert.Equal(0, readsAfterReviewed);
        Assert.Equal(PullRequestViewChangesOutcome.Answered, listed!.Outcome);
        Assert.Equal("c1", listed.CompareTo);
        Assert.Equal(PullRequestViewChangesOutcome.UnknownComparison, unknown!.Outcome);
        Assert.Equal(["head", "c2", "c1"], revisions!.Revisions.Select(revision => revision.HeadSha));
        Assert.Equal(1, this._reader.RevisionsReads);
    }

    // A force push gives the pull request a new head and removes the commit of the comparison from the revision list. The
    // diff request of the earlier file list receives the current revision, so the browser loads the file list again, and
    // not the refusal of an unknown comparison.
    [Fact]
    public async Task FileDiff_ForcePushRemovedTheComparison_AnswersRevisionChanged()
    {
        this._reader.Revisions.Add("c1");
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, "c1", default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        this._reader.Head = "new-head";
        this._reader.Revisions.Clear();
        this._reader.Revisions.Add("new-head");

        var diff = await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "src/cart.ts", "c1", default);

        Assert.Equal(PullRequestViewChangesOutcome.Answered, files.Outcome);
        Assert.Equal(PullRequestViewChangesOutcome.RevisionChanged, diff!.Outcome);
        Assert.Equal("new-head", diff.Revision.HeadSha);
    }

    // The diff version of a mark on the edited file src/cart.ts of the reader, whose file list gives it the diff version.
    private static string CartVersion(string diffVersion) =>
        PullRequestReviewMarks.DiffVersionOf(new PullRequestViewChangedFile("src/cart.ts", null, ChangeType.Edit, 1, 1, diffVersion))!;

    // Keeps the marks of one user and pull request in memory.
    private sealed class MemoryMarkStore : IPullRequestReviewMarkStore
    {
        public List<PullRequestReviewMark> Marks { get; } = [];

        // Refuses every change as above the limit of marks.
        public bool Full { get; set; }

        public void Add(string path, string head, int minute, string? diffVersion = null) =>
            this.Marks.Add(new PullRequestReviewMark(path, head, DateTimeOffset.UnixEpoch.AddMinutes(minute), diffVersion));

        public Task<IReadOnlyList<PullRequestReviewMark>> ReadAsync(Guid userId, Guid clientId, PullRequestIdentity identity, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PullRequestReviewMark>>(this.Marks.ToList());

        public Task<bool> SetAsync(
            Guid userId,
            Guid clientId,
            PullRequestIdentity identity,
            string headSha,
            IReadOnlyDictionary<string, string?> marked,
            IReadOnlyCollection<string> unmarked,
            DateTimeOffset now,
            CancellationToken ct)
        {
            if (this.Full)
            {
                return Task.FromResult(false);
            }

            this.Marks.RemoveAll(mark => marked.ContainsKey(mark.FilePath) || unmarked.Contains(mark.FilePath));
            this.Marks.AddRange(marked.Select(change => new PullRequestReviewMark(change.Key, headSha, now, change.Value)));
            return Task.FromResult(true);
        }

        public Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(0);
    }
}
