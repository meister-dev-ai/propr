// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

/// <summary>
///     The GitLab comment writer starts discussions, posts notes and resolves discussions with the personal token of the
///     user, sends the text form-encoded and unchanged, and refuses a token of the connection's account.
/// </summary>
public sealed class GitLabPullRequestCommentWriterTests
{
    private const string HostBaseUrl = "https://gitlab.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v4";
    private const string MergeRequest = ApiBase + "/projects/101/merge_requests/7";
    private const string ConnectionToken = "gitlab-connection";
    private const string PersonalToken = "alice-personal";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Token, string? Body)> _requests = [];

    public GitLabPullRequestCommentWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitLab",
                    ConnectionToken, true));
    }

    [Fact]
    public async Task PostGeneralAsync_StartsADiscussionWithTheTextUnchanged()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/discussions"
            ? GitLabTestHelpers.CreateJsonResponse(new { id = "d1a2", notes = new[] { new { id = 501 } } }, HttpStatusCode.Created)
            : null);

        var written = await sut.PostGeneralAsync(this.Target(), new ProviderWriteCredential(PersonalToken), "Please rename & retest.", default);

        Assert.Equal(new PullRequestCommentWritten("501", "d1a2"), written);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(PersonalToken, post.Token);
        Assert.Equal("body=Please+rename+%26+retest.", post.Body);
    }

    [Theory]
    [InlineData(PullRequestDiffSide.New, null, null, 12)]
    [InlineData(PullRequestDiffSide.New, 11, 11, 12)]
    [InlineData(PullRequestDiffSide.Old, null, 12, null)]
    public async Task PostFileThreadAsync_StartsADiscussionOnTheLastLineWithTheDiffRefsAndBothPaths(
        PullRequestDiffSide side,
        int? oldLine,
        int? expectedOldLine,
        int? expectedNewLine)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequest when request.Method == HttpMethod.Get => GitLabTestHelpers.CreateJsonResponse(DiffRefs("head-sha")),
            MergeRequest + "/discussions" => GitLabTestHelpers.CreateJsonResponse(
                new { id = "d9", notes = new[] { new { id = 909 } } }, HttpStatusCode.Created),
            _ => null,
        });

        var written = await sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(side, 12, startLine: 10, oldLine), "Text", default);

        Assert.Equal(new PullRequestCommentWritten("909", "d9"), written);
        Assert.Contains(this._requests, request => request.Method == HttpMethod.Get && request.Uri == MergeRequest && request.Token == PersonalToken);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(PersonalToken, post.Token);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal("Text", body.GetProperty("body").GetString());
        var position = body.GetProperty("position");
        Assert.Equal("text", position.GetProperty("position_type").GetString());
        Assert.Equal(
            ("base-sha", "start-sha", "head-sha"),
            (position.GetProperty("base_sha").GetString(), position.GetProperty("start_sha").GetString(), position.GetProperty("head_sha").GetString()));
        Assert.Equal(("src/prices.ts", "src/pricing.ts"), (position.GetProperty("old_path").GetString(), position.GetProperty("new_path").GetString()));
        Assert.Equal(expectedOldLine, LineOf(position, "old_line"));
        Assert.Equal(expectedNewLine, LineOf(position, "new_line"));
    }

    [Fact]
    public async Task PostFileThreadAsync_AnotherHeadAtGitLab_IsARevisionChangeWithoutAWrite()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Get && request.RequestUri!.AbsoluteUri == MergeRequest
            ? GitLabTestHelpers.CreateJsonResponse(DiffRefs("pushed-sha"))
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 4), "Text", default));

        Assert.Equal(PullRequestWriteFailure.RevisionChanged, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task PostFileThreadAsync_RefusedPosition_IsAnAnchorRefusal()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeRequest when request.Method == HttpMethod.Get => GitLabTestHelpers.CreateJsonResponse(DiffRefs("head-sha")),
            MergeRequest + "/discussions" => new HttpResponseMessage(HttpStatusCode.BadRequest),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostFileThreadAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Anchor(PullRequestDiffSide.New, 4), "Text", default));

        Assert.Equal(PullRequestWriteFailure.AnchorRefused, failure.Failure);
        Assert.Equal(400, failure.ProviderStatus);
    }

    [Fact]
    public async Task ReplyAsync_PostsANoteIntoTheDiscussionOfTheThread()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/discussions/d1a2/notes"
            ? GitLabTestHelpers.CreateJsonResponse(new { id = 502 }, HttpStatusCode.Created)
            : null);

        var written = await sut.ReplyAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), "Done.", default);

        Assert.Equal(new PullRequestCommentWritten("502", "d1a2"), written);
        Assert.Equal("body=Done.", Assert.Single(this._requests, request => request.Method == HttpMethod.Post).Body);
    }

    [Theory]
    [InlineData(PullRequestThreadStatuses.Fixed, "resolved=true")]
    [InlineData(PullRequestThreadStatuses.Active, "resolved=false")]
    public async Task SetStatusAsync_ResolvesOrReopensTheDiscussion(string status, string query)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put
            ? GitLabTestHelpers.CreateJsonResponse(new { id = "d1a2" })
            : null);

        await sut.SetStatusAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), status, default);

        var put = Assert.Single(this._requests, request => request.Method == HttpMethod.Put);
        Assert.Equal($"{MergeRequest}/discussions/d1a2?{query}", put.Uri);
        Assert.Equal(PersonalToken, put.Token);
    }

    [Fact]
    public async Task SetStatusAsync_ForbiddenAnswer_CarriesTheAdviceForResolving()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetStatusAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), PullRequestThreadStatuses.Fixed, default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Developer", failure.Message, StringComparison.Ordinal);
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
    public async Task PostGeneralAsync_AnswerWithoutANote_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post ? GitLabTestHelpers.CreateJsonResponse(new { id = "d1a2" }) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.PostGeneralAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), "Text", default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    [Fact]
    public async Task EditAsync_ReplacesTheTextOfTheNoteFormEncoded()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/notes/77" && request.Method == HttpMethod.Put
            ? GitLabTestHelpers.CreateJsonResponse(new { id = 77 })
            : null);

        await sut.EditAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), Thread().Comments[0], "Renamed & retested.", default);

        var put = Assert.Single(this._requests, request => request.Method == HttpMethod.Put);
        Assert.Equal(PersonalToken, put.Token);
        Assert.Equal("body=Renamed+%26+retested.", put.Body);
    }

    [Fact]
    public async Task DeleteAsync_DeletesTheNote_AndAMissingNoteIsNotFound()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/notes/77" && request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : null);
        var missing = Thread().Comments[0] with { CommentId = "78" };

        await sut.DeleteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), Thread().Comments[0], default);
        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.DeleteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Thread(), missing, default));

        Assert.Equal(2, this._requests.Count(request => request.Method == HttpMethod.Delete));
        Assert.Equal(PullRequestWriteFailure.NotFound, failure.Failure);
        Assert.Equal(PullRequestCommentCapabilities.GeneralAndFileThreads, sut.Capabilities.DeletableKinds);
    }

    private static PullRequestViewThread Thread() =>
        new(
            "d1a2",
            "d1a2",
            PullRequestViewThreadKind.File,
            "src/cart.ts",
            5,
            "active",
            DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("77", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

    private static PullRequestLineAnchor Anchor(PullRequestDiffSide side, int line, int? startLine = null, int? oldLine = null) =>
        new(
            new PullRequestViewRevision("head-sha", "base-sha"), "src/pricing.ts", "src/prices.ts", ChangeType.Rename, side, line, startLine, oldLine, null,
            null);

    private static object DiffRefs(string headSha) => new { diff_refs = new { base_sha = "base-sha", start_sha = "start-sha", head_sha = headSha } };

    private static int? LineOf(JsonElement position, string name) =>
        position.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitLab, HostBaseUrl, HostBaseUrl, "team", "101", 7);

    // Answers /user with the account of each token: the connection's account, and the given login for the personal token.
    private GitLabPullRequestCommentWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string personalLogin = "alice")
    {
        var factory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            var token = request.Headers.TryGetValues("PRIVATE-TOKEN", out var values) ? values.Single() : null;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            this._requests.Add((request.Method, request.RequestUri!.AbsoluteUri, token, body));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { username = token == ConnectionToken ? "propr-bot" : personalLogin });
            }

            return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new GitLabPullRequestCommentWriter(new GitLabConnectionVerifier(this._connections, factory), factory);
    }
}
