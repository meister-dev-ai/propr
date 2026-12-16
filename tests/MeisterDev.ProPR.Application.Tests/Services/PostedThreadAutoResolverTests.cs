// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class PostedThreadAutoResolverTests
{
    private readonly IScmProviderRegistry providers = Substitute.For<IScmProviderRegistry>();
    private readonly IReviewThreadStatusWriter statusWriter = Substitute.For<IReviewThreadStatusWriter>();
    private readonly IReviewThreadReplyPublisher replies = Substitute.For<IReviewThreadReplyPublisher>();
    private readonly IPostedCommentOriginStore origins = Substitute.For<IPostedCommentOriginStore>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);
    private readonly List<string> writes = [];

    public PostedThreadAutoResolverTests()
    {
        this.providers.GetReviewThreadStatusWriter(Arg.Any<ScmProvider>()).Returns(this.statusWriter);
        this.providers.GetReviewThreadReplyPublisher(Arg.Any<ScmProvider>()).Returns(this.replies);
        this.statusWriter.ResolveThreadAsync(default, default!, default)
            .ReturnsForAnyArgs(call =>
            {
                this.writes.Add("resolve " + call.Arg<ReviewThreadRef>()?.ExternalThreadId);
                return Task.CompletedTask;
            });
        this.replies.ReplyAsync(default, default!, default!, default)
            .ReturnsForAnyArgs(call =>
            {
                this.writes.Add("reply " + call.Arg<ReviewThreadRef>()?.ExternalThreadId);
                return Task.FromResult<string?>("note-" + call.Arg<ReviewThreadRef>()?.ExternalThreadId);
            });
    }

    [Fact]
    public async Task ResolvesOnlyThreadsWhoseFindingsAreAllInTheConfiguredSeverities()
    {
        var result = new ReviewResult(
            "Summary.",
            [
                new ReviewComment("src/A.cs", 2, CommentSeverity.Suggestion, "Rename."),
                new ReviewComment("src/b.cs", 5, CommentSeverity.Suggestion, "Extract."),
                new ReviewComment("src/b.cs", 5, CommentSeverity.Error, "Throws."),
            ]);
        var diagnostics = Posted(
            new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2),
            new PostedReviewCommentRef("c1b", "t1", "src/a.cs", 2),
            new PostedReviewCommentRef("c2", "t2", "src/b.cs", 5),
            new PostedReviewCommentRef("c3", null, "src/a.cs", 2),
            new PostedReviewCommentRef("c4", "t4", null, 2),
            new PostedReviewCommentRef("c5", "t5", "src/a.cs", 0));
        var resolved = new HashSet<string>();

        await this.Resolver().ResolveAsync(
            this.job, result, diagnostics, [CommentSeverity.Suggestion], resolved, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(["resolve t1", "reply t1"], this.writes);
        Assert.Equal(["t1"], resolved);
        await this.replies.Received(1).ReplyAsync(
            this.job.ClientId,
            Arg.Is<ReviewThreadRef>(thread => thread.FilePath == "src/a.cs" && thread.LineNumber == 2),
            PostedThreadAutoResolver.AutoResolvedNote,
            Arg.Any<CancellationToken>());
        await this.origins.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Single().ProviderThreadId == "t1" && entries.Single().ProviderCommentId == "note-t1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DoesNothingWithoutPostedCommentsOrConfiguredSeverities()
    {
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 2, CommentSeverity.Suggestion, "Rename.")]);

        await this.Resolver().ResolveAsync(
            this.job, result, Posted(), [CommentSeverity.Suggestion], new HashSet<string>(), _ => Task.CompletedTask, CancellationToken.None);
        await this.Resolver().ResolveAsync(
            this.job, result, Posted(new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2)), [], new HashSet<string>(),
            _ => Task.CompletedTask, CancellationToken.None);

        Assert.Empty(this.writes);
        this.providers.DidNotReceiveWithAnyArgs().GetReviewThreadStatusWriter(default);
    }

    [Fact]
    public async Task AProviderWithoutResolutionSupportResolvesNothing()
    {
        this.providers.GetReviewThreadStatusWriter(Arg.Any<ScmProvider>()).Throws(new NotSupportedException());
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 2, CommentSeverity.Suggestion, "Rename.")]);
        var resolved = new HashSet<string>();

        await this.Resolver().ResolveAsync(
            this.job, result, Posted(new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2)), [CommentSeverity.Suggestion], resolved,
            _ => Task.CompletedTask, CancellationToken.None);

        Assert.Empty(resolved);
        Assert.Empty(this.writes);
    }

    [Fact]
    public async Task AFailedResolutionLeavesTheThreadUnreportedAndWithoutANote()
    {
        this.statusWriter.ResolveThreadAsync(default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("refused"));
        var result = new ReviewResult(
            "Summary.",
            [
                new ReviewComment("src/a.cs", 2, CommentSeverity.Suggestion, "Rename."),
                new ReviewComment("src/a.cs", 3, CommentSeverity.Suggestion, "Inline."),
            ]);
        var resolved = new HashSet<string>();

        await this.Resolver().ResolveAsync(
            this.job, result,
            Posted(new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2), new PostedReviewCommentRef("c2", "t2", "src/a.cs", 3)),
            [CommentSeverity.Suggestion], resolved, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Empty(resolved);
        await this.replies.DidNotReceiveWithAnyArgs().ReplyAsync(default, default!, default!, default);
        await this.statusWriter.ReceivedWithAnyArgs(2).ResolveThreadAsync(default, default!, default);
    }

    [Fact]
    public async Task AFailedNoteKeepsTheThreadReportedAsResolved()
    {
        this.replies.ReplyAsync(default, default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("refused"));
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 2, CommentSeverity.Suggestion, "Rename.")]);
        var resolved = new HashSet<string>();

        await this.Resolver().ResolveAsync(
            this.job, result, Posted(new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2)), [CommentSeverity.Suggestion], resolved,
            _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(["t1"], resolved);
        await this.origins.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
    }

    [Fact]
    public async Task AStopFoundBeforeTheNoteEndsTheResolutionWithTheThreadReported()
    {
        var checks = 0;
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 2, CommentSeverity.Suggestion, "Rename.")]);
        var resolved = new HashSet<string>();

        await Assert.ThrowsAsync<OperationCanceledException>(() => this.Resolver().ResolveAsync(
            this.job, result, Posted(new PostedReviewCommentRef("c1", "t1", "src/a.cs", 2)), [CommentSeverity.Suggestion], resolved,
            _ => ++checks == 2 ? throw new OperationCanceledException() : Task.CompletedTask,
            CancellationToken.None));

        Assert.Equal(["resolve t1"], this.writes);
        Assert.Equal(["t1"], resolved);
    }

    private static ReviewCommentPostingDiagnosticsDto Posted(params PostedReviewCommentRef[] comments)
    {
        return ReviewCommentPostingDiagnosticsDto.Empty() with { PostedComments = comments };
    }

    private PostedThreadAutoResolver Resolver()
    {
        var recorder = new PostedReviewCommentRecorder(this.origins, Substitute.For<IPostedFindingIndex>(), NullLogger<PostedReviewCommentRecorder>.Instance);
        return new PostedThreadAutoResolver(this.providers, recorder, NullLogger<PostedThreadAutoResolver>.Instance);
    }
}
