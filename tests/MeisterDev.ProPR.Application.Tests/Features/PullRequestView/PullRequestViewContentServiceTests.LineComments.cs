// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     A comment on lines reads the head of the pull request again, refuses another revision, a file outside the changes
///     and lines outside the hunks of their side, sends the checked lines at the revision of the request with the quote
///     appended, and takes the key of a new thread from the conversation read after the write.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    // Two hunks: lines 10 to 12 of the old side and 10 to 13 of the new side, then line 40 of the old side and line 41 of
    // the new side.
    private const string TwoHunks =
        "@@ -10,3 +10,4 @@\n const items = cart.items;\n-const rate = 0.1;\n+const rate = 0.15;\n+const cap = 50;\n return items;\n@@ -40 +41 @@\n-old\n+new\n";

    private static string RevisionKey { get; } = new PullRequestViewRevision("head", "base").Key;

    [Fact]
    public async Task ReadsTheHeadAgainBeforeALineComment_AndAnswersANewRevisionWithIt()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));
        await this.Service().GetStateAsync(ClientId, Identity, true, default);
        this._reader.Head = "pushed-head";

        var outcome = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 1), CommentText, default);

        // The overview in the copy was current, and the comment read it from the provider all the same.
        Assert.Equal(2, this._reader.OverviewReads);
        Assert.Equal(PullRequestCommentRefusals.RevisionChanged, outcome!.Refusal);
        Assert.Equal("pushed-head", outcome.Revision!.HeadSha);
        Assert.Empty(this._writer.Anchors);
        this._audit.Received(1).PullRequestCommentRefused(Arg.Any<PullRequestCommentAudit>(), "line_comment", PullRequestCommentRefusals.RevisionChanged);
    }

    [Fact]
    public async Task RefusesAFileOutsideTheChanges_LinesOutsideTheHunks_AndAFileWithoutADiff()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var notChanged = await service.PostLineAsync(Writer, ClientId, Identity, Line("README.md", PullRequestDiffSide.New, 1), CommentText, default);
        var afterHunk = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 14), CommentText, default);
        var oldSide = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.Old, 13), CommentText, default);
        var acrossHunks = await service.PostLineAsync(
            Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 41) with { StartLine = 12 }, CommentText, default);
        var oldLineOutside = await service.PostLineAsync(
            Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 10) with { OldLine = 30 }, CommentText, default);
        this._reader.DiffBody = string.Empty;
        var withoutDiff = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/pricing.ts", PullRequestDiffSide.New, 1), CommentText, default);

        foreach (var outcome in new[] { notChanged, afterHunk, oldSide, acrossHunks, oldLineOutside, withoutDiff })
        {
            Assert.Equal(PullRequestCommentRefusals.LineOutsideDiff, outcome!.Refusal);
        }

        Assert.Equal("The file is not part of the changes of this pull request.", notChanged!.Message);
        Assert.Equal("Line 14 of src/cart.ts is not part of the diff. Choose a line of the diff.", afterHunk!.Message);
        Assert.Equal("Lines 12 to 41 of src/cart.ts are not part of one hunk of the diff. Choose lines of the diff.", acrossHunks!.Message);
        Assert.Contains("no diff of this file", withoutDiff!.Message, StringComparison.Ordinal);
        Assert.Empty(this._writer.Anchors);
    }

    [Fact]
    public async Task PostsTheCheckedLinesAtTheRevisionOfTheRequest_WithThePathsOfTheFileListAndTheQuote()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.CommentService(Token(AllRepositoriesToken));
        var range = Line("src/pricing.ts", PullRequestDiffSide.Old, 12) with { StartLine = 10, Quote = "const rate = 0.1;" };
        var single = Line("src/cart.ts", PullRequestDiffSide.New, 11) with { StartLine = 11, OldLine = 10, StartColumn = 7, EndColumn = 11 };

        var rangeOutcome = await service.PostLineAsync(Writer, ClientId, Identity, range, CommentText, default);
        var singleOutcome = await service.PostLineAsync(Writer, ClientId, Identity, single, CommentText, default);

        Assert.True(rangeOutcome!.Succeeded);
        Assert.True(singleOutcome!.Succeeded);
        var onRange = this._writer.Anchors[0];
        Assert.Equal(new PullRequestViewRevision("head", "base"), onRange.Revision);
        Assert.Equal(("src/pricing.ts", "src/prices.ts", ChangeType.Rename), (onRange.Path, onRange.SidePath, onRange.ChangeType));
        Assert.Equal((10, 12), (onRange.StartLine, onRange.Line));
        Assert.Equal($"{CommentText}\n\n> ~~~\n> const rate = 0.1;\n> ~~~", this._writer.Bodies[0]);
        var onLine = this._writer.Anchors[1];
        Assert.Null(onLine.StartLine);
        Assert.Equal((10, 7, 11), (onLine.OldLine, onLine.StartColumn, onLine.EndColumn));
        Assert.Equal(CommentText, this._writer.Bodies[1]);
    }

    [Fact]
    public async Task TakesTheKeyOfTheNewThreadFromTheConversationReadAfterTheWrite()
    {
        // Forgejo numbers reviews and review comments separately, so a review summary can carry the id of the new comment.
        this._reader.Threads =
        [
            new PullRequestViewThread(
                "review-6001", null, PullRequestViewThreadKind.ReviewSummary, null, null, null, DateTimeOffset.UnixEpoch,
                [new PullRequestViewComment("6001", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Looks good.")], "APPROVED"),
            new PullRequestViewThread(
                "file:src/cart.ts:1:6001", null, PullRequestViewThreadKind.File, "src/cart.ts", 1, "Active", DateTimeOffset.UnixEpoch,
                [new PullRequestViewComment("6001", "alice", "Alice", null, false, DateTimeOffset.UnixEpoch, null, CommentText)]),
        ];
        var service = this.CommentService(Token(AllRepositoriesToken));

        var found = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 1), CommentText, default);
        this._writer.LineWritten = new PullRequestCommentWritten("6002", null);
        var notListed = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.Old, 1), CommentText, default);
        this._writer.LineWritten = new PullRequestCommentWritten("6003", "discussion-3");
        var fromWriter = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 1), CommentText, default);

        Assert.Equal("file:src/cart.ts:1:6001", found!.Written!.ThreadKey);
        Assert.NotNull(found.State);
        Assert.Null(notListed!.Written!.ThreadKey);
        Assert.Equal("discussion-3", fromWriter!.Written!.ThreadKey);
        this._audit.Received(1).PullRequestCommentPosted(
            Arg.Is<PullRequestCommentAudit>(audit => audit.ProviderThreadId == "file:src/cart.ts:1:6001" && audit.CommentId == "6001"));
    }

    [Fact]
    public async Task AnswersAPositionThatTheProviderRefused_AndAHeadThatMovedAtTheProvider()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));

        this._writer.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.AnchorRefused,
            "GitLab refused the comment on this line (HTTP 400). Load the changes again and choose the line.",
            providerStatus: 400);
        var refused = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 1), CommentText, default);
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.RevisionChanged, "GitLab reports another head.");
        var moved = await service.PostLineAsync(Writer, ClientId, Identity, Line("src/cart.ts", PullRequestDiffSide.New, 1), CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.AnchorRefused, refused!.Refusal);
        Assert.Equal(400, refused.ProviderStatus);
        Assert.Contains("HTTP 400", refused.Message, StringComparison.Ordinal);
        Assert.Equal(PullRequestCommentRefusals.RevisionChanged, moved!.Refusal);
        Assert.Equal("head", moved.Revision!.HeadSha);
        Assert.Contains("Forgejo reports a new revision", moved.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotesTheSelectionInAFenceLongerThanEveryRunOfTildesInIt()
    {
        Assert.Equal("Text", PullRequestCommentService.BuildLineBody("Text", "  "));
        Assert.Equal("Text\n\n> ~~~\n> a ~~ b\n> ~~~", PullRequestCommentService.BuildLineBody("Text", "a ~~ b"));
        Assert.Equal("Text\n\n> ~~~~~\n> ~~~~\n> x\n> ~~~~~", PullRequestCommentService.BuildLineBody("Text", "~~~~\r\nx\n"));
    }

    private static PullRequestLineCommentRequest Line(string path, PullRequestDiffSide side, int line) => new(RevisionKey, path, side, line);
}
