// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

/// <summary>
///     The GitLab action writer publishes a draft and marks a merge request as a draft through the GraphQL mutation
///     <c>mergeRequestSetDraft</c>, with the personal token of the user.
/// </summary>
public sealed partial class GitLabPullRequestActionWriterTests
{
    // GitLab marks a draft by the prefix Draft: of the title, so the title of the answer changes with the draft state.
    [Theory]
    [InlineData(true, "Draft: Fix the login")]
    [InlineData(false, "Fix the login")]
    public async Task SetDraftAsync_SendsTheMutationWithThePathOfTheProjectAndTheDraftState_AndReturnsTheTitleOfTheAnswer(bool draft, string title)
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
            return GitLabTestHelpers.CreateJsonResponse(
                new { data = new { mergeRequestSetDraft = new { mergeRequest = new { draft, title }, errors = Array.Empty<string>() } } });
        });

        var answered = await sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(draft, "Fix the login", null), default);

        Assert.Equal(title, answered);
        var post = Assert.Single(this._requests, request => request.Method == HttpMethod.Post);
        Assert.Equal("Bearer " + PersonalToken, authorization);
        var body = JsonDocument.Parse(post.Body!).RootElement;
        var query = body.GetProperty("query").GetString();
        Assert.Contains("mergeRequestSetDraft(input: { projectPath: $projectPath, iid: $iid, draft: $draft })", query, StringComparison.Ordinal);
        Assert.Contains("mergeRequest { draft title }", query, StringComparison.Ordinal);
        var variables = body.GetProperty("variables");
        Assert.Equal("team/platform/shop", variables.GetProperty("projectPath").GetString());
        Assert.Equal("7", variables.GetProperty("iid").GetString());
        Assert.Equal(draft, variables.GetProperty("draft").GetBoolean());
    }

    [Theory]
    [InlineData("{\"data\":{\"mergeRequestSetDraft\":{\"mergeRequest\":{\"draft\":true},\"errors\":[]}}}")]
    [InlineData("{\"data\":{\"mergeRequestSetDraft\":{\"errors\":[]}}}")]
    public async Task SetDraftAsync_AnAnswerThatDoesNotShowThePublishedMergeRequest_IsUnconfirmed(string answer)
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, System.Text.Encoding.UTF8, "application/json") },
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal("GitLab did not confirm that it would mark the merge request as ready.", failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_AMissingPermissionInTheErrorsOfTheAnswer_CarriesTheAdviceForTheDraftState()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => GitLabTestHelpers.CreateJsonResponse(
                new
                {
                    errors = new[]
                    {
                        new { message = "The resource that you are attempting to access does not exist or you don't have permission to perform this action" },
                    },
                }),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Publishing and marking as draft need a token with the api scope", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetDraftAsync_A401_IsAMissingPermissionWithTheAdviceForTheDraftState()
    {
        var sut = this.CreateWriter(request => request.RequestUri!.AbsoluteUri switch
        {
            ApiBase + "/projects/101" => GitLabTestHelpers.CreateJsonResponse(new { id = 101, path_with_namespace = "team/shop" }),
            GraphQl => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ => null,
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Equal(401, failure.ProviderStatus);
        Assert.Equal(
            "GitLab refused to mark the merge request as a draft with your token (HTTP 401). Publishing and marking as draft need a token with the api scope and an account that may edit the merge request, which is its author or an account with the Developer role or a higher role.",
            failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheMutation()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Post);
    }
}
