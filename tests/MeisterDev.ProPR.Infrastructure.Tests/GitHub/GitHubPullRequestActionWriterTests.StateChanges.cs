// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitHub;

/// <summary>The GitHub action writer closes and reopens a pull request through its state, with the personal token of the user.</summary>
public sealed partial class GitHubPullRequestActionWriterTests
{
    [Theory]
    [InlineData(true, "closed")]
    [InlineData(false, "open")]
    public async Task SetStateAsync_PatchesTheStateWithThePersonalToken(bool close, string state)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch && request.RequestUri!.AbsoluteUri == PullRequestUri
            ? Json(new { number = 7, state, merged = false })
            : null);

        await (close
            ? sut.CloseAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default)
            : sut.ReopenAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default));

        var patch = Assert.Single(this._requests, request => request.Method == HttpMethod.Patch);
        Assert.Contains(PersonalToken, patch.Authorization, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(patch.Body!);
        Assert.Equal(state, body.RootElement.GetProperty("state").GetString());
        Assert.Single(body.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task CloseAsync_ARefusalWith422_IsAStateChangeWithTheReasonOfGitHub()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? Json(
                new
                {
                    message = "Validation Failed",
                    errors = new[] { new { resource = "PullRequest", code = "custom", message = "state cannot be changed. The pull request is merged." } },
                },
                HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("GitHub refused to close the pull request: state cannot be changed. The pull request is merged.", failure.Message);
        Assert.Equal(422, failure.ProviderStatus);
    }

    [Fact]
    public async Task ReopenAsync_ARefusalWith422WithoutErrors_CarriesTheMessageOfTheAnswer()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? Json(new { message = "Validation Failed" }, HttpStatusCode.UnprocessableEntity)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReopenAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal("GitHub refused to reopen the pull request: Validation Failed", failure.Message);
    }

    [Fact]
    public async Task CloseAsync_ARefusalWithoutAPermissionOfTheToken_CarriesTheAdviceForTheState()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? Json(new { message = "Resource not accessible by personal access token" }, HttpStatusCode.Forbidden)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Closing and reopening need a token with Pull requests read and write", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CloseAsync_AnAnswerThatShowsAMergedPullRequest_IsAStateChange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch ? Json(new { state = "closed", merged = true }) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
    }

    [Fact]
    public async Task ReopenAsync_AnAnswerThatKeepsTheOldState_IsUnconfirmed()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch ? Json(new { state = "closed", merged = false }) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReopenAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    [Fact]
    public async Task CloseAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheChange()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "meister-dev");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Patch);
    }
}
