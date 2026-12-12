// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the endpoints of the PR view that publish a draft and convert a pull request to a draft, and the two
///     actions in the action access.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string ReadyPath = "pull-requests/view/ready";
    private const string DraftPath = "pull-requests/view/draft";

    [Fact]
    public async Task AClientUserPublishesADraft_WithTheTitleOfTheProvider_AndTheAnswerCarriesTheAccessOfTheOpenPullRequest()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Draft);
        this.ShowReadiness(CodeReviewState.Draft, PullRequestMergeability.Blocked);
        this._actionWriter.SetDraftAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            this.ShowReadiness(CodeReviewState.Open, PullRequestMergeability.Mergeable);
            return Task.FromResult<string?>("Live title");
        });
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReadyPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var result = await ReadJsonAsync(answer);
        Assert.Equal("ready", result.GetProperty("outcome").GetString());
        var access = result.GetProperty("access");
        Assert.True(Action(access, "draft").GetProperty("available").GetBoolean());
        Assert.Equal("state_changed", Action(access, "ready").GetProperty("code").GetString());
        await this._actionWriter.Received(1).SetDraftAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"),
            Arg.Is<PullRequestDraftWrite>(write => !write.Draft && write.Title == "Live title"),
            Arg.Any<CancellationToken>());
        this._accountAudit.Received(1).PullRequestStateChanged(
            Arg.Is<PullRequestActionAudit>(audit => audit.UserId == user && audit.CredentialId == TokenId), "ready");
    }

    [Fact]
    public async Task AClientUserConvertsAnOpenPullRequestToADraft()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Open);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{DraftPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("drafted", (await ReadJsonAsync(answer)).GetProperty("outcome").GetString());
        await this._actionWriter.Received(1).SetDraftAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Any<ProviderWriteCredential>(), Arg.Is<PullRequestDraftWrite>(write => write.Draft),
            Arg.Any<CancellationToken>());
        this._accountAudit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), "draft");
    }

    [Theory]
    [InlineData(ReadyPath, "ready", CodeReviewState.Open, "open")]
    [InlineData(ReadyPath, "ready", CodeReviewState.Closed, "closed")]
    [InlineData(DraftPath, "draft", CodeReviewState.Draft, "draft")]
    [InlineData(DraftPath, "draft", CodeReviewState.Merged, "merged")]
    public async Task AStateThatDoesNotAllowTheDraftChange_Is409WithTheCurrentState(string path, string action, CodeReviewState state, string expected)
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(state);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{path}?{Identity}", null);

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("state_changed", refused.GetProperty("code").GetString());
        Assert.Equal(expected, refused.GetProperty("state").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().SetDraftAsync(default!, default!, default!, default);
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), action, "state_changed");
    }

    [Fact]
    public async Task AViewerIsRefusedThePublishingWithActionRole_AndNothingIsWritten()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        this.ShowState(CodeReviewState.Draft);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReadyPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("action_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().SetDraftAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task AConversionToADraftUnderAnElevation_IsRecordedAsAWrite()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowState(CodeReviewState.Open);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{DraftPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var write = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested the conversion of a pull request to a draft in client Client A", write.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_IsRefusedThePublishing()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowState(CodeReviewState.Draft);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReadyPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().SetDraftAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(PullRequestWriteFailure.ActionUnsupported, null, HttpStatusCode.Conflict, "action_unsupported")]
    [InlineData(PullRequestWriteFailure.TokenPermission, 403, HttpStatusCode.Forbidden, "token_permission")]
    [InlineData(PullRequestWriteFailure.Unconfirmed, null, HttpStatusCode.BadGateway, "write_unconfirmed")]
    public async Task ARefusalOfTheProviderToTheDraftChange_AnswersWithItsCode(
        PullRequestWriteFailure failure,
        int? providerStatus,
        HttpStatusCode expected,
        string code)
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Draft);
        this._actionWriter.SetDraftAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(
                failure, "Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.", providerStatus: providerStatus));
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReadyPath}?{Identity}", null);

        Assert.Equal(expected, answer.StatusCode);
        Assert.Equal(code, (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "ready", code);
        this._accountAudit.DidNotReceiveWithAnyArgs().PullRequestStateChanged(default!, default!);
    }

    [Fact]
    public async Task TheActionAccessOfADraft_OffersThePublishing_WithTheNoteOnTheTitle()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowReadiness(CodeReviewState.Draft, PullRequestMergeability.Blocked);
        using var http = this.ClientFor(user, AppUserRole.User);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        var ready = Action(access, "ready");
        Assert.True(ready.GetProperty("available").GetBoolean());
        Assert.Equal("Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.", ready.GetProperty("message").GetString());
        Assert.Equal("state_changed", Action(access, "draft").GetProperty("code").GetString());
    }
}
