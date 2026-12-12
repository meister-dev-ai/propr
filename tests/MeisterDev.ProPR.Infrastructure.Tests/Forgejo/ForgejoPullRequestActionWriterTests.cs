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
///     The Forgejo action writer submits a review with the vote event, the head commit and the text, with the personal
///     token of the user, and reports the answers of Forgejo 17 for authors as the author rule. It merges with the head
///     commit that the user saw and maps the refusals of the merge endpoint to their failures.
/// </summary>
public sealed partial class ForgejoPullRequestActionWriterTests
{
    private const string HostBaseUrl = "https://forgejo.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v1";
    private const string Reviews = ApiBase + "/repos/team/repo/pulls/7/reviews";
    private const string PullRequestUri = ApiBase + "/repos/team/repo/pulls/7";
    private const string MergeUri = PullRequestUri + "/merge";
    private const string ConnectionToken = "forgejo-connection";
    private const string PersonalToken = "alice-personal";
    private const string Head = "2222222222222222222222222222222222222222";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> _requests = [];

    public ForgejoPullRequestActionWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.Forgejo, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "Forgejo",
                    ConnectionToken, true));
    }

    [Theory]
    [InlineData(PullRequestVotes.Approve, null, "APPROVED")]
    [InlineData(PullRequestVotes.RequestChanges, "Please split the change.", "REQUEST_CHANGES")]
    public async Task VoteAsync_SubmitsAReviewWithTheEventTheHeadAndTheText(string vote, string? text, string expectedEvent)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews
            ? ForgejoTestHelpers.CreateJsonResponse(new { id = 151, state = expectedEvent })
            : null);

        await sut.VoteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(vote, Head, text, null, false), default);

        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(Reviews, post.Uri);
        Assert.Equal("token " + PersonalToken, post.Authorization);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal(expectedEvent, body.GetProperty("event").GetString());
        Assert.Equal(Head, body.GetProperty("commit_id").GetString());
        Assert.Equal(text, body.TryGetProperty("body", out var sent) ? sent.GetString() : null);
    }

    [Theory]
    [InlineData("approve your own pull is not allowed")]
    [InlineData("reject your own pull is not allowed")]
    public async Task VoteAsync_TheAnswerOfForgejoToTheAuthor_IsTheAuthorRule(string message)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews
            ? ForgejoTestHelpers.CreateJsonResponse(new { message }, HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.OwnPullRequest, failure.Failure);
        Assert.Equal(422, failure.ProviderStatus);
    }

    [Fact]
    public async Task VoteAsync_AnotherValidationError_IsARefusedWrite()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == Reviews
            ? ForgejoTestHelpers.CreateJsonResponse(new { message = "review event REQUEST_CHANGES requires a body" }, HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.RequestChanges, Head, null, null, false),
            default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_ATokenThatForgejoDoesNotKnow_IsARefusedToken_WithoutAReview()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential("revoked-token"), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.TokenRefused, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task VoteAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheReview()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, false), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task VoteAsync_AReset_IsNotAVoteOfForgejo()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken),
            new PullRequestVoteWrite(PullRequestVotes.Reset, null, null, PullRequestVotes.Approve, false),
            default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Empty(this._requests);
        Assert.DoesNotContain(PullRequestVotes.Reset, sut.Capabilities.Votes);
    }

    [Fact]
    public async Task MergeAsync_PostsTheStrategyTheHeadTheTitleTheMessageAndTheBranchDeletion()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeUri ? new HttpResponseMessage(HttpStatusCode.OK) : null);

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken),
            new PullRequestMergeWrite(Head, "squash", false, true, false, "Ship the discount codes\n\nThe codes apply at checkout.", false, null), default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(MergeUri, post.Uri);
        Assert.Equal("token " + PersonalToken, post.Authorization);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Equal("squash", body.GetProperty("Do").GetString());
        Assert.Equal(Head, body.GetProperty("head_commit_id").GetString());
        Assert.Equal("Ship the discount codes", body.GetProperty("MergeTitleField").GetString());
        Assert.Equal("The codes apply at checkout.", body.GetProperty("MergeMessageField").GetString());
        Assert.True(body.GetProperty("delete_branch_after_merge").GetBoolean());
    }

    // The messages are those of the merge endpoint of Forgejo: a branch protection answers 405 with the reason in brackets.
    [Theory]
    [InlineData(405, "not allowed to merge [reason: Does not have enough approvals]", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(405, "Please try again later", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(405, "User not allowed to merge PR", PullRequestWriteFailure.TokenPermission)]
    [InlineData(405, "Work in progress PRs cannot be merged", PullRequestWriteFailure.StateChanged)]
    [InlineData(405, "", PullRequestWriteFailure.StateChanged)]
    [InlineData(405, "squash is not allowed an allowed merge style for this repository", PullRequestWriteFailure.StrategyNotAllowed)]
    [InlineData(409, "head out of date", PullRequestWriteFailure.RevisionChanged)]
    [InlineData(409, "merge push out of date", PullRequestWriteFailure.Rejected)]
    [InlineData(409, "PushRejected with remote message: protected branch", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(409, null, PullRequestWriteFailure.MergeConflict)]
    public async Task MergeAsync_ARefusalOfForgejo_MapsToItsFailure(int status, string? message, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeUri
            ? message is null
                ? ForgejoTestHelpers.CreateJsonResponse(new { StdOut = "CONFLICT (content): Merge conflict in README.md" }, (HttpStatusCode)status)
                : ForgejoTestHelpers.CreateJsonResponse(new { message, url = "https://forgejo.example.com/api/swagger" }, (HttpStatusCode)status)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(status, failure.ProviderStatus);
        if (message == "not allowed to merge [reason: Does not have enough approvals]")
        {
            Assert.Equal("Forgejo refused the merge: Does not have enough approvals", failure.Message);
        }
    }

    // Forgejo merges first and deletes the branch afterwards, so a refused deletion answers with an error after the merge.
    [Fact]
    public async Task MergeAsync_ARefusedBranchDeletionAfterTheMerge_IsANote()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeUri => ForgejoTestHelpers.CreateJsonResponse(new { message = "user should have permission to delete the branch" }, HttpStatusCode.Forbidden),
            PullRequestUri => ForgejoTestHelpers.CreateJsonResponse(
                new { merged = true, merged_by = new { login = "Alice" }, head = new { @ref = "feature" } }),
            _ => null,
        });

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default);

        Assert.False(result.Queued);
        Assert.Equal("Forgejo merged the pull request but did not delete the branch feature (HTTP 403).", result.Note);
        Assert.Equal(
            "token " + PersonalToken,
            Assert.Single(this._requests, request => request.Method == HttpMethod.Get && request.Uri == PullRequestUri).Authorization);
    }

    // Another account can merge the pull request after the check of ProPR, while Forgejo refuses the merge of this request.
    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task MergeAsync_APullRequestThatAnotherAccountMerged_IsAChangedState(int status)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeUri => ForgejoTestHelpers.CreateJsonResponse(new { message = "user should have permission to merge" }, (HttpStatusCode)status),
            PullRequestUri => ForgejoTestHelpers.CreateJsonResponse(new { merged = true, merged_by = new { login = "bob" }, head = new { @ref = "feature" } }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("The account bob merged the pull request in Forgejo in the meantime.", failure.Message);
    }

    [Fact]
    public async Task MergeAsync_AMergedPullRequestWithoutTheAccountThatMergedIt_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeUri => ForgejoTestHelpers.CreateJsonResponse(new { message = "user should have permission to delete the branch" }, HttpStatusCode.Forbidden),
            PullRequestUri => ForgejoTestHelpers.CreateJsonResponse(new { merged = true, head = new { @ref = "feature" } }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    // After a 403 or 404 the pull request can be merged with a failed deletion of the branch, so a failed read leaves the
    // outcome open.
    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task MergeAsync_AFailedReadAfterA403Or404_IsUnconfirmed(int status)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeUri => ForgejoTestHelpers.CreateJsonResponse(new { message = "user should have permission to delete the branch" }, (HttpStatusCode)status),
            PullRequestUri => new HttpResponseMessage(HttpStatusCode.BadGateway),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal(status, failure.ProviderStatus);
    }

    [Fact]
    public async Task MergeAsync_A403WithoutAMerge_IsAMissingPermission()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            MergeUri => ForgejoTestHelpers.CreateJsonResponse(new { message = "token does not have the scope write:repository" }, HttpStatusCode.Forbidden),
            PullRequestUri => ForgejoTestHelpers.CreateJsonResponse(new { merged = false, head = new { @ref = "feature" } }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
    }

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.Forgejo, HostBaseUrl, HostBaseUrl, "team", "55", 7);

    // Answers /user with the account of each token: the connection's account for its token, the given login for the
    // personal token, and 401 for a missing or another token.
    private ForgejoPullRequestActionWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string personalLogin = "alice")
    {
        var factory = ForgejoTestHelpers.CreateHttpClientFactory(async request =>
        {
            var authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            this._requests.Add((request.Method, request.RequestUri!.AbsoluteUri, authorization, body));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return authorization switch
                {
                    "token " + ConnectionToken => ForgejoTestHelpers.CreateJsonResponse(new { login = "propr-bot" }),
                    "token " + PersonalToken => ForgejoTestHelpers.CreateJsonResponse(new { login = personalLogin }),
                    _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                };
            }

            return responder(request) ?? (request.RequestUri.AbsoluteUri == ApiBase + "/repositories/55"
                ? ForgejoTestHelpers.CreateJsonResponse(new { id = 55, full_name = "team/repo" })
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        return new ForgejoPullRequestActionWriter(new ForgejoConnectionVerifier(this._connections, factory), factory);
    }
}
