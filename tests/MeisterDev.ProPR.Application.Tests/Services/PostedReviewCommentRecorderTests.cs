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

public sealed class PostedReviewCommentRecorderTests
{
    private readonly IPostedCommentOriginStore origins = Substitute.For<IPostedCommentOriginStore>();
    private readonly IPostedFindingIndex index = Substitute.For<IPostedFindingIndex>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);

    [Fact]
    public async Task RecordCommentOrigins_RecordsEachCommentThatCarriesAProviderId()
    {
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments =
            [
                new PostedReviewCommentRef("c1", "t1", "src/a.cs", 4),
                new PostedReviewCommentRef(" ", "t2", "src/b.cs", 5),
                new PostedReviewCommentRef("c3", null, null, null, PostedReviewCommentKind.Summary),
            ],
        };

        await this.Recorder().RecordCommentOriginsAsync(this.job, diagnostics, CancellationToken.None);

        await this.origins.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 2
                && entries[0].ProviderCommentId == "c1" && entries[0].ProviderThreadId == "t1"
                && entries[1].ProviderCommentId == "c3" && entries[1].ProviderThreadId == null
                && entries.All(entry => entry.JobId == this.job.Id && entry.ClientId == this.job.ClientId
                                                                   && entry.RepositoryId == "repo" && entry.PullRequestId == 7)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordCommentOrigins_WritesNothingWithoutAProviderCommentId()
    {
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments = [new PostedReviewCommentRef("", "t1", "src/a.cs", 4)],
        };

        await this.Recorder().RecordCommentOriginsAsync(this.job, diagnostics, CancellationToken.None);
        await this.Recorder().RecordCommentOriginsAsync(this.job, ReviewCommentPostingDiagnosticsDto.Empty(), CancellationToken.None);

        await this.origins.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
    }

    [Fact]
    public async Task RecordCommentOrigins_KeepsAFailedWriteFromTheCaller()
    {
        this.origins.RecordAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("store down"));
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments = [new PostedReviewCommentRef("c1", "t1", "src/a.cs", 4)],
        };

        await this.Recorder().RecordCommentOriginsAsync(this.job, diagnostics, CancellationToken.None);
    }

    [Fact]
    public async Task RecordCommentOrigins_PassesOnAFailureAfterTheTokenWasCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        this.origins.RecordAsync(default!, default).ThrowsAsyncForAnyArgs(new OperationCanceledException());
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments = [new PostedReviewCommentRef("c1", "t1", "src/a.cs", 4)],
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            this.Recorder().RecordCommentOriginsAsync(this.job, diagnostics, cancelled.Token));
    }

    [Fact]
    public async Task RecordReplyOrigin_RecordsTheReplyUnderItsThread()
    {
        await this.Recorder().RecordReplyOriginAsync(this.job, "t9", "c9", CancellationToken.None);
        await this.Recorder().RecordReplyOriginAsync(this.job, "t9", null, CancellationToken.None);

        await this.origins.Received(1).RecordAsync(
            Arg.Is<IReadOnlyList<PostedCommentOriginEntry>>(entries =>
                entries.Count == 1 && entries[0].ProviderThreadId == "t9" && entries[0].ProviderCommentId == "c9"
                && entries[0].JobId == this.job.Id && entries[0].PullRequestId == 7),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordReplyOrigin_KeepsAFailedWriteFromTheCaller()
    {
        this.origins.RecordAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("store down"));

        await this.Recorder().RecordReplyOriginAsync(this.job, "t9", "c9", CancellationToken.None);
    }

    [Fact]
    public async Task IndexPostedFindings_PairsEachFindingWithTheInlineThreadAtItsAnchor()
    {
        var result = new ReviewResult(
            "Summary.",
            [
                new ReviewComment("src/a.cs", 4, CommentSeverity.Warning, "First."),
                new ReviewComment("src/a.cs", 4, CommentSeverity.Error, "Second at the same line."),
                new ReviewComment("src/c.cs", 9, CommentSeverity.Info, "Never posted."),
                new ReviewComment("src/d.cs", 2, CommentSeverity.Warning, "Posted without a thread id."),
            ]);
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments =
            [
                new PostedReviewCommentRef("s", "summary", null, null, PostedReviewCommentKind.Summary),
                new PostedReviewCommentRef("c1", "t1", "src/a.cs", 4),
                new PostedReviewCommentRef("c2", "t2", "src/a.cs", 4),
                new PostedReviewCommentRef("c3", null, "src/d.cs", 2),
            ],
        };

        await this.Recorder().IndexPostedFindingsAsync(this.job, result, diagnostics, new HashSet<string>(["t2"]), CancellationToken.None);

        await this.index.Received(1).RecordPostedFindingsAsync(
            Arg.Is<IReadOnlyList<PostedFindingEntry>>(entries =>
                entries.Count == 2
                && entries[0].ProviderThreadId == "t1" && entries[0].FindingMessage == "First." && !entries[0].AutoResolvedByProPr
                && entries[1].ProviderThreadId == "t2" && entries[1].Severity == CommentSeverity.Error && entries[1].AutoResolvedByProPr
                && entries.All(entry => entry.ReviewJobId == this.job.Id && entry.IterationId == 3 && entry.FilePath == "src/a.cs")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IndexPostedFindings_WritesNothingWhenNoFindingBecameAThread()
    {
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 4, CommentSeverity.Warning, "First.")]);
        var summaryOnly = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments = [new PostedReviewCommentRef("s", "summary", "src/a.cs", 4, PostedReviewCommentKind.Summary)],
        };

        await this.Recorder().IndexPostedFindingsAsync(this.job, result, summaryOnly, new HashSet<string>(), CancellationToken.None);
        await this.Recorder().IndexPostedFindingsAsync(
            this.job, result, ReviewCommentPostingDiagnosticsDto.Empty(), new HashSet<string>(), CancellationToken.None);

        await this.index.DidNotReceiveWithAnyArgs().RecordPostedFindingsAsync(default!, default);
    }

    [Fact]
    public async Task IndexPostedFindings_KeepsAFailedWriteFromTheCaller()
    {
        this.index.RecordPostedFindingsAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("index down"));
        var result = new ReviewResult("Summary.", [new ReviewComment("src/a.cs", 4, CommentSeverity.Warning, "First.")]);
        var diagnostics = ReviewCommentPostingDiagnosticsDto.Empty() with
        {
            PostedComments = [new PostedReviewCommentRef("c1", "t1", "src/a.cs", 4)],
        };

        await this.Recorder().IndexPostedFindingsAsync(this.job, result, diagnostics, new HashSet<string>(), CancellationToken.None);
    }

    private PostedReviewCommentRecorder Recorder()
    {
        return new PostedReviewCommentRecorder(this.origins, this.index, NullLogger<PostedReviewCommentRecorder>.Instance);
    }
}
