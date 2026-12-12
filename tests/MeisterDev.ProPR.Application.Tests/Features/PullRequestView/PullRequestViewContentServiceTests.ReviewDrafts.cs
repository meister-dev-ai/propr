// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.TestSupport;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     A review of the PR view: the check of a draft when the user writes it, the submission with one result per draft, the
///     drafts that stay after a refusal or an unconfirmed write, and comments on lines that a push moved.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private static readonly PullRequestReviewKey Review = new(WriterId, ClientId, Identity);

    private readonly MemoryReviewDraftStore _drafts = new();

    [Fact]
    public async Task CollectsDraftsWithoutATokenAndWithoutAWrite_AndRefusesATargetThatDoesNotExist()
    {
        this._reader.DiffBody = TwoHunks;
        this._reader.Threads = [FileThread("thread-1", "77")];
        var service = this.DraftService();

        var general = await service.AddAsync(Writer, Review, General("First."), default);
        var lines = await service.AddAsync(Writer, Review, OnLines(11, 12), default);
        var reply = await service.AddAsync(Writer, Review, ReplyTo("thread-1"), default);
        var unknownThread = await service.AddAsync(Writer, Review, ReplyTo("thread-9"), default);
        var outside = await service.AddAsync(Writer, Review, OnLines(14, 14), default);
        var status = await service.AddAsync(
            Writer, Review, new PullRequestReviewDraftContent(PullRequestCommentAction.Status, null, "thread-1", PullRequestThreadStatuses.Fixed), default);
        var viewer = await service.AddAsync(Writer with { MayWrite = false }, Review, General("First."), default);

        Assert.Equal(["const rate = 0.15;", "const cap = 50;"], lines!.Draft!.Content.AnchoredLines);
        Assert.Equal(PullRequestCommentRefusals.ThreadNotFound, unknownThread!.Refusal!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.LineOutsideDiff, outside!.Refusal!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.ActionUnsupported, status!.Refusal!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.CommentRole, viewer!.Refusal!.Refusal);
        Assert.Equal(
            [general!.Draft!.Id, lines.Draft.Id, reply!.Draft!.Id],
            (await service.ListAsync(Review, default))!.Select(draft => draft.Id));
        Assert.Empty(this._writer.Bodies);
        Assert.Empty(this._audit.ReceivedCalls());
    }

    [Fact]
    public async Task SubmittingPostsTheDraftsInTheirOrder_ReadsTheConversationOnceAfterwards_AndEmptiesTheReview()
    {
        this._reader.DiffBody = TwoHunks;
        this._reader.Threads = [FileThread("thread-1", "77")];
        var service = this.DraftService(Token(AllRepositoriesToken));
        await service.AddAsync(Writer, Review, General("First."), default);
        await service.AddAsync(Writer, Review, OnLines(11, 12), default);
        await service.AddAsync(Writer, Review, ReplyTo("thread-1"), default);
        var reads = this._reader.ConversationReads;

        var submission = await SubmitAllAsync(service);

        Assert.Equal(["First.", "On lines.", "A reply."], this._writer.Bodies);
        Assert.All(submission!.Results, result => Assert.True(result.Outcome.Succeeded));
        Assert.Empty(submission.Remaining);
        Assert.NotNull(submission.State);

        // One read before the reply for its thread, and one after the last draft.
        Assert.InRange(this._reader.ConversationReads - reads, 1, 2);
        this._audit.Received(2).PullRequestCommentPosted(Arg.Any<PullRequestCommentAudit>());
        this._audit.Received(1).PullRequestCommentReplied(Arg.Any<PullRequestCommentAudit>());
    }

    [Fact]
    public async Task ADraftThatTheSubmissionDoesNotListStaysInTheReview()
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        var shown = (await service.AddAsync(Writer, Review, General("Shown."), default))!.Draft!;
        var added = (await service.AddAsync(Writer, Review, General("Added in another window."), default))!.Draft!;

        var submission = await service.SubmitAsync(Writer, Review, [shown.Id, Guid.NewGuid()], default);

        Assert.Equal(["Shown."], this._writer.Bodies);
        Assert.Equal(shown.Id, Assert.Single(submission!.Results).DraftId);
        Assert.Equal((added.Id, PullRequestReviewDraftState.InReview), (Assert.Single(submission.Remaining).Id, submission.Remaining[0].State));
    }

    [Fact]
    public async Task ARefusedDraftStaysWithTheReason_AndTheNextDraftIsPosted()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.DraftService(Token(AllRepositoriesToken));
        var lines = (await service.AddAsync(Writer, Review, OnLines(11, 12), default))!.Draft!;
        await service.AddAsync(Writer, Review, General("Second."), default);
        this._reader.Head = "pushed-head";
        this._reader.DiffBody = "@@ -1 +1 @@\n-old\n+new\n";

        var submission = await SubmitAllAsync(service);

        Assert.Equal(["Second."], this._writer.Bodies);
        Assert.Equal([PullRequestCommentRefusals.RevisionChanged, null], submission!.Results.Select(result => result.Outcome.Refusal));
        var remaining = Assert.Single(submission.Remaining);
        Assert.Equal((lines.Id, PullRequestReviewDraftState.InReview), (remaining.Id, remaining.State));
        Assert.Equal(PullRequestCommentRefusals.RevisionChanged, remaining.Content.Refusal!.Code);
    }

    [Theory]
    [InlineData(PullRequestWriteFailure.TokenRefused)]
    [InlineData(PullRequestWriteFailure.Throttled)]
    public async Task ARefusalThatConcernsEveryDraft_EndsTheSubmission(PullRequestWriteFailure failure)
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        await service.AddAsync(Writer, Review, General("First."), default);
        await service.AddAsync(Writer, Review, General("Second."), default);
        this._writer.Failure = new PullRequestWriteException(failure, "The provider refused the request.");

        var submission = await SubmitAllAsync(service);

        Assert.Single(submission!.Results);
        Assert.Equal(2, submission.Remaining.Count);
        Assert.All(submission.Remaining, draft => Assert.Equal(PullRequestReviewDraftState.InReview, draft.State));
        Assert.Null(submission.State);
        Assert.Single(this._writer.Tokens);
    }

    [Fact]
    public async Task AnUnconfirmedDraftIsLeftOutOfASubmission_AndPostedOnlyByARequestForIt()
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        var draft = (await service.AddAsync(Writer, Review, General("First."), default))!.Draft!;
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, "The provider did not answer.");

        var first = await SubmitAllAsync(service);
        this._writer.Failure = null;
        var second = await SubmitAllAsync(service);

        Assert.Equal(PullRequestCommentRefusals.WriteUnconfirmed, Assert.Single(first!.Results).Outcome.Refusal);
        Assert.Empty(second!.Results);
        Assert.Equal(PullRequestReviewDraftState.Unconfirmed, Assert.Single(second.Remaining).State);
        Assert.Empty(this._writer.Bodies);

        var alone = await service.PostAsync(Writer, Review, draft.Id, default);
        var again = await service.PostAsync(Writer, Review, draft.Id, default);

        Assert.True(alone!.Succeeded);
        Assert.NotNull(alone.State);
        Assert.Null(again);
        Assert.Equal(["First."], this._writer.Bodies);
    }

    // The refusal of the second attempt leaves open whether the first one created the comment.
    [Fact]
    public async Task ARefusedRepetitionOfAnUnconfirmedDraft_LeavesItUnconfirmed()
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        var draft = (await service.AddAsync(Writer, Review, General("First."), default))!.Draft!;
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, "The provider did not answer.");
        await service.PostAsync(Writer, Review, draft.Id, default);
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.TokenRefused, "The provider refused the token.");

        var repeated = await service.PostAsync(Writer, Review, draft.Id, default);

        Assert.Equal(PullRequestCommentRefusals.TokenRefused, repeated!.Refusal);
        Assert.Equal(PullRequestReviewDraftState.Unconfirmed, Assert.Single((await service.ListAsync(Review, default))!).State);
    }

    // Another request posts the first draft. The second draft waits for it, so the comments keep their order.
    [Fact]
    public async Task ASubmissionEndsAtADraftThatAnotherRequestPosts()
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        var first = (await service.AddAsync(Writer, Review, General("First."), default))!.Draft!;
        await service.AddAsync(Writer, Review, General("Second."), default);
        Assert.NotNull(await this._drafts.ClaimAsync(Review, first.Id, false, default));

        var submission = await SubmitAllAsync(service);

        Assert.Empty(submission!.Results);
        Assert.Equal(2, submission.Remaining.Count);
        Assert.Empty(this._writer.Bodies);
    }

    [Fact]
    public async Task AChangeThatDoesNotFitTheDraft_IsRefused_AndKeepsTheDraft()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.DraftService(Token(AllRepositoriesToken));
        var quoted = OnLines(11, 12) with { Anchor = OnLines(11, 12).Anchor! with { Quote = "const rate = 0.15;" } };
        var lines = (await service.AddAsync(Writer, Review, quoted, default))!.Draft!;
        var longest = new string('x', PullRequestCommentService.MaxTextLength);

        Assert.NotNull((await service.UpdateAsync(Review, lines.Id, null, "fixed", false, default)).Error);
        Assert.NotNull((await service.UpdateAsync(Review, lines.Id, longest, null, false, default)).Error);
        Assert.Equal(lines, Assert.Single((await service.ListAsync(Review, default))!));

        Assert.Equal(longest, (await service.UpdateAsync(Review, lines.Id, longest, null, true, default)).Draft!.Content.Text);
    }

    // The same text stands above the lines as well, and the lines themselves did not move.
    [Fact]
    public async Task ACommentStaysOnItsLines_WhenTheTextAppearsTwice()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.DraftService(Token(AllRepositoriesToken));
        await service.AddAsync(Writer, Review, OnLines(11, 12), default);
        this._reader.Head = "pushed-head";
        this._reader.DiffBody = "@@ -0,0 +1,2 @@\n+const rate = 0.15;\n+const cap = 50;\n" + TwoHunks;

        await SubmitAllAsync(service);

        var anchor = Assert.Single(this._writer.Anchors);
        Assert.Equal(("pushed-head", 11, 12), (anchor.Revision.HeadSha, anchor.StartLine, anchor.Line));
    }

    [Fact]
    public async Task ACommentOnLinesFollowsItsLinesToANewRevision()
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.DraftService(Token(AllRepositoriesToken));
        await service.AddAsync(Writer, Review, OnLines(11, 12), default);
        this._reader.Head = "pushed-head";
        this._reader.DiffBody = TwoHunks.Replace("@@ -10,3 +10,4 @@", "@@ -10,3 +30,4 @@", StringComparison.Ordinal);

        var submission = await SubmitAllAsync(service);

        Assert.True(Assert.Single(submission!.Results).Outcome.Succeeded);
        var anchor = Assert.Single(this._writer.Anchors);
        Assert.Equal(("pushed-head", 31, 32), (anchor.Revision.HeadSha, anchor.StartLine, anchor.Line));
    }

    [Theory]
    [InlineData("@@ -10,2 +10,2 @@\n const items = cart.items;\n-const rate = 0.1;\n+const rate = 0.2;\n")]
    [InlineData("@@ -0,0 +1,2 @@\n+const rate = 0.15;\n+const cap = 50;\n@@ -20,0 +40,2 @@\n+const rate = 0.15;\n+const cap = 50;\n")]
    public async Task ACommentWhoseLinesChangedOrAppearSeveralTimes_StaysAsOutdated_AndCanBecomeAGeneralComment(string pushed)
    {
        this._reader.DiffBody = TwoHunks;
        var service = this.DraftService(Token(AllRepositoriesToken));
        var draft = (await service.AddAsync(Writer, Review, OnLines(11, 12), default))!.Draft!;
        this._reader.Head = "pushed-head";
        this._reader.DiffBody = pushed;

        var submission = await SubmitAllAsync(service);
        var outdated = Assert.Single(submission!.Remaining);
        var general = (await service.UpdateAsync(Review, draft.Id, null, null, true, default)).Draft;
        var posted = await SubmitAllAsync(service);

        Assert.Equal(PullRequestCommentRefusals.RevisionChanged, outdated.Content.Refusal!.Code);
        Assert.Empty(this._writer.Anchors);
        Assert.Equal((PullRequestCommentAction.Post, null), (general!.Content.Action, general.Content.Refusal));
        Assert.Empty(posted!.Remaining);
        Assert.Equal(["On lines."], this._writer.Bodies);
    }

    [Fact]
    public async Task AReviewBelongsToItsUser()
    {
        var service = this.DraftService(Token(AllRepositoriesToken));
        var draft = (await service.AddAsync(Writer, Review, General("First."), default))!.Draft!;
        var other = Review with { UserId = Guid.NewGuid() };

        Assert.Empty((await service.ListAsync(other, default))!);
        Assert.Equal(new PullRequestReviewDraftChanged(null), await service.UpdateAsync(other, draft.Id, "Changed.", null, false, default));
        Assert.Null(await service.PostAsync(Writer with { UserId = other.UserId }, other, draft.Id, default));
        Assert.Equal(0, await service.RemoveAsync(other, null, default));
        Assert.Equal("First.", Assert.Single((await service.ListAsync(Review, default))!).Content.Text);
    }

    private static PullRequestReviewDraftContent General(string text) => new(PullRequestCommentAction.Post, text);

    private static PullRequestReviewDraftContent ReplyTo(string threadKey) => new(PullRequestCommentAction.Reply, "A reply.", threadKey);

    private static PullRequestReviewDraftContent OnLines(int first, int last) =>
        new(PullRequestCommentAction.PostLine, "On lines.", Anchor: Line("src/cart.ts", PullRequestDiffSide.New, last) with { StartLine = first });

    private PullRequestReviewDraftService DraftService(params PersonalScmCredentialDto[] tokens)
    {
        var comments = this.CommentService(tokens);
        return new PullRequestReviewDraftService(
            this._drafts, comments, new PullRequestWriteAccess(this.Service(), this._tokens, this._protection, this._registry));
    }

    private static async Task<PullRequestReviewSubmission?> SubmitAllAsync(PullRequestReviewDraftService service)
    {
        var drafts = await service.ListAsync(Review, default);
        return await service.SubmitAsync(Writer, Review, [.. drafts?.Select(draft => draft.Id) ?? []], default);
    }
}
