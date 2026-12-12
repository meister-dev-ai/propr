// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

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
///     The GitHub action writer submits a review with the vote event, the head commit in <c>commit_id</c> and the text,
///     with the personal token of the user. It merges with the head commit that the user saw and deletes the source branch
///     itself, because the merge endpoint of GitHub does not.
/// </summary>
public sealed partial class GitHubPullRequestActionWriterTests
{
    private const string ApiBaseUrl = "https://api.github.com";
    private const string Reviews = ApiBaseUrl + "/repos/acme/shop/pulls/7/reviews";
    private const string PullRequestUri = ApiBaseUrl + "/repos/acme/shop/pulls/7";
    private const string MergeUri = PullRequestUri + "/merge";
    private const string ConnectionToken = "ghp_connection";
    private const string PersonalToken = "ghp_alice";
    private const string Head = "2222222222222222222222222222222222222222";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> _requests = [];

    public GitHubPullRequestActionWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitHub, "https://github.com", ScmAuthenticationKind.PersonalAccessToken, "GitHub",
                    ConnectionToken, true));
    }

    [Theory]
    [InlineData(PullRequestVotes.Approve, null, "APPROVE")]
    [InlineData(PullRequestVotes.RequestChanges, "Please split the change.", "REQUEST_CHANGES")]
    public async Task VoteAsync_SubmitsAReviewWithTheEventTheHeadAndTheText(string vote, string? text, string expectedEvent)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews ? Json(new { id = 80, state = "APPROVED" }) : null);

        await sut.VoteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(vote, Head, text, null, false), default);

        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(Reviews, post.Uri);
        Assert.Contains(PersonalToken, post.Authorization, StringComparison.Ordinal);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal(expectedEvent, body.GetProperty("event").GetString());
        Assert.Equal(Head, body.GetProperty("commit_id").GetString());
        Assert.Equal(text, body.TryGetProperty("body", out var sent) ? sent.GetString() : null);
    }

    [Fact]
    public async Task VoteAsync_TheRefusalOfAnApprovalOfTheAuthor_IsTheAuthorRule()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews
            ? Json(new { message = "Unprocessable Entity", errors = new[] { "Can not approve your own pull request" } }, HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.OwnPullRequest, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_ARefusalWithoutAPermissionOfTheToken_CarriesTheAdviceForReviews()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews
            ? Json(new { message = "Resource not accessible by personal access token" }, HttpStatusCode.Forbidden)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Pull requests read and write", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoteAsync_ATokenThatGitHubDoesNotKnow_IsARefusedToken_WithoutAReview()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential("ghp_revoked"), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.TokenRefused, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task VoteAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheReview()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "meister-dev");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task MergeAsync_PutsTheHeadTheMethodAndTheMessage_AndDeletesTheSourceBranchWithThePersonalToken()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { sha = "3333333333333333333333333333333333333333", merged = true, message = "Pull Request successfully merged" }),
            ("GET", ApiBaseUrl + "/repos/acme/shop/git/ref/heads/feature/discount%20codes") => Reference("feature/discount codes", Head),
            ("DELETE", ApiBaseUrl + "/repos/acme/shop/git/refs/heads/feature/discount%20codes") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => null,
        });

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken),
            new PullRequestMergeWrite(Head, "squash", false, true, false, "Ship the discount codes\nThe codes apply at checkout.", false, null)
            {
                SourceBranch = "feature/discount codes",
            },
            default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        var put = Assert.Single(this._requests, request => request.Method == HttpMethod.Put);
        var body = JsonDocument.Parse(put.Body!).RootElement;
        Assert.Equal(Head, body.GetProperty("sha").GetString());
        Assert.Equal("squash", body.GetProperty("merge_method").GetString());
        Assert.Equal("Ship the discount codes", body.GetProperty("commit_title").GetString());
        Assert.Equal("The codes apply at checkout.", body.GetProperty("commit_message").GetString());
        var calls = this.RepositoryCalls();
        Assert.Equal(
            [
                ("PUT", MergeUri),
                ("GET", ApiBaseUrl + "/repos/acme/shop/git/ref/heads/feature/discount%20codes"),
                ("DELETE", ApiBaseUrl + "/repos/acme/shop/git/refs/heads/feature/discount%20codes"),
            ],
            calls.Select(call => (call.Method.Method, call.Uri)));
        Assert.All(calls, call => Assert.Equal($"Bearer {PersonalToken}", call.Authorization));
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Get && request.Uri == PullRequestUri);
    }

    [Fact]
    public async Task MergeAsync_ABranchWithCommitsAfterTheMergedHead_IsKept_WithANote()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { merged = true }),
            ("GET", ApiBaseUrl + "/repos/acme/shop/git/ref/heads/feature") => Reference("feature", "4444444444444444444444444444444444444444"),
            _ => null,
        });

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), default);

        Assert.Equal("GitHub merged the pull request. The branch feature received commits after the merged head, so ProPR did not delete it.", result.Note);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task MergeAsync_ABranchThatIsAlreadyGone_NeedsNoDeletion()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? Json(new { merged = true }) : null);

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task MergeAsync_ABranchThatCannotBeRead_IsKept_WithANote()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { merged = true }),
            ("GET", _) => Json(new { message = "Server Error" }, HttpStatusCode.InternalServerError),
            _ => null,
        });

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), default);

        Assert.Equal("GitHub merged the pull request, but ProPR could not read the branch feature, so it did not delete it.", result.Note);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task MergeAsync_WithoutTheNameOfTheSourceBranch_KeepsTheBranch_WithANote()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? Json(new { merged = true }) : null);

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, null, false, true, false, null, false, null), default);

        Assert.Equal("GitHub merged the pull request, but ProPR did not know its source branch, so the branch was not deleted.", result.Note);
        Assert.Equal([("PUT", MergeUri)], this.RepositoryCalls().Select(call => (call.Method.Method, call.Uri)));
        Assert.False(
            JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Put).Body!).RootElement
                .TryGetProperty("merge_method", out _));
    }

    [Fact]
    public async Task MergeAsync_ARepositoryThatDeletesMergedBranches_GetsNoDeletion()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? Json(new { merged = true }) : null);

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken),
            new PullRequestMergeWrite(Head, "merge", false, true, true, null, false, null) { SourceBranch = "feature" }, default);

        Assert.Null(result.Note);
        Assert.Equal([("PUT", MergeUri)], this.RepositoryCalls().Select(call => (call.Method.Method, call.Uri)));
    }

    [Fact]
    public async Task MergeAsync_ARefusedDeletion_IsANote_AndNotAFailure()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { merged = true }),
            ("GET", _) => Reference("feature", Head),
            ("DELETE", _) => Json(new { message = "Resource not accessible by personal access token" }, HttpStatusCode.Forbidden),
            _ => null,
        });

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), default);

        Assert.False(result.Queued);
        Assert.Equal("GitHub merged the pull request but did not delete the branch feature (HTTP 403).", result.Note);
    }

    // GitHub answers 422 for a branch that no longer exists and for a deletion that it refuses, such as of a protected
    // branch, so a read after the answer decides.
    [Theory]
    [InlineData(true, "GitHub merged the pull request but did not delete the branch feature (HTTP 422).")]
    [InlineData(false, null)]
    public async Task MergeAsync_ADeletionAnsweredWith422_IsANote_UnlessTheBranchIsGone(bool stays, string? note)
    {
        var deleted = false;
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { merged = true }),
            ("GET", _) when !deleted || stays => Reference("feature", Head),
            ("DELETE", _) => Rejected(() => deleted = true),
            _ => null,
        });

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), default);

        Assert.Equal(note, result.Note);
        Assert.Equal(2, this._requests.Count(request => request.Method == HttpMethod.Get && request.Uri.Contains("/git/ref/heads/", StringComparison.Ordinal)));
    }

    // GitHub merged the pull request before the cancellation, so the merge stays a success.
    [Fact]
    public async Task MergeAsync_ACancellationAfterTheMerge_KeepsTheMerge_WithANote()
    {
        using var cancellation = new CancellationTokenSource();
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeUri) => Json(new { merged = true }),
            ("GET", _) => Cancelled(cancellation),
            _ => null,
        });

        var result = await sut.MergeAsync(this.Target(), new ProviderWriteCredential(PersonalToken), DeletingMerge("feature"), cancellation.Token);

        Assert.False(result.Queued);
        Assert.Equal("GitHub merged the pull request, but the request ended before ProPR confirmed the deletion of the branch feature.", result.Note);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Delete);
    }

    // The messages are those of the merge endpoint of GitHub, which answers 405 for every reason that blocks a merge.
    [Theory]
    [InlineData(405, "Squash merges are not allowed on this repository.", PullRequestWriteFailure.StrategyNotAllowed)]
    [InlineData(405, "At least 1 approving review is required by reviewers with write access.", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(405, "Pull Request is not mergeable", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(405, "Pull Request is still a draft", PullRequestWriteFailure.StateChanged)]
    [InlineData(409, "Head branch was modified. Review and try the merge again.", PullRequestWriteFailure.RevisionChanged)]
    [InlineData(409, "Base branch was modified. Review and try the merge again.", PullRequestWriteFailure.Rejected)]
    [InlineData(403, "Resource not accessible by personal access token", PullRequestWriteFailure.TokenPermission)]
    public async Task MergeAsync_ARefusalOfGitHub_MapsToItsFailure(int status, string message, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? Json(new { message }, (HttpStatusCode)status) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "squash", false, true, false, null, false, null),
            default));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(status, failure.ProviderStatus);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Delete);
        if (expected == PullRequestWriteFailure.MergeBlocked)
        {
            Assert.Equal($"GitHub refused the merge: {message}", failure.Message);
        }
    }

    private static PullRequestMergeWrite DeletingMerge(string branch) =>
        new(Head, "merge", false, true, false, null, false, null) { SourceBranch = branch };

    // The documented answer of GitHub to the read of a reference.
    private static HttpResponseMessage Reference(string branch, string sha) =>
        Json(new { @ref = $"refs/heads/{branch}", @object = new { type = "commit", sha } });

    private static HttpResponseMessage Rejected(Action before)
    {
        before();
        return Json(new { message = "Reference does not exist" }, HttpStatusCode.UnprocessableEntity);
    }

    private static HttpResponseMessage Cancelled(CancellationTokenSource cancellation)
    {
        cancellation.Cancel();
        throw new OperationCanceledException(cancellation.Token);
    }

    // The calls of the writer on the repository, in their order, without the reads of the accounts and of the repository.
    private List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> RepositoryCalls() =>
        this._requests.Where(request => request.Uri.StartsWith(PullRequestUri, StringComparison.Ordinal) ||
                                        request.Uri.Contains("/git/", StringComparison.Ordinal))
            .ToList();

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitHub, "https://github.com", "https://github.com", "acme", "shop", 7);

    // Answers /user with the account of each token: meister-dev for the connection's token, the given login for the
    // personal token, and 401 for a missing or another token.
    private GitHubPullRequestActionWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string personalLogin = "alice")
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
                    return request.Headers.Authorization?.Parameter switch
                    {
                        ConnectionToken => Json(new { login = "meister-dev" }),
                        PersonalToken => Json(new { login = personalLogin }),
                        _ => Json(new { message = "Bad credentials" }, HttpStatusCode.Unauthorized),
                    };
                }

                return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            })));
        return new GitHubPullRequestActionWriter(new GitHubConnectionVerifier(this._connections, factory), factory);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
