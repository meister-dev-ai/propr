// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The comment service edits and deletes only comments whose author in the conversation that ProPR read is the account
///     of the covering token, checks the comment and the kind of its thread before the provider is called, and answers a
///     deletion with the key of the thread that holds the other comments of the thread.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string EditedText = "Please rename the variable to rate.";

    private static readonly PullRequestCommentCapabilities OwnCommentCapabilities = new([], "No status.")
    {
        EditableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
        DeletableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
    };

    [Fact]
    public async Task EditsACommentOfTheTokensAccount_ComparedWithoutCase_AndSendsTheTextUnchanged()
    {
        this._reader.Threads = [GeneralThread("comment-1001", UserComment("1001", " Alice "))];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.EditOwnAsync(Writer, ClientId, Identity, "comment-1001", "1001", EditedText, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(new PullRequestCommentWritten("1001", "comment-1001"), outcome.Written);
        Assert.NotNull(outcome.State);
        var (comment, body) = Assert.Single(this._writer.Edits);
        Assert.Equal("1001", comment.CommentId);
        Assert.Equal(EditedText, body);
        Assert.Equal($"token-{AllRepositoriesToken}", Assert.Single(this._writer.Tokens));
        this._audit.Received(1).PullRequestCommentEdited(
            Arg.Is<PullRequestCommentAudit>(audit =>
                audit.CommentId == "1001" && audit.ProviderThreadId == "comment-1001" && audit.CredentialId == AllRepositoriesToken));
    }

    [Fact]
    public async Task RefusesTheCommentOfAnotherAccount_WithoutCallingTheProvider()
    {
        // The provider would accept the write, because accounts with write access may change the comments of others.
        this._reader.Threads = [FileThread("file:src/cart.ts:5:77", "77")];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var edit = await service.EditOwnAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", "77", EditedText, default);
        var delete = await service.DeleteOwnAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", "77", default);

        Assert.Equal(PullRequestCommentRefusals.NotOwnComment, edit!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.NotOwnComment, delete!.Refusal);
        Assert.Equal("You can edit and delete only comments of the account alice of your token Forgejo work.", edit.Message);
        Assert.Empty(this._writer.Edits);
        Assert.Empty(this._writer.Deletions);
        Assert.Empty(this._writer.Tokens);
        this._audit.Received(1).PullRequestCommentRefused(
            Arg.Is<PullRequestCommentAudit>(audit => audit.CommentId == "77"), "edit", PullRequestCommentRefusals.NotOwnComment);
        this._audit.Received(1).PullRequestCommentRefused(
            Arg.Is<PullRequestCommentAudit>(audit => audit.CommentId == "77"), "delete", PullRequestCommentRefusals.NotOwnComment);
    }

    [Fact]
    public async Task RefusesACommentThatTheThreadDoesNotHold_AndAThreadThatTheConversationDoesNotHold()
    {
        // The comment id 1002 belongs to another thread; the comment is looked up in the thread of the request.
        this._reader.Threads =
        [
            GeneralThread("comment-1001", UserComment("1001", "alice")),
            GeneralThread("comment-1002", UserComment("1002", "alice")),
        ];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var otherThread = await service.EditOwnAsync(Writer, ClientId, Identity, "comment-1001", "1002", EditedText, default);
        var missingThread = await service.DeleteOwnAsync(Writer, ClientId, Identity, "comment-9999", "9999", default);

        Assert.Equal(PullRequestCommentRefusals.CommentNotFound, otherThread!.Refusal);
        Assert.Equal("The comment no longer exists.", otherThread.Message);
        Assert.Equal(PullRequestCommentRefusals.ThreadNotFound, missingThread!.Refusal);
        Assert.Empty(this._writer.Tokens);
    }

    [Fact]
    public async Task RefusesEntriesOfTheProviderAndKindsOfThreadWithoutTheAction()
    {
        this._reader.Threads =
        [
            new PullRequestViewThread(
                "activity-1", null, PullRequestViewThreadKind.Activity, null, null, null, DateTimeOffset.UnixEpoch,
                [new PullRequestViewComment("1", "alice", "Alice", null, true, DateTimeOffset.UnixEpoch, null, "alice pushed 1 commit")]),
            new PullRequestViewThread(
                "review-31", null, PullRequestViewThreadKind.ReviewSummary, null, null, null, DateTimeOffset.UnixEpoch, [UserComment("31", "alice")],
                "COMMENT"),
        ];
        this._writer.Capabilities = OwnCommentCapabilities with
        {
            EditableKinds = [.. PullRequestCommentCapabilities.GeneralAndFileThreads, PullRequestViewThreadKind.ReviewSummary],
        };
        var service = this.CommentService(Token(AllRepositoriesToken));

        var activity = await service.EditOwnAsync(Writer, ClientId, Identity, "activity-1", "1", EditedText, default);
        var deleteSummary = await service.DeleteOwnAsync(Writer, ClientId, Identity, "review-31", "31", default);
        var editSummary = await service.EditOwnAsync(Writer, ClientId, Identity, "review-31", "31", EditedText, default);

        Assert.Equal(PullRequestCommentRefusals.ActionUnsupported, activity!.Refusal);
        Assert.Equal("Entries that the provider wrote itself cannot be edited or deleted.", activity.Message);
        Assert.Equal(PullRequestCommentRefusals.ActionUnsupported, deleteSummary!.Refusal);
        Assert.Equal("ProPR cannot delete this kind of comment on Forgejo.", deleteSummary.Message);
        Assert.True(editSummary!.Succeeded);
        Assert.Empty(this._writer.Deletions);
        Assert.Equal("31", Assert.Single(this._writer.Edits).Comment.CommentId);
    }

    [Fact]
    public async Task ChecksTheRoleBeforeTheComment()
    {
        this._reader.Threads = [GeneralThread("comment-1001", UserComment("1001", "alice"))];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.DeleteOwnAsync(new PullRequestCommentCaller(WriterId, false), ClientId, Identity, "comment-1001", "1001", default);

        Assert.Equal(PullRequestCommentRefusals.CommentRole, outcome!.Refusal);
        Assert.Empty(this._writer.Tokens);
    }

    [Fact]
    public async Task AnswersADeletionOnForgejoWithTheThreadAtTheSameLineThatHoldsTheOtherComments()
    {
        // Forgejo has no thread object: the key of a thread on a line holds its first comment, so it changes when the
        // first comment is deleted. A review summary and a thread on another line that carry the id of the remaining
        // comment are listed first and are not taken.
        var otherPlaces = new List<PullRequestViewThread>
        {
            new(
                "review-78", null, PullRequestViewThreadKind.ReviewSummary, null, null, null, DateTimeOffset.UnixEpoch, [UserComment("78", "bob")],
                "APPROVED"),
            new(
                "file:src/cart.ts:9:78", null, PullRequestViewThreadKind.File, "src/cart.ts", 9, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("78", "bob")]),
        };
        this._reader.Threads =
        [
            .. otherPlaces,
            new PullRequestViewThread(
                "file:src/cart.ts:5:77", null, PullRequestViewThreadKind.File, "src/cart.ts", 5, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("77", "alice"), UserComment("78", "bob")]),
        ];
        this._writer.Capabilities = OwnCommentCapabilities;
        this._writer.AfterChange = () => this._reader.Threads =
        [
            .. otherPlaces,
            new PullRequestViewThread(
                "file:src/cart.ts:5:78", null, PullRequestViewThreadKind.File, "src/cart.ts", 5, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("78", "bob")]),
        ];
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.DeleteOwnAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", "77", default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(new PullRequestCommentWritten("77", "file:src/cart.ts:5:78"), outcome.Written);
        Assert.Equal("77", Assert.Single(this._writer.Deletions).CommentId);
        this._audit.Received(1).PullRequestCommentDeleted(
            Arg.Is<PullRequestCommentAudit>(audit =>
                audit.CommentId == "77" && audit.ProviderThreadId == "file:src/cart.ts:5:77"));
    }

    [Fact]
    public async Task KeepsTheKeyOfAThreadWithAThreadObject_AlsoWhenAnEarlierThreadHoldsTheSameCommentIds()
    {
        // Azure DevOps numbers the comments of every thread from 1, so thread 11 holds comments with the ids of thread 12.
        this._reader.Threads =
        [
            new PullRequestViewThread(
                "11", "11", PullRequestViewThreadKind.General, null, null, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("1", "bob"), UserComment("2", "bob")]),
            new PullRequestViewThread(
                "12", "12", PullRequestViewThreadKind.File, "src/cart.ts", 5, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("1", "alice"), UserComment("2", "bob")]),
        ];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.DeleteOwnAsync(Writer, ClientId, Identity, "12", "1", default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(new PullRequestCommentWritten("1", "12"), outcome.Written);
        Assert.Equal("12", Assert.Single(this._writer.Threads).ThreadId);
    }

    [Fact]
    public async Task RecordsTheCommentOfARefusalOfTheProvider()
    {
        this._reader.Threads = [GeneralThread("comment-1001", UserComment("1001", "alice"))];
        this._writer.Capabilities = OwnCommentCapabilities;
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, "Forgejo answered 503.", providerStatus: 503);
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.DeleteOwnAsync(Writer, ClientId, Identity, "comment-1001", "1001", default);

        Assert.Equal(PullRequestCommentRefusals.WriteUnconfirmed, outcome!.Refusal);
        this._audit.Received(1).PullRequestCommentRefused(
            Arg.Is<PullRequestCommentAudit>(audit => audit.CommentId == "1001" && audit.ProviderThreadId == "comment-1001"), "delete",
            PullRequestCommentRefusals.WriteUnconfirmed);
    }

    [Fact]
    public async Task AnswersADeletionWithoutAThreadKeyWhenNoCommentOfTheThreadRemains()
    {
        this._reader.Threads = [GeneralThread("comment-1001", UserComment("1001", "alice"))];
        this._writer.Capabilities = OwnCommentCapabilities;
        this._writer.AfterChange = () => this._reader.Threads = [];
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.DeleteOwnAsync(Writer, ClientId, Identity, "comment-1001", "1001", default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(new PullRequestCommentWritten("1001", null), outcome.Written);
        Assert.NotNull(outcome.State);
    }

    [Fact]
    public async Task ReportsACommentThatTheProviderDidNotFind_AndReadsTheConversationAgain()
    {
        this._reader.Threads = [GeneralThread("comment-1001", UserComment("1001", "alice"))];
        this._writer.Capabilities = OwnCommentCapabilities;
        this._writer.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.NotFound, "Forgejo did not find the target of the write.", providerStatus: 404);
        var service = this.CommentService(Token(AllRepositoriesToken));
        var readsBefore = this._reader.ConversationReads;

        var outcome = await service.EditOwnAsync(Writer, ClientId, Identity, "comment-1001", "1001", EditedText, default);

        Assert.Equal(PullRequestCommentRefusals.CommentNotFound, outcome!.Refusal);
        Assert.Equal(404, outcome.ProviderStatus);
        Assert.Contains("did not find the comment with your token Forgejo work", outcome.Message, StringComparison.Ordinal);
        Assert.True(this._reader.ConversationReads > readsBefore + 1);
        this._audit.Received(1).PullRequestCommentRefused(
            Arg.Is<PullRequestCommentAudit>(audit => audit.CommentId == "1001"), "edit", PullRequestCommentRefusals.CommentNotFound);
    }

    [Fact]
    public async Task KeepsTheReviewOfAForgejoCommentInTheStoredCopyOfTheConversation()
    {
        // The writer of Forgejo deletes a review comment through its review, which the reader records on the comment and
        // which a deletion within a minute of the last read takes from the stored copy.
        this._reader.Threads =
        [
            new PullRequestViewThread(
                "file:src/cart.ts:5:77", null, PullRequestViewThreadKind.File, "src/cart.ts", 5, "Active", DateTimeOffset.UnixEpoch,
                [UserComment("77", "alice") with { ReviewId = "31" }]),
        ];
        this._writer.Capabilities = OwnCommentCapabilities;
        var service = this.CommentService(Token(AllRepositoriesToken));
        await this.Service().GetThreadsAsync(ClientId, Identity, default);
        var readsBefore = this._reader.ConversationReads;

        var outcome = await service.DeleteOwnAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", "77", default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal("31", Assert.Single(this._writer.Deletions).ReviewId);

        // The lookup of the comment took the copy; the provider was read again only after the deletion.
        Assert.Equal(readsBefore + 1, this._reader.ConversationReads);
    }

    private static PullRequestViewComment UserComment(string id, string login) =>
        new(id, login, login.Trim(), null, false, DateTimeOffset.UnixEpoch, null, $"Comment {id}.");

    private static PullRequestViewThread GeneralThread(string key, PullRequestViewComment comment) =>
        new(key, null, PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch, [comment]);
}
