// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>A comment of the review pipeline appears once on the pull request, also when the answer of Azure DevOps is lost.</summary>
public sealed class AdoCommentDeliveryTests
{
    private const string Repository = "repository";
    private const int PullRequest = 7;
    private const string Finding = "The total ignores the discount.";

    private static readonly Guid Reviewer = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid Developer = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly GitHttpClient _client = Substitute.For<GitHttpClient>(new Uri("https://dev.azure.com/testorg"), new VssCredentials());

    public static TheoryData<Exception> LostAnswers => new()
    {
        new VssServiceResponseException(HttpStatusCode.BadGateway, "Bad Gateway", null),
        new VssServiceResponseException(HttpStatusCode.ServiceUnavailable, "Service Unavailable", null),
        new VssServiceResponseException(HttpStatusCode.GatewayTimeout, "Gateway Timeout", null),
        new HttpRequestException("The connection was closed.", new IOException("The response ended early.")),
        new TimeoutException("The request timed out."),
        new TaskCanceledException("The request was cancelled by its time limit."),
    };

    public static TheoryData<Exception> Refusals => new()
    {
        new VssServiceResponseException(HttpStatusCode.BadRequest, "Bad Request", null),
        new VssServiceResponseException(HttpStatusCode.Forbidden, "Forbidden", null),
        new VssServiceResponseException(HttpStatusCode.TooManyRequests, "Too Many Requests", null),
        new VssUnauthorizedException("The service refused the credential."),
        new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden),
    };

    [Fact]
    public async Task CreateThread_SendsTheTextAndThePlaceOfTheFinding()
    {
        this.AnswerThreadWrites(_ => Thread(12, Finding));
        var place = Place("/src/pricing.ts", 12);
        var change = new GitPullRequestCommentThreadContext { ChangeTrackingId = 4 };

        await this.CreateDelivery().CreateThreadAsync(Finding, place, change, default);

        await this._client.Received(1).CreateThreadAsync(
            Arg.Is<GitPullRequestCommentThread>(thread =>
                thread.Comments.Single().Content == Finding && thread.Status == CommentThreadStatus.Active &&
                thread.ThreadContext == place && thread.PullRequestThreadContext == change),
            Repository, PullRequest, Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task CreateThread_LostAnswerOfAStoredComment_ReturnsTheStoredComment(Exception lostAnswer)
    {
        this.AnswerThreadWrites(_ => throw lostAnswer);
        this.ShowThreads(Thread(12, Finding));

        var created = await this.CreateDelivery().CreateThreadAsync(Finding, null, null, default);

        Assert.Equal(12, created.Id);
        Assert.Equal(1, Assert.Single(created.Comments).Id);
        Assert.Equal(1, this.ThreadWrites);
    }

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task CreateThread_LostAnswerOfAMissingComment_PostsTheCommentOnceMore(Exception lostAnswer)
    {
        this.AnswerThreadWrites(attempt => attempt == 1 ? throw lostAnswer : Thread(13, Finding));
        this.ShowThreads();

        var created = await this.CreateDelivery().CreateThreadAsync(Finding, null, null, default);

        Assert.Equal(13, created.Id);
        Assert.Equal(2, this.ThreadWrites);
    }

    [Fact]
    public async Task CreateThread_TwoLostAnswersOfAMissingComment_FailsAfterTheSecondAttempt()
    {
        this.AnswerThreadWrites(_ => throw Unavailable());
        this.ShowThreads();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => this.CreateDelivery().CreateThreadAsync(Finding, null, null, default));

        Assert.IsType<VssServiceResponseException>(failure.InnerException);
        Assert.Equal(2, this.ThreadWrites);
    }

    // The first write can finish after the first read.
    [Fact]
    public async Task CreateThread_CommentAppearsAfterTheSecondLostAnswer_ReturnsTheStoredComment()
    {
        this.AnswerThreadWrites(_ => throw Unavailable());
        this._client.GetThreadsAsync(Repository, PullRequest, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns([], [Thread(12, Finding)]);

        var created = await this.CreateDelivery().CreateThreadAsync(Finding, null, null, default);

        Assert.Equal(12, created.Id);
        Assert.Equal(2, this.ThreadWrites);
    }

    [Fact]
    public async Task CreateThread_LostAnswerAndAFailedRead_DoesNotPostAgain()
    {
        this.AnswerThreadWrites(_ => throw Unavailable());
        this._client.GetThreadsAsync(Repository, PullRequest, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("The request timed out."));

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => this.CreateDelivery().CreateThreadAsync(Finding, null, null, default));

        Assert.Collection(
            Assert.IsType<AggregateException>(failure.InnerException).InnerExceptions,
            lostAnswer => Assert.IsType<VssServiceResponseException>(lostAnswer),
            failedRead => Assert.IsType<TimeoutException>(failedRead));
        Assert.Equal(1, this.ThreadWrites);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task CreateThread_RefusedComment_FailsWithoutAReadOrASecondAttempt(Exception refusal)
    {
        this.AnswerThreadWrites(_ => throw refusal);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => this.CreateDelivery().CreateThreadAsync(Finding, null, null, default));

        Assert.Same(refusal, failure);
        Assert.Equal(1, this.ThreadWrites);
        Assert.Equal(0, this.ThreadReads);
    }

    [Fact]
    public async Task CreateThread_TwoFindingsOnOneLine_ReturnsTheThreadOfTheLostFinding()
    {
        const string other = "The method is never called.";
        this.AnswerThreadWrites(attempt => attempt == 1 ? Thread(11, other, "/src/pricing.ts", 12) : throw Unavailable());
        this.ShowThreads(Thread(11, other, "/src/pricing.ts", 12), Thread(12, Finding, "/src/pricing.ts", 12));
        var delivery = this.CreateDelivery();

        await delivery.CreateThreadAsync(other, Place("/src/pricing.ts", 12), null, default);
        var created = await delivery.CreateThreadAsync(Finding, Place("/src/pricing.ts", 12), null, default);

        Assert.Equal(12, created.Id);
        Assert.Equal(2, this.ThreadWrites);
    }

    [Fact]
    public async Task CreateThread_SameTextTwiceOnOneLine_DoesNotTakeTheThreadOfTheFirstComment()
    {
        this.AnswerThreadWrites(attempt => attempt switch { 1 => Thread(11, Finding), 2 => throw Unavailable(), _ => Thread(12, Finding) });
        this.ShowThreads(Thread(11, Finding));
        var delivery = this.CreateDelivery();

        await delivery.CreateThreadAsync(Finding, null, null, default);
        var created = await delivery.CreateThreadAsync(Finding, null, null, default);

        Assert.Equal(12, created.Id);
        Assert.Equal(3, this.ThreadWrites);
    }

    public static TheoryData<string, GitPullRequestCommentThread> OtherThreads => new()
    {
        { "known before the write", Thread(5, Finding, "/src/pricing.ts", 12) },
        { "another line", Thread(12, Finding, "/src/pricing.ts", 13) },
        { "another file", Thread(12, Finding, "/src/cart.ts", 12) },
        { "no file", Thread(12, Finding) },
        { "another author", Thread(12, Finding, "/src/pricing.ts", 12, Developer) },
        { "another text", Thread(12, "Another finding.", "/src/pricing.ts", 12) },
        { "deleted", Deleted(Thread(12, Finding, "/src/pricing.ts", 12)) },
        { "an earlier review", Thread(12, Finding, "/src/pricing.ts", 12, published: DateTime.UtcNow.AddHours(-1)) },
    };

    [Theory]
    [MemberData(nameof(OtherThreads))]
    public async Task CreateThread_LostAnswerAndOnlyAnotherThread_PostsTheCommentOnceMore(string reason, GitPullRequestCommentThread other)
    {
        this.AnswerThreadWrites(attempt => attempt == 1 ? throw Unavailable() : Thread(13, Finding, "/src/pricing.ts", 12));
        this.ShowThreads(other);

        var created = await this.CreateDelivery(knownThreads: 5).CreateThreadAsync(Finding, Place("/src/pricing.ts", 12), null, default);

        Assert.True(created.Id == 13, $"The delivery took a thread that differs from the lost one: {reason}.");
        Assert.Equal(2, this.ThreadWrites);
    }

    // The caller records every comment of the returned thread as a comment of ProPR.
    [Fact]
    public async Task CreateThread_DeveloperAnsweredInTheStoredThread_ReturnsOnlyTheOpeningComment()
    {
        this.AnswerThreadWrites(_ => throw Unavailable());
        var stored = Thread(12, Finding);
        stored.Comments.Add(Comment(2, "Fixed.", Developer));
        this.ShowThreads(stored);

        var created = await this.CreateDelivery().CreateThreadAsync(Finding, null, null, default);

        Assert.Equal(1, Assert.Single(created.Comments).Id);
    }

    [Fact]
    public async Task CreateThread_CheckBeforeTheSecondWriteEndsThePublication_DoesNotPostAgain()
    {
        this.AnswerThreadWrites(_ => throw Unavailable());
        this.ShowThreads();
        using var publication = new CancellationTokenSource();
        var delivery = new AdoCommentDelivery(this._client, Reviewer, Repository, PullRequest)
        {
            SettlingTime = TimeSpan.Zero,
            BeforeSecondWrite = async token =>
            {
                await publication.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.CreateThreadAsync(Finding, null, null, publication.Token));

        Assert.Equal(1, this.ThreadWrites);
    }

    [Fact]
    public async Task CreateThread_CancelledWhileAzureDevOpsSettles_EndsWithTheCancellation()
    {
        using var publication = new CancellationTokenSource();
        this.AnswerThreadWrites(_ => throw Unavailable());
        var delivery = new AdoCommentDelivery(this._client, Reviewer, Repository, PullRequest) { SettlingTime = TimeSpan.FromMinutes(5) };

        var writing = delivery.CreateThreadAsync(Finding, null, null, publication.Token);
        await publication.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        Assert.Equal(1, this.ThreadWrites);
        Assert.Equal(0, this.ThreadReads);
    }

    [Fact]
    public async Task Reply_SendsTheTextOfTheReply()
    {
        this.AnswerReplies(_ => Comment(2, Finding, Reviewer));

        await this.CreateDelivery().ReplyAsync(11, Finding, default);

        await this._client.Received(1).CreateCommentAsync(
            Arg.Is<Comment>(comment => comment.Content == Finding), Repository, PullRequest, 11, Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reply_LostAnswerOfAStoredReply_ReturnsTheStoredReply()
    {
        this.AnswerReplies(_ => throw Unavailable());
        this.ShowComments(Comment(1, "Why?", Developer), Comment(2, Finding, Reviewer));

        var reply = await this.CreateDelivery().ReplyAsync(11, Finding, default);

        Assert.Equal(2, reply.Id);
        Assert.Equal(1, this.Replies);
    }

    // The notice about a used-up budget has the same text each time.
    [Fact]
    public async Task Reply_LostAnswerAndAnOlderReplyWithTheSameText_PostsTheReplyOnceMore()
    {
        this.AnswerReplies(attempt => attempt == 1 ? throw Unavailable() : Comment(4, Finding, Reviewer));
        this.ShowComments(Comment(2, Finding, Reviewer, DateTime.UtcNow.AddHours(-1)), Comment(3, "And now?", Developer));

        var reply = await this.CreateDelivery().ReplyAsync(11, Finding, default);

        Assert.Equal(4, reply.Id);
        Assert.Equal(2, this.Replies);
    }

    private int ThreadWrites { get; set; }

    private int Replies { get; set; }

    private int ThreadReads => this._client.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(GitHttpClient.GetThreadsAsync));

    private static VssServiceResponseException Unavailable() => new(HttpStatusCode.ServiceUnavailable, "Service Unavailable", null);

    private static CommentThreadContext Place(string path, int line) => new()
    {
        FilePath = path, RightFileStart = new CommentPosition { Line = line, Offset = 1 }, RightFileEnd = new CommentPosition { Line = line, Offset = 1 },
    };

    private static GitPullRequestCommentThread Thread(
        int id, string text, string? path = null, int line = 0, Guid? author = null, DateTime? published = null) => new()
    {
        Id = id, Comments = [Comment(1, text, author ?? Reviewer, published)], ThreadContext = path is null ? null : Place(path, line),
    };

    private static GitPullRequestCommentThread Deleted(GitPullRequestCommentThread thread)
    {
        thread.IsDeleted = true;
        return thread;
    }

    private static Comment Comment(short id, string text, Guid author, DateTime? published = null) => new()
    {
        Id = id, Content = text, Author = new IdentityRef { Id = author.ToString("D") }, PublishedDate = published ?? DateTime.UtcNow,
    };

    private AdoCommentDelivery CreateDelivery(params int[] knownThreads) =>
        new(this._client, Reviewer, Repository, PullRequest) { SettlingTime = TimeSpan.Zero, KnownThreadIds = knownThreads };

    private void AnswerThreadWrites(Func<int, GitPullRequestCommentThread> answer) =>
        this._client.CreateThreadAsync(Arg.Any<GitPullRequestCommentThread>(), Repository, PullRequest, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer(++this.ThreadWrites));

    private void AnswerReplies(Func<int, Comment> answer) =>
        this._client.CreateCommentAsync(Arg.Any<Comment>(), Repository, PullRequest, 11, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer(++this.Replies));

    private void ShowThreads(params GitPullRequestCommentThread[] threads) =>
        this._client.GetThreadsAsync(Repository, PullRequest, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns([.. threads]);

    private void ShowComments(params Comment[] comments) =>
        this._client.GetCommentsAsync(Repository, PullRequest, 11, Arg.Any<object>(), Arg.Any<CancellationToken>())
            .Returns([.. comments]);
}
