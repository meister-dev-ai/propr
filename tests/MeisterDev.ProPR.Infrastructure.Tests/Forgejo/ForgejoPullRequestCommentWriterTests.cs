// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

/// <summary>
///     The Forgejo comment writer posts with the personal token of the user, sends the text without the marker of ProPR's
///     own comments, refuses a token of the connection's account, and reports the answers of Forgejo as failures of the
///     write.
/// </summary>
public sealed class ForgejoPullRequestCommentWriterTests
{
    private const string HostBaseUrl = "https://forgejo.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v1";
    private const string Repo = ApiBase + "/repos/team/repo";
    private const string ConnectionToken = "forgejo-connection";
    private const string PersonalToken = "alice-personal";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> _requests = [];

    public ForgejoPullRequestCommentWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "Forgejo",
                    ConnectionToken, true));
    }

    [Fact]
    public async Task PostGeneralAsync_PostsTheTextUnchangedAsAnIssueCommentWithThePersonalToken()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Repo + "/issues/7/comments"
            ? ForgejoTestHelpers.CreateJsonResponse(new { id = 9001 }, HttpStatusCode.Created)
            : null);

        var written = await sut.PostGeneralAsync(this.Target(), new ProviderWriteCredential(PersonalToken), "Please rename the variable.", default);

        Assert.Equal(new PullRequestCommentWritten("9001", "comment-9001"), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal("token " + PersonalToken, post.Authorization);
        Assert.Equal("Please rename the variable.", JsonDocument.Parse(post.Body!).RootElement.GetProperty("body").GetString());

        // The repository is resolved with the connection, as the live read resolves it.
        Assert.Contains(this._requests, request => request.Uri == ApiBase + "/repositories/55" && request.Authorization == "token " + ConnectionToken);
    }

    [Fact]
    public async Task ReplyAsync_ToACommentWithoutALine_PostsAnIssueCommentThatQuotesTheAnsweredComment()
    {
        // An issue comment, unlike the text of a review, can be edited and deleted by its author afterwards.
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Repo + "/issues/7/comments"
            ? ForgejoTestHelpers.CreateJsonResponse(new { id = 9002 }, HttpStatusCode.Created)
            : null);
        var general = new PullRequestViewThread(
            "comment-1001", null, PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("1001", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

        var written = await sut.ReplyAsync(this.Target(), new ProviderWriteCredential(PersonalToken), general, "Done.", default);

        Assert.Equal(new PullRequestCommentWritten("9002", "comment-9002"), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(Repo + "/issues/7/comments", post.Uri);
        Assert.Equal("> Rename this.\n\nDone.", JsonDocument.Parse(post.Body!).RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData(PullRequestViewThreadKind.General, null)]
    [InlineData(PullRequestViewThreadKind.File, "31")]
    public async Task EditAsync_PatchesTheCommentThroughTheRouteOfIssueComments(PullRequestViewThreadKind kind, string? reviewId)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Repo + "/issues/comments/77" && request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { id = 77, body = "Renamed." })
            : null);
        var thread = Thread() with { Kind = kind };

        await sut.EditAsync(this.Target(), new ProviderWriteCredential(PersonalToken), thread, OwnComment(reviewId), "Renamed.", default);

        var patch = Assert.Single(this._requests, request => request.Method == HttpMethod.Patch);
        Assert.Equal("token " + PersonalToken, patch.Authorization);
        Assert.Equal("Renamed.", JsonDocument.Parse(patch.Body!).RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "holds no text")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "refused the text")]
    public async Task EditAsync_AnswerWithoutAChange_IsARejection(HttpStatusCode status, string expected)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch ? new HttpResponseMessage(status) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.EditAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), OwnComment("31"), "Renamed.", default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Equal((int)status, failure.ProviderStatus);
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteAsync_ReviewComment_IsDeletedThroughItsReview()
    {
        // The route of issue comments answers 204 for a review comment without deleting it.
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Repo + "/pulls/7/reviews/31/comments/77"
                                               && request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : null);

        await sut.DeleteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), OwnComment("31"), default);

        var delete = Assert.Single(this._requests, request => request.Method == HttpMethod.Delete);
        Assert.Equal("token " + PersonalToken, delete.Authorization);
    }

    [Fact]
    public async Task DeleteAsync_IssueComment_IsDeletedThroughTheRouteOfIssueComments()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Repo + "/issues/comments/77" && request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : null);

        await sut.DeleteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread() with { Kind = PullRequestViewThreadKind.General }, OwnComment(null), default);

        Assert.Single(this._requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteAsync_ReviewCommentWithoutItsReview_IsRefusedWithoutARequest()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.DeleteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), OwnComment(null), default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task EditAndDelete_ReviewSummary_AreRefusedWithoutARequest()
    {
        var sut = this.CreateWriter(_ => null);
        var summary = Thread() with { Kind = PullRequestViewThreadKind.ReviewSummary, FilePath = null, Line = null };

        var edit = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.EditAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), summary, OwnComment(null), "Renamed.", default));
        var delete = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.DeleteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), summary, OwnComment(null), default));

        Assert.Equal(PullRequestWriteFailure.Rejected, edit.Failure);
        Assert.Equal(PullRequestWriteFailure.Rejected, delete.Failure);
        Assert.Empty(this._requests);
        Assert.DoesNotContain(PullRequestViewThreadKind.ReviewSummary, sut.Capabilities.EditableKinds);
        Assert.DoesNotContain(PullRequestViewThreadKind.ReviewSummary, sut.Capabilities.DeletableKinds);
    }

    [Theory]
    [InlineData(5, null, 5, 0)]
    [InlineData(null, 9, 0, 9)]
    public async Task ReplyAsync_ToAThreadOnALine_PostsAReviewCommentOnTheSamePathSideAndLine(int? line, int? oldLine, int newPosition, int oldPosition)
    {
        var sut = this.CreateWriter(LineReviewResponder(9101));
        var thread = Thread() with { Line = line, OldLine = oldLine };

        var written = await sut.ReplyAsync(this.Target(), new ProviderWriteCredential(PersonalToken), thread, "Done.", default);

        Assert.Equal(new PullRequestCommentWritten("9101", "file:src/cart.ts:5:77"), written);
        var review = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body!).RootElement;
        Assert.Equal("COMMENT", review.GetProperty("event").GetString());
        Assert.Equal(string.Empty, review.GetProperty("body").GetString());
        Assert.False(review.TryGetProperty("commit_id", out _));
        var comment = Assert.Single(review.GetProperty("comments").EnumerateArray().ToList());
        Assert.Equal("src/cart.ts", comment.GetProperty("path").GetString());
        Assert.Equal((newPosition, oldPosition), (comment.GetProperty("new_position").GetInt32(), comment.GetProperty("old_position").GetInt32()));
        Assert.Equal("Done.", comment.GetProperty("body").GetString());
        Assert.Contains(this._requests, request => request.Uri == Repo + "/pulls/7/reviews/31/comments" && request.Authorization == "token " + PersonalToken);
    }

    [Theory]
    [InlineData(PullRequestDiffSide.New, 12, 0)]
    [InlineData(PullRequestDiffSide.Old, 0, 12)]
    public async Task PostFileThreadAsync_PostsAReviewCommentOnTheLastLineAtTheCommitOfTheAnchor(
        PullRequestDiffSide side,
        int newPosition,
        int oldPosition)
    {
        var sut = this.CreateWriter(LineReviewResponder(9100));

        var written = await sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(side, 12, startLine: 10), "Text\n\n> ~~~\n> quote\n> ~~~", default);

        // The key of the thread holds the first comment on the line, so the comment service reads it from the conversation.
        Assert.Equal(new PullRequestCommentWritten("9100", null), written);
        var review = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body!).RootElement;
        Assert.Equal("head-sha", review.GetProperty("commit_id").GetString());
        var comment = Assert.Single(review.GetProperty("comments").EnumerateArray().ToList());
        Assert.Equal("src/pricing.ts", comment.GetProperty("path").GetString());
        Assert.Equal((newPosition, oldPosition), (comment.GetProperty("new_position").GetInt32(), comment.GetProperty("old_position").GetInt32()));
        Assert.Equal("Text\n\n> ~~~\n> quote\n> ~~~", comment.GetProperty("body").GetString());
    }

    [Fact]
    public async Task PostFileThreadAsync_RefusedPosition_IsAnAnchorRefusal()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 12), "Text", default));

        Assert.Equal(PullRequestWriteFailure.AnchorRefused, failure.Failure);
        Assert.Equal(422, failure.ProviderStatus);
        Assert.Equal("Forgejo refused the comment on this line (HTTP 422). Load the changes again and choose the line.", failure.Message);
    }

    [Fact]
    public async Task PostGeneralAsync_TokenOfTheConnectionAccount_IsRefusedBeforeAnyWrite()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PostGeneralAsync_RefusedPersonalToken_IsATokenRefusal()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.TokenRefused, failure.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, PullRequestWriteFailure.TokenRefused)]
    [InlineData(HttpStatusCode.Forbidden, PullRequestWriteFailure.TokenPermission)]
    [InlineData(HttpStatusCode.NotFound, PullRequestWriteFailure.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, PullRequestWriteFailure.Rejected)]
    [InlineData(HttpStatusCode.BadGateway, PullRequestWriteFailure.Unconfirmed)]
    public async Task PostGeneralAsync_FailedAnswer_IsReportedAsAFailureOfTheWrite(HttpStatusCode status, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post ? new HttpResponseMessage(status) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal((int)status, failure.ProviderStatus);
        if (expected == PullRequestWriteFailure.TokenPermission)
        {
            Assert.Contains("write:issue", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PostGeneralAsync_RateLimit_CarriesTheWaitOfTheAnswer()
    {
        var sut = this.CreateWriter(request =>
        {
            if (request.Method != HttpMethod.Post)
            {
                return null;
            }

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "40");
            return response;
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Throttled, failure.Failure);
        Assert.Equal(TimeSpan.FromSeconds(40), failure.RetryAfter);
    }

    [Fact]
    public async Task PostGeneralAsync_ServiceUnavailableWithRetryAfter_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request =>
        {
            if (request.Method != HttpMethod.Post)
            {
                return null;
            }

            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.TryAddWithoutValidation("Retry-After", "40");
            return response;
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        // A gateway can answer 503 after it forwarded the comment, so the write may exist.
        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal(503, failure.ProviderStatus);
    }

    [Fact]
    public async Task SetStatusAsync_IsRefusedWithoutARequest()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetStatusAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), PullRequestThreadStatuses.Fixed, default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(sut.Capabilities.Statuses);
        Assert.Empty(this._requests);
    }

    private static PullRequestViewThread Thread() =>
        new(
            "file:src/cart.ts:5:77",
            "77",
            PullRequestViewThreadKind.File,
            "src/cart.ts",
            5,
            null,
            DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("77", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

    private static PullRequestViewComment OwnComment(string? reviewId) =>
        new PullRequestViewComment("77", "alice", "Alice", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.") { ReviewId = reviewId };

    private static PullRequestLineAnchor Anchor(PullRequestDiffSide side, int line, int? startLine = null) =>
        new(new PullRequestViewRevision("head-sha", "base-sha"), "src/pricing.ts", "src/prices.ts", ChangeType.Rename, side, line, startLine, null, null, null);

    // Answers the review with id 31 and the comments of review 31 with one comment of the given id.
    private static Func<HttpRequestMessage, HttpResponseMessage?> LineReviewResponder(long commentId) => request =>
        request.RequestUri!.AbsoluteUri switch
        {
            Repo + "/pulls/7/reviews" when request.Method == HttpMethod.Post => ForgejoTestHelpers.CreateJsonResponse(new { id = 31 }),
            Repo + "/pulls/7/reviews/31/comments" => ForgejoTestHelpers.CreateJsonResponse(new[] { new { id = commentId, path = "src/cart.ts" } }),
            _ => null,
        };

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.Forgejo, HostBaseUrl, HostBaseUrl, "team", "55", 7);

    // Answers /user with the account of each token: the connection's account, and the given login for the personal token,
    // which Forgejo refuses with 401 when the login is null.
    private ForgejoPullRequestCommentWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string? personalLogin = "alice")
    {
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            var authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            this._requests.Add((request.Method, request.RequestUri!.AbsoluteUri, authorization, body));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return authorization == "token " + ConnectionToken
                    ? ForgejoTestHelpers.CreateJsonResponse(new { login = "propr-bot" })
                    : personalLogin is null
                        ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                        : ForgejoTestHelpers.CreateJsonResponse(new { login = personalLogin });
            }

            return responder(request) ?? (request.RequestUri.AbsoluteUri == ApiBase + "/repositories/55"
                ? ForgejoTestHelpers.CreateJsonResponse(new { id = 55, full_name = "team/repo" })
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        return new ForgejoPullRequestCommentWriter(new ForgejoConnectionVerifier(this._connections, factory), factory);
    }
}
