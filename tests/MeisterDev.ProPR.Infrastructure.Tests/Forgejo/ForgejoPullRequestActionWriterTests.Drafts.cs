// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Forgejo;

/// <summary>
///     The Forgejo action writer publishes a draft and converts a pull request to a draft through the prefix of its title,
///     with the personal token of the user.
/// </summary>
public sealed partial class ForgejoPullRequestActionWriterTests
{
    [Theory]
    [InlineData("WIP: Fix the login", "Fix the login")]
    [InlineData("wip:Fix the login", "Fix the login")]
    [InlineData("[WIP] Fix the login", "Fix the login")]
    [InlineData("[wip] WIP: Fix the login", "Fix the login")]
    public async Task SetDraftAsync_PublishingRemovesTheKnownPrefixes_WithoutCase_AndReturnsTheTitleOfTheAnswer(string title, string published)
    {
        // The answer holds another title than the request, as after an edit on Forgejo, so the writer returns the title of
        // the answer.
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch && request.RequestUri!.AbsoluteUri == PullRequestUri
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "Fix the login form", draft = false, state = "open", merged = false })
            : null);

        var answered = await sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, title, null), default);

        Assert.Equal("Fix the login form", answered);

        var patch = Assert.Single(this._requests, request => request.Method == HttpMethod.Patch);
        Assert.Equal("token " + PersonalToken, patch.Authorization);
        using var body = JsonDocument.Parse(patch.Body!);
        Assert.Equal(published, body.RootElement.GetProperty("title").GetString());
        Assert.Single(body.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task SetDraftAsync_ConvertingToADraftAddsThePrefixWip_AndReturnsTheTitleOfTheAnswer()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "WIP: Fix the login form", draft = true, state = "open", merged = false })
            : null);

        var answered = await sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default);

        Assert.Equal("WIP: Fix the login form", answered);
        using var body = JsonDocument.Parse(Assert.Single(this._requests, request => request.Method == HttpMethod.Patch).Body!);
        Assert.Equal("WIP: Fix the login", body.RootElement.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("Draft: Fix the login")]
    [InlineData("Fix the login")]
    public async Task SetDraftAsync_PublishingADraftWithAnotherPrefix_IsUnsupported_AndSendsNothing(string title)
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, title, null), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal("Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.", failure.Message);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task SetDraftAsync_PublishingATitleThatHoldsOnlyThePrefix_IsUnsupported()
    {
        var sut = this.CreateWriter(_ => null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, "WIP: ", null), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal("Publish this draft in Forgejo, because its title holds no text after the prefix.", failure.Message);
    }

    // A pull request that someone closed after the check of its state answers the new title as closed.
    [Fact]
    public async Task SetDraftAsync_APullRequestClosedInTheMeantime_IsAStateChange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "WIP: Fix the login", draft = true, state = "closed", merged = false })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Forgejo reports the pull request as closed.", failure.Message);
        Assert.Equal(
            ["WIP: Fix the login", "Fix the login"],
            this._requests.Where(request => request.Method == HttpMethod.Patch)
                .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("title").GetString()));
    }

    // An instance whose configured prefixes do not include WIP: answers the new title without the draft state.
    [Fact]
    public async Task SetDraftAsync_AnInstanceThatDoesNotTakeThePrefixAsADraft_GetsTheTitleBack_AndTheActionIsUnsupported()
    {
        var sut = this.CreateWriter(request =>
        {
            if (request.Method != HttpMethod.Patch)
            {
                return null;
            }

            // The handler records the request before it asks for the answer.
            var title = JsonDocument.Parse(this._requests[^1].Body!).RootElement.GetProperty("title").GetString();
            return ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title, draft = false, state = "open", merged = false });
        });

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal("Convert this pull request to a draft in Forgejo, because the instance does not take the title prefix WIP: as a draft.", failure.Message);
        Assert.Equal(
            ["WIP: Fix the login", "Fix the login"],
            this._requests.Where(request => request.Method == HttpMethod.Patch)
                .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task SetDraftAsync_APublishedTitleThatStaysADraft_GetsTheTitleBack_AndTheActionIsUnsupported()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "x", draft = true, state = "open", merged = false })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(false, "WIP: Draft: Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal("Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.", failure.Message);
        Assert.Equal(
            ["Draft: Fix the login", "WIP: Draft: Fix the login"],
            this._requests.Where(request => request.Method == HttpMethod.Patch)
                .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task SetDraftAsync_ATitleThatCannotBeRestored_IsAnUnsupportedActionThatNamesTheTitle()
    {
        var patches = 0;
        var sut = this.CreateWriter(request => request.Method != HttpMethod.Patch
            ? null
            : ++patches == 1
                ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "WIP: Fix the login", draft = false, state = "open", merged = false })
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.ActionUnsupported, failure.Failure);
        Assert.Equal(
            "Forgejo does not take the title prefix WIP: as a draft, and ProPR could not change the title back to \"Fix the login\". Change the title in Forgejo.",
            failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_ARefusalWithoutAPermissionOfTheToken_CarriesTheAdviceForTheTitle()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { message = "token does not have the scope write:repository" }, HttpStatusCode.Forbidden)
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Publishing and marking as draft change the title", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetDraftAsync_AnAnswerOfAMergedPullRequest_IsAStateChange()
    {
        var sut = this.CreateWriter(request => request.Method == HttpMethod.Patch
            ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "WIP: Fix the login", draft = true, state = "closed", merged = true })
            : null);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Forgejo reports the pull request as merged.", failure.Message);
    }

    // When the title cannot be changed back, the message names the title that the user restores in Forgejo.
    [Fact]
    public async Task SetDraftAsync_AClosedPullRequestWhoseTitleCannotBeChangedBack_NamesTheTitle()
    {
        var patches = 0;
        var sut = this.CreateWriter(request => request.Method != HttpMethod.Patch
            ? null
            : ++patches == 1
                ? ForgejoTestHelpers.CreateJsonResponse(new { number = 7, title = "WIP: Fix the login", draft = true, state = "closed", merged = false })
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal(
            "Forgejo reports the pull request as closed, and ProPR could not change the title back to \"Fix the login\". Change the title in Forgejo.",
            failure.Message);
    }

    [Fact]
    public async Task SetDraftAsync_TokenOfTheConnectionAccount_IsRefusedBeforeTheChange()
    {
        var sut = this.CreateWriter(_ => null, personalLogin: "propr-bot");

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.SetDraftAsync(
            this.Target(), new ProviderWriteCredential(PersonalToken), new PullRequestDraftWrite(true, "Fix the login", null), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.DoesNotContain(this._requests, request => request.Method == HttpMethod.Patch);
    }
}
