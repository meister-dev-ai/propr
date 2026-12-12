// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

/// <summary>
///     The GitHub comment writer posts issue comments, replies into review threads and resolves review threads with the
///     personal token of the user, quotes the answered comment where GitHub has no thread, and reads the errors of a
///     GraphQL answer.
/// </summary>
public sealed class GitHubPullRequestCommentWriterTests
{
    private const string ApiBaseUrl = "https://api.github.com";
    private const string ConnectionToken = "ghp_connection";
    private const string PersonalToken = "ghp_alice";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> _requests = [];

    public GitHubPullRequestCommentWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitHub, "https://github.com", ScmAuthenticationKind.PersonalAccessToken, "GitHub",
                    ConnectionToken, true));
    }

    [Fact]
    public async Task PostGeneralAsync_PostsAnIssueCommentWithThePersonalToken()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/repos/acme/shop/issues/7/comments"
            ? Json(new { id = 7001 }, HttpStatusCode.Created)
            : null);

        var written = await sut.PostGeneralAsync(this.Target(), new ProviderWriteCredential(PersonalToken), "Please rename the variable.", default);

        Assert.Equal(new PullRequestCommentWritten("7001", "comment-7001"), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Contains(PersonalToken, post.Authorization, StringComparison.Ordinal);
        Assert.Equal("Please rename the variable.", JsonDocument.Parse(post.Body!).RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData(PullRequestDiffSide.New, "RIGHT")]
    [InlineData(PullRequestDiffSide.Old, "LEFT")]
    public async Task PostFileThreadAsync_PostsAReviewCommentOnTheRangeAtTheCommitOfTheAnchor(PullRequestDiffSide side, string expectedSide)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/repos/acme/shop/pulls/7/comments"
            ? Json(new { id = 7010, node_id = "PRRC_kwDO" }, HttpStatusCode.Created)
            : null);

        var written = await sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(side, 12, startLine: 10), "Text", default);

        // The node id of the review thread is not part of the answer; the comment service reads it from the conversation.
        Assert.Equal(new PullRequestCommentWritten("7010", null), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Contains(PersonalToken, post.Authorization, StringComparison.Ordinal);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal("head-sha", body.GetProperty("commit_id").GetString());
        Assert.Equal("src/pricing.ts", body.GetProperty("path").GetString());
        Assert.Equal((12, expectedSide), (body.GetProperty("line").GetInt32(), body.GetProperty("side").GetString()));
        Assert.Equal((10, expectedSide), (body.GetProperty("start_line").GetInt32(), body.GetProperty("start_side").GetString()));
        Assert.Equal("Text", body.GetProperty("body").GetString());
    }

    [Fact]
    public async Task PostFileThreadAsync_OneLine_SendsNoStartOfARange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post ? Json(new { id = 7011 }, HttpStatusCode.Created) : null);

        await sut.PostFileThreadAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 4), "Text", default);

        var body = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body!).RootElement;
        Assert.False(body.TryGetProperty("start_line", out _));
        Assert.False(body.TryGetProperty("start_side", out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, PullRequestWriteFailure.AnchorRefused)]
    [InlineData(HttpStatusCode.Forbidden, PullRequestWriteFailure.TokenPermission)]
    public async Task PostFileThreadAsync_RefusedPosition_IsAnAnchorRefusal(HttpStatusCode status, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post ? new HttpResponseMessage(status) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 4), "Text", default));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal((int)status, failure.ProviderStatus);
    }

    [Fact]
    public async Task ReplyAsync_ReviewThread_RepliesIntoTheThreadThroughGraphQl()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/graphql"
            ? Json(new { data = new { addPullRequestReviewThreadReply = new { comment = new { id = "PRRC_1", databaseId = 7002 } } } })
            : null);

        var written = await sut.ReplyAsync(this.Target(), new ProviderWriteCredential(PersonalToken), ReviewThread(), "Done.", default);

        Assert.Equal(new PullRequestCommentWritten("7002", "PRRT_kwDOabc"), written);
        var variables = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body!)
            .RootElement.GetProperty("variables");
        Assert.Equal("PRRT_kwDOabc", variables.GetProperty("threadId").GetString());
        Assert.Equal("Done.", variables.GetProperty("body").GetString());
    }

    [Fact]
    public async Task ReplyAsync_IssueComment_PostsANewCommentThatQuotesTheAnsweredOne()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/repos/acme/shop/issues/7/comments"
            ? Json(new { id = 7003 }, HttpStatusCode.Created)
            : null);
        var thread = new PullRequestViewThread(
            "comment-1001", "1001", PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("1001", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Why 0.15?")]);

        var written = await sut.ReplyAsync(this.Target(), new ProviderWriteCredential(PersonalToken), thread, "The new rate.", default);

        Assert.Equal(new PullRequestCommentWritten("7003", "comment-7003"), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal("> Why 0.15?\n\nThe new rate.", JsonDocument.Parse(post.Body!).RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData(PullRequestThreadStatuses.Fixed, "resolveReviewThread", true)]
    [InlineData(PullRequestThreadStatuses.Active, "unresolveReviewThread", false)]
    public async Task SetStatusAsync_ResolvesOrReopensTheReviewThread(string status, string mutation, bool resolved)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/graphql"
            ? Json(new { data = new Dictionary<string, object> { [mutation] = new { thread = new { id = "PRRT_kwDOabc", isResolved = resolved } } } })
            : null);

        await sut.SetStatusAsync(this.Target(), new ProviderWriteCredential(PersonalToken), ReviewThread(), status, default);

        var query = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body!)
            .RootElement.GetProperty("query").GetString();
        Assert.Contains(mutation + "(input", query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FORBIDDEN", PullRequestWriteFailure.TokenPermission)]
    [InlineData("NOT_FOUND", PullRequestWriteFailure.NotFound)]
    [InlineData("RATE_LIMITED", PullRequestWriteFailure.Throttled)]
    [InlineData("UNPROCESSABLE", PullRequestWriteFailure.Rejected)]
    public async Task SetStatusAsync_GraphQlError_IsReportedByItsType(string type, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + "/graphql"
            ? Json(new { data = new { resolveReviewThread = (object?)null }, errors = new[] { new { type, message = "refused" } } })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetStatusAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), ReviewThread(), PullRequestThreadStatuses.Fixed, default));

        Assert.Equal(expected, failure.Failure);
    }

    [Fact]
    public async Task SetStatusAsync_IssueComment_IsRefusedWithoutARequest()
    {
        var sut = this.CreateWriter(_ => null);
        var thread = new PullRequestViewThread("comment-1001", "1001", PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch, []);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetStatusAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), thread, PullRequestThreadStatuses.Fixed, default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task PostGeneralAsync_TokenOfTheConnectionAccount_IsRefusedBeforeAnyWrite()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "meister-dev");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PostGeneralAsync_ExhaustedRateLimit_CarriesTheWaitUntilTheReset()
    {
        var sut = this.CreateWriter(request =>
        {
            if (request.Method != HttpMethod.Post)
            {
                return null;
            }

            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
            response.Headers.TryAddWithoutValidation(
                "x-ratelimit-reset", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            return response;
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Throttled, failure.Failure);
        Assert.InRange(failure.RetryAfter!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(PullRequestViewThreadKind.General, null, "PATCH", "/repos/acme/shop/issues/comments/88")]
    [InlineData(PullRequestViewThreadKind.File, "PRRT_kwDOabc", "PATCH", "/repos/acme/shop/pulls/comments/88")]
    [InlineData(PullRequestViewThreadKind.ReviewSummary, null, "PUT", "/repos/acme/shop/pulls/7/reviews/88")]
    public async Task EditAsync_SendsTheTextToTheRouteOfTheKindOfComment(PullRequestViewThreadKind kind, string? nodeId, string method, string route)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + route ? Json(new { id = 88 }) : null);
        var thread = ReviewThread() with { Kind = kind, ProviderThreadId = nodeId };

        await sut.EditAsync(this.Target(), new ProviderWriteCredential(PersonalToken), thread, OwnComment(), "Renamed.", default);

        var edit = Assert.Single(this._requests, request => request.Uri == ApiBaseUrl + route);
        Assert.Equal(method, edit.Method.Method);
        Assert.Contains(PersonalToken, edit.Authorization, StringComparison.Ordinal);
        Assert.Equal("Renamed.", JsonDocument.Parse(edit.Body!).RootElement.GetProperty("body").GetString());
        Assert.Contains(kind, sut.Capabilities.EditableKinds);
    }

    [Theory]
    [InlineData(PullRequestViewThreadKind.General, null, "/repos/acme/shop/issues/comments/88")]
    [InlineData(PullRequestViewThreadKind.File, "PRRT_kwDOabc", "/repos/acme/shop/pulls/comments/88")]
    public async Task DeleteAsync_DeletesThroughTheRouteOfTheKindOfComment(PullRequestViewThreadKind kind, string? nodeId, string route)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == ApiBaseUrl + route && request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : null);
        var thread = ReviewThread() with { Kind = kind, ProviderThreadId = nodeId };

        await sut.DeleteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), thread, OwnComment(), default);

        Assert.Single(this._requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteAsync_ReviewSummary_IsRefusedWithoutARequest()
    {
        var sut = this.CreateWriter(_ => null);
        var summary = ReviewThread() with { Kind = PullRequestViewThreadKind.ReviewSummary, ProviderThreadId = null };

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.DeleteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), summary, OwnComment(), default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.Empty(this._requests);
        Assert.DoesNotContain(PullRequestViewThreadKind.ReviewSummary, sut.Capabilities.DeletableKinds);
    }

    [Fact]
    public async Task EditAsync_MissingComment_IsNotFound()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.EditAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), ReviewThread(), OwnComment(), "Renamed.", default));

        Assert.Equal(PullRequestWriteFailure.NotFound, failure.Failure);
    }

    private static PullRequestViewComment OwnComment() =>
        new("88", "alice", "Alice", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.");

    private static PullRequestViewThread ReviewThread() =>
        new(
            "PRRT_kwDOabc",
            "PRRT_kwDOabc",
            PullRequestViewThreadKind.File,
            "src/cart.ts",
            5,
            "active",
            DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("88", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

    private static PullRequestLineAnchor Anchor(PullRequestDiffSide side, int line, int? startLine = null) =>
        new(new PullRequestViewRevision("head-sha", "base-sha"), "src/pricing.ts", "src/prices.ts", ChangeType.Rename, side, line, startLine, null, null, null);

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        JsonText(JsonSerializer.Serialize(payload), status);

    private static HttpResponseMessage JsonText(string payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitHub, "https://github.com", "https://github.com", "acme", "shop", 7);

    // Answers /user with the account of each token: meister-dev for the connection, and the given login for the personal
    // token.
    private GitHubPullRequestCommentWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string personalLogin = "alice")
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("GitHubProvider").Returns(_ => new HttpClient(
            new Handler(async request =>
            {
                var authorization = request.Headers.Authorization?.ToString();
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
                this._requests.Add((request.Method, request.RequestUri!.AbsoluteUri, authorization, body));
                if (request.RequestUri.AbsoluteUri == ApiBaseUrl + "/user")
                {
                    return Json(new { login = authorization?.Contains(ConnectionToken, StringComparison.Ordinal) == true ? "meister-dev" : personalLogin });
                }

                return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            })));
        return new GitHubPullRequestCommentWriter(new GitHubConnectionVerifier(this._connections, factory), factory);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
