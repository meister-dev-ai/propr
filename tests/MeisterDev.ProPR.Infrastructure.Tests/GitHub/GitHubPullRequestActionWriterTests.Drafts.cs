// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

/// <summary>
///     The GitHub action writer publishes a draft and converts a pull request to a draft through the GraphQL mutations, with
///     the node id that the connection read and the personal token of the user.
/// </summary>
public sealed partial class GitHubPullRequestActionWriterTests
{
    private const string GraphQlUri = ApiBaseUrl + "/graphql";
    private const string NodeId = "PR_kwDOAbCdEf4AAAAB";

    [Theory]
    [InlineData(true, "convertPullRequestToDraft")]
    [InlineData(false, "markPullRequestReadyForReview")]
    public async Task SetDraftAsync_SendsTheMutationWithTheNodeIdAndThePersonalToken_AndReturnsTheTitleOfTheAnswer(bool draft, string mutation)
    {
        // The answer holds another title than the overview, as after an edit on GitHub, so the writer returns the title of
        // the answer.
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post && request.RequestUri!.AbsoluteUri == GraphQlUri
            ? Json(new { data = new Dictionary<string, object> { [mutation] = new { pullRequest = new { isDraft = draft, title = "Fix the login form" } } } })
            : null);

        var answered = await sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(draft, "Fix the login", NodeId), default);

        Assert.Equal("Fix the login form", answered);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post && request.Uri == GraphQlUri);
        Assert.Contains(PersonalToken, post.Authorization, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(post.Body!);
        var query = body.RootElement.GetProperty("query").GetString();
        Assert.Contains(mutation + "(input: { pullRequestId: $id })", query, StringComparison.Ordinal);
        Assert.Contains("pullRequest { isDraft title }", query, StringComparison.Ordinal);
        Assert.Equal(NodeId, body.RootElement.GetProperty("variables").GetProperty("id").GetString());
    }

    [Fact]
    public async Task SetDraftAsync_AnAnswerThatKeepsTheDraft_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post
            ? Json(new { data = new { markPullRequestReadyForReview = new { pullRequest = new { isDraft = true } } } })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, "Fix the login", NodeId), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal("GitHub did not confirm that it would publish the pull request.", failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_AForbiddenMutation_IsAMissingPermissionWithTheAdviceForTheDraftState()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post
            ? Json(
                new
                {
                    data = new { convertPullRequestToDraft = (object?)null },
                    errors = new[] { new { type = "FORBIDDEN", message = "Resource not accessible by personal access token" } },
                })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", NodeId), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Equal(
            "GitHub refused to convert the pull request to a draft with your token. Publishing and converting to a draft need a token with Pull requests read and write on the repository, or the repo scope on a classic token.",
            failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_ARepositoryWithoutDrafts_IsAnUnsupportedAction()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post
            ? Json(
                new
                {
                    data = new { convertPullRequestToDraft = (object?)null },
                    errors = new[] { new { type = "UNPROCESSABLE", message = "Draft pull requests are not supported in this repository." } },
                })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", NodeId), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal("GitHub offers no drafts in this repository.", failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_AnotherErrorOfTheMutation_IsARefusedWrite()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Post
            ? Json(new { errors = new[] { new { type = "UNPROCESSABLE", message = "Something went wrong." } } }, HttpStatusCode.OK)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, "Fix the login", NodeId), default));

        Assert.Equal(PullRequestWriteFailure.Rejected, failure.Failure);
    }

    [Fact]
    public async Task SetDraftAsync_WithoutTheNodeId_SendsNothing()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.Unavailable, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SetDraftAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheMutation()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "meister-dev");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", NodeId), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }
}
