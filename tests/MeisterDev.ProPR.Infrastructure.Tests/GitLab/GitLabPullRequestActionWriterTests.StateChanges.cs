// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

/// <summary>The GitLab action writer closes and reopens a merge request with <c>state_event</c>, with the personal token of the user.</summary>
public sealed partial class GitLabPullRequestActionWriterTests
{
    [Theory]
    [InlineData(true, "close", "closed")]
    [InlineData(false, "reopen", "opened")]
    public async Task SetStateAsync_PutsTheStateEventWithThePersonalToken(bool close, string stateEvent, string state)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put && request.RequestUri!.AbsoluteUri == MergeRequest
            ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state })
            : null);

        await (close
            ? sut.CloseAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default)
            : sut.ReopenAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default));

        var put = Assert.Single(this._requests, request => request.Method == HttpMethod.Put);
        Assert.Equal(PersonalToken, put.Token);
        Assert.Equal(new Dictionary<string, string> { ["state_event"] = stateEvent }, Form(put.Body!));
    }

    // GitLab answers an event that does not apply with 200 and the unchanged merge request.
    [Fact]
    public async Task ReopenAsync_AMergedMergeRequestInTheAnswer_IsAStateChange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put
            ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7, state = "merged" })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReopenAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("GitLab reports the merge request as merged, so it did not reopen the merge request.", failure.Message);
    }

    [Fact]
    public async Task CloseAsync_AnAnswerWithoutAState_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put ? GitLabTestHelpers.CreateJsonResponse(new { iid = 7 }) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    // GitLab answers 401 to an account that may not edit the merge request, although it accepted the token for /user.
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task CloseAsync_ARefusalOfTheAccount_IsAMissingPermissionWithTheAdviceForTheState(int status)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Put
            ? GitLabTestHelpers.CreateJsonResponse(new { message = $"{status} Unauthorized" }, (HttpStatusCode)status)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Equal(status, failure.ProviderStatus);
        Assert.Contains("Closing and reopening need a token with the api scope", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloseAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheChange()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Put);
    }
}
