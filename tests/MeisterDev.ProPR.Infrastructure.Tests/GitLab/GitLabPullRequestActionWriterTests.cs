// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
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
///     The GitLab action writer approves with the head commit, revokes an approval, requests changes and removes a change
///     request through GraphQL, and reports the 401 of an account that may not approve without a refusal of the token. It
///     merges with the head commit that the user saw and reads the merge request again until GitLab shows it as merged.
/// </summary>
public sealed partial class GitLabPullRequestActionWriterTests
{
    private const string HostBaseUrl = "https://gitlab.example.com";
    private const string ApiBase = HostBaseUrl + "/api/v4";
    private const string MergeRequest = ApiBase + "/projects/101/merge_requests/7";
    private const string GraphQl = HostBaseUrl + "/api/graphql";
    private const string ConnectionToken = "gitlab-connection";
    private const string PersonalToken = "alice-personal";
    private const string Head = "2222222222222222222222222222222222222222";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly List<(HttpMethod Method, string Uri, string? Token, string? Body)> _requests = [];

    public GitLabPullRequestActionWriterTests()
    {
        this._connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.GitLab, HostBaseUrl, ScmAuthenticationKind.PersonalAccessToken, "GitLab",
                    ConnectionToken, true));
    }

    [Fact]
    public async Task VoteAsync_Approve_SendsTheHeadThatTheUserSaw()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/approve"
            ? GitLabTestHelpers.CreateJsonResponse(new { id = 1 }, HttpStatusCode.Created)
            : null);

        await sut.VoteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.Approve), default);

        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(MergeRequest + "/approve", post.Uri);
        Assert.Equal(PersonalToken, post.Token);
        Assert.Equal("sha=" + Head, post.Body);
    }

    [Fact]
    public async Task VoteAsync_ResetOfAnApproval_RevokesTheApproval()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/unapprove"
            ? GitLabTestHelpers.CreateJsonResponse(new { id = 1 }, HttpStatusCode.Created)
            : null);

        await sut.VoteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.Reset, PullRequestVotes.Approve), default);

        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(MergeRequest + "/unapprove", post.Uri);
    }

    [Theory]
    [InlineData(PullRequestVotes.RequestChanges, null, "mergeRequestRequestChanges")]
    [InlineData(PullRequestVotes.Reset, PullRequestVotes.RequestChanges, "mergeRequestDestroyRequestedChanges")]
    public async Task VoteAsync_ChangeRequests_GoThroughTheGraphQlMutationWithThePathOfTheProject(string vote, string? currentVote, string mutation)
    {
        string? authorization = null;
        var sut = this.CreateWriter(request =>
        {
            if (request.RequestUri!.AbsoluteUri == ApiBase + "/projects/101")
            {
                return GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/platform/shop" });
            }

            if (request.RequestUri.AbsoluteUri != GraphQl)
            {
                return null;
            }

            authorization = request.Headers.Authorization?.ToString();
            return GitLabTestHelpers.CreateJsonResponse(new { data = new Dictionary<string, object> { [mutation] = new { errors = Array.Empty<string>() } } });
        });

        await sut.VoteAsync(this.Target(), new ProviderWriteCredential(PersonalToken), Vote(vote, currentVote), default);

        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal(GraphQl, post.Uri);
        Assert.Equal("Bearer " + PersonalToken, authorization);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        Assert.Contains(mutation, body.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Equal("team/platform/shop", body.GetProperty("variables").GetProperty("projectPath").GetString());
        Assert.Equal("7", body.GetProperty("variables").GetProperty("iid").GetString());
    }

    [Fact]
    public async Task VoteAsync_RefusedApproval_IsAMissingPermissionOfTheAccount()
    {
        // GitLab answers 401 when the account may not approve, also with a valid token, so the token stays usable.
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/approve"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.Approve), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Equal(401, failure.ProviderStatus);
    }

    [Fact]
    public async Task VoteAsync_RefusedApprovalOfTheAuthor_IsTheAuthorRule()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/approve"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestVoteWrite(PullRequestVotes.Approve, Head, null, null, true), default));

        Assert.Equal(PullRequestWriteFailure.OwnPullRequest, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_ApprovalAfterAChange_IsAChangedRevision()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri == MergeRequest + "/approve"
            ? GitLabTestHelpers.CreateJsonResponse(new { message = "SHA does not match HEAD of source branch" }, HttpStatusCode.Conflict)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.Approve), default));

        Assert.Equal(PullRequestWriteFailure.RevisionChanged, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_GitLabWithoutTheChangeRequestMutation_HasNoSuchVote()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => GitLabTestHelpers.CreateJsonResponse(
                new { errors = new[] { new { message = "Field 'mergeRequestRequestChanges' doesn't exist on type 'Mutation'" } } }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.RequestChanges), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
    }

    [Theory]
    [InlineData("{\"data\":{\"mergeRequestRequestChanges\":{}}}")]
    [InlineData("{\"data\":{\"mergeRequestRequestChanges\":{\"errors\":null}}}")]
    [InlineData("{\"data\":{}}")]
    public async Task VoteAsync_AnAnswerWithoutTheErrorsOfTheMutation_IsUnconfirmed(string answer)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") },
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.RequestChanges), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_AnErrorOfTheMutation_IsARefusedWrite()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => GitLabTestHelpers.CreateJsonResponse(new { data = new { mergeRequestRequestChanges = new { errors = new[] { "Not allowed" } } } }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.RequestChanges), default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
    }

    [Fact]
    public async Task VoteAsync_ATokenThatGitLabDoesNotKnow_IsARefusedToken_WithoutAVote()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential("revoked-token"), Vote(PullRequestVotes.Approve), default));

        Assert.Equal(PullRequestWriteFailure.TokenRefused, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task VoteAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheVote()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.VoteAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), Vote(PullRequestVotes.Approve), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    private static PullRequestVoteWrite Vote(string vote, string? currentVote = null) =>
        new(vote, PullRequestVotes.CarriesHead(vote) ? Head : null, null, currentVote, false);

    [Fact]
    public async Task MergeAsync_PutsTheHeadTheSquashTheBranchDeletionAndTheSquashMessage()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put && request.RequestUri!.AbsoluteUri == MergeRequest + "/merge"
            ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" })
            : null);

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken),
            new PullRequestMergeWrite(Head, "merge", true, true, false, "Ship the discount codes", false, null), default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        var put = Assert.Single(this._requests, request => request.Method == HttpMethod.Put);
        Assert.Equal(PersonalToken, put.Token);
        var form = Form(put.Body!);
        Assert.Equal(Head, form["sha"]);
        Assert.Equal("true", form["squash"]);
        Assert.Equal("true", form["should_remove_source_branch"]);
        Assert.Equal("Ship the discount codes", form["squash_commit_message"]);
        Assert.False(form.ContainsKey("merge_commit_message"));
    }

    // GitLab can answer the merge before the merge request shows the state merged, so the writer reads it again.
    [Fact]
    public async Task MergeAsync_AMergeRequestThatIsOpenInTheMergeAnswer_IsReadAgainUntilItIsMerged()
    {
        var merged = false;
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeRequest + "/merge") => Answer(
                () => merged = true, new { iid = 7, state = "opened", merge_when_pipeline_succeeds = false, force_remove_source_branch = false }),
            ("GET", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(
                new { iid = 7, state = merged ? "merged" : "opened", force_remove_source_branch = false }),
            _ => null,
        });
        sut.MergePollDelay = TimeSpan.Zero;

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, "Merge it", false, null),
            default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        Assert.Equal(
            [("GET", MergeRequest), ("PUT", MergeRequest + "/merge"), ("GET", MergeRequest)],
            this.MergeRequestCalls());
        Assert.Equal("Merge it", Form(Assert.Single(this._requests, request => request.Method == HttpMethod.Put).Body!)["merge_commit_message"]);
    }

    [Fact]
    public async Task MergeAsync_AMergeRequestThatStaysOpen_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri.StartsWith(MergeRequest, StringComparison.Ordinal)
            ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = false })
            : null);
        sut.MergePollDelay = TimeSpan.Zero;
        sut.MergePolls = 2;

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal(
            [("GET", MergeRequest), ("PUT", MergeRequest + "/merge"), ("GET", MergeRequest), ("GET", MergeRequest)],
            this.MergeRequestCalls());
    }

    // GitLab completes an accepted merge in the background, so a cancellation after its answer keeps the merge as queued.
    [Fact]
    public async Task MergeAsync_ACancellationAfterGitLabAcceptedTheMerge_ReturnsTheMergeAsQueued()
    {
        using var cancellation = new CancellationTokenSource();
        var mergeSent = false;
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("PUT", MergeRequest + "/merge") => Answer(() => mergeSent = true, new { iid = 7, state = "opened" }),
            ("GET", MergeRequest) => Answer(
                () =>
                {
                    if (mergeSent)
                    {
                        cancellation.Cancel();
                    }
                },
                new { iid = 7, state = "opened", force_remove_source_branch = false }),
            _ => null,
        });
        sut.MergePollDelay = TimeSpan.Zero;

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            cancellation.Token);

        Assert.True(result.Queued);
    }

    // The documented answer of an update of a merge request holds force_remove_source_branch, the option "Delete source
    // branch" of the merge request, which makes GitLab delete the branch at the merge.
    [Fact]
    public async Task MergeAsync_KeepingTheBranchOfAMergeRequestThatDeletesIt_ClearsTheOptionBeforeTheMerge()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("GET", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = true }),
            ("PUT", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = false }),
            ("PUT", MergeRequest + "/merge") => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged", force_remove_source_branch = false }),
            _ => null,
        });

        var result = await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        Assert.Equal([("GET", MergeRequest), ("PUT", MergeRequest), ("PUT", MergeRequest + "/merge")], this.MergeRequestCalls());
        var update = Assert.Single(this._requests, request => request.Method == HttpMethod.Put && request.Uri == MergeRequest);
        Assert.Equal(PersonalToken, update.Token);
        Assert.Equal(new Dictionary<string, string> { ["remove_source_branch"] = "false" }, Form(update.Body!));
        var merge = Assert.Single(this._requests, request => request.Uri == MergeRequest + "/merge");
        Assert.Equal("false", Form(merge.Body!)["should_remove_source_branch"]);
    }

    [Fact]
    public async Task MergeAsync_KeepingTheBranchOfAMergeRequestWithoutTheOption_MergesWithoutAnUpdate()
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("GET", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = false }),
            ("PUT", MergeRequest + "/merge") => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" }),
            _ => null,
        });

        await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default);

        Assert.Equal([("GET", MergeRequest), ("PUT", MergeRequest + "/merge")], this.MergeRequestCalls());
    }

    // A merge that deletes the branch leaves the option of the merge request as it is.
    [Fact]
    public async Task MergeAsync_DeletingTheBranch_NeitherReadsNorUpdatesTheMergeRequestBeforeTheMerge()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put && request.RequestUri!.AbsoluteUri == MergeRequest + "/merge"
            ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" })
            : null);

        await sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, true, false, null, false, null),
            default);

        Assert.Equal([("PUT", MergeRequest + "/merge")], this.MergeRequestCalls());
    }

    [Theory]
    [InlineData(401, true, PullRequestWriteFailure.TokenPermission)]
    [InlineData(403, true, PullRequestWriteFailure.TokenPermission)]
    [InlineData(500, true, PullRequestWriteFailure.Rejected)]
    [InlineData(200, true, PullRequestWriteFailure.Rejected)]
    [InlineData(401, null, PullRequestWriteFailure.TokenPermission)]
    public async Task MergeAsync_AnOptionThatGitLabDoesNotClear_StopsTheMerge(int status, bool? optionBefore, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("GET", MergeRequest) => optionBefore is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = optionBefore }),
            ("PUT", MergeRequest) => status == 200
                ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = true })
                : GitLabTestHelpers.CreateJsonResponse(new { message = "403 Forbidden" }, (HttpStatusCode)status),
            ("PUT", MergeRequest + "/merge") => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default));

        Assert.Equal(expected, failure.Failure);
        Assert.Contains("Delete source branch", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(this._requests, request => request.Uri == MergeRequest + "/merge");
    }

    [Theory]
    [InlineData("{\"iid\":7,\"state\":\"opened\"}")]
    [InlineData("{\"iid\":7,\"state\":\"opened\",\"force_remove_source_branch\":null}")]
    [InlineData("not json")]
    public async Task MergeAsync_AnUpdateAnswerThatDoesNotConfirmTheClearedOption_StopsTheMerge(string answer)
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("GET", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = true }),
            ("PUT", MergeRequest) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json"),
            },
            ("PUT", MergeRequest + "/merge") => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Uri == MergeRequest + "/merge");
    }

    [Theory]
    [InlineData(409, "SHA does not match HEAD of source branch: 3333333333333333333333333333333333333333", PullRequestWriteFailure.RevisionChanged)]
    [InlineData(405, "405 Method Not Allowed", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(422, "Branch cannot be merged", PullRequestWriteFailure.MergeBlocked)]
    [InlineData(401, "401 Unauthorized", PullRequestWriteFailure.TokenPermission)]
    public async Task MergeAsync_ARefusalOfGitLab_MapsToItsFailure(int status, string message, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => (request.Method.Method, request.RequestUri!.AbsoluteUri) switch
        {
            ("GET", MergeRequest) => GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "opened", force_remove_source_branch = false }),
            ("PUT", MergeRequest + "/merge") => GitLabTestHelpers.CreateJsonResponse(new { message }, (HttpStatusCode)status),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", false, false, false, null, false, null),
            default));

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(status, failure.ProviderStatus);
        if (expected == PullRequestWriteFailure.MergeBlocked)
        {
            Assert.Equal($"GitLab cannot merge the merge request now: {message}", failure.Message);
        }
    }

    // GitLab sends a validation failure as an object of the rejected inputs, each with its messages.
    [Fact]
    public async Task MergeAsync_AStructuredRefusal_NamesTheRejectedInputs()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put && request.RequestUri!.AbsoluteUri == MergeRequest + "/merge"
            ? GitLabTestHelpers.CreateJsonResponse(
                new { message = new { sha = new[] { "is invalid" }, squash = new[] { "is invalid", "is not allowed" } } }, HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestMergeWrite(Head, "merge", true, true, false, null, false, null),
            default));

        Assert.Equal("GitLab cannot merge the merge request now: sha: is invalid; squash: is invalid, is not allowed", failure.Message);
    }

    // The calls of the writer on the merge request, in their order, without the reads of the accounts.
    private List<(string Method, string Uri)> MergeRequestCalls() =>
        this._requests.Where(request => request.Uri.StartsWith(MergeRequest, StringComparison.Ordinal))
            .Select(request => (request.Method.Method, request.Uri))
            .ToList();

    private static HttpResponseMessage Answer(Action before, object body)
    {
        before();
        return GitLabTestHelpers.CreateJsonResponse(body);
    }

    private static Dictionary<string, string> Form(string body) =>
        body.Split('&').Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')));

    private PullRequestViewTarget Target() =>
        new(this._clientId, this._connectionId, ScmProvider.GitLab, HostBaseUrl, HostBaseUrl, "team", "101", 7);

    // Answers /user with the account of each token: the connection's account for its token, the given login for the
    // personal token, and 401 for a missing or another token.
    private GitLabPullRequestActionWriter CreateWriter(Func<HttpRequestMessage, HttpResponseMessage?> responder, string personalLogin = "alice")
    {
        var factory = GitLabTestHelpers.CreateHttpClientFactory(async request =>
        {
            var token = request.Headers.TryGetValues("PRIVATE-TOKEN", out var values) ? values.Single() : null;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            this._requests.Add((request.Method, request.RequestUri!.AbsoluteUri, token, body));
            if (request.RequestUri.AbsoluteUri == ApiBase + "/user")
            {
                return token switch
                {
                    ConnectionToken => GitLabTestHelpers.CreateJsonResponse(new { username = "propr-bot" }),
                    PersonalToken => GitLabTestHelpers.CreateJsonResponse(new { username = personalLogin }),
                    _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                };
            }

            return responder(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new GitLabPullRequestActionWriter(new GitLabConnectionVerifier(this._connections, factory), factory);
    }
}
