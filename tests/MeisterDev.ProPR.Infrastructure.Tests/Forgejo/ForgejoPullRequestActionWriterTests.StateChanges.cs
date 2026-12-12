// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

/// <summary>The Forgejo action writer closes and reopens a pull request through its state, with the personal token of the user.</summary>
public sealed partial class ForgejoPullRequestActionWriterTests
{
    [Theory]
    [InlineData(true, "closed")]
    [InlineData(false, "open")]
    public async Task SetStateAsync_PatchesTheStateWithThePersonalToken(bool close, string state)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch && request.RequestUri!.AbsoluteUri == PullRequestUri
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, state, merged = false })
            : null);

        await (close
            ? sut.CloseAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default)
            : sut.ReopenAsync(this.Target(), new ProviderWriteCredential(PersonalToken), default));

        var patch = Assert.Single(this._requests, request => request.Method == HttpMethod.Patch);
        Assert.Equal("token " + PersonalToken, patch.Authorization);
        using var body = JsonDocument.Parse(patch.Body!);
        Assert.Equal(state, body.RootElement.GetProperty("state").GetString());
        Assert.Single(body.RootElement.EnumerateObject());
    }

    // Forgejo answers 412 with "cannot change state of this pull request, it was already merged".
    [Fact]
    public async Task CloseAsync_TheRefusalOfAMergedPullRequest_IsAStateChange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(
                new { message = "cannot change state of this pull request, it was already merged" }, HttpStatusCode.PreconditionFailed)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Forgejo does not change the state of a merged pull request.", failure.Message);
        Assert.Equal(412, failure.ProviderStatus);
    }

    [Fact]
    public async Task ReopenAsync_AnotherRefusalWith409_IsAStateChangeWithTheReasonOfForgejo()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { message = "a pull request for these branches is already open" }, HttpStatusCode.Conflict)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReopenAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Forgejo refused to reopen the pull request: a pull request for these branches is already open", failure.Message);
    }

    [Fact]
    public async Task CloseAsync_ARefusalWithoutAPermissionOfTheToken_CarriesTheAdviceForTheState()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { message = "token does not have the scope write:repository" }, HttpStatusCode.Forbidden)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Closing and reopening need", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("closed", true, PullRequestWriteFailure.StateChanged)]
    [InlineData("open", false, PullRequestWriteFailure.Unconfirmed)]
    public async Task CloseAsync_AnAnswerThatDoesNotShowTheClose_IsNoSuccess(string state, bool merged, PullRequestWriteFailure expected)
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch ? ForgejoTestHelpers.CreateJsonResponse(new { state, merged }) : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.CloseAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(expected, failure.Failure);
    }

    [Fact]
    public async Task ReopenAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheChange()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.ReopenAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Patch);
    }
}
