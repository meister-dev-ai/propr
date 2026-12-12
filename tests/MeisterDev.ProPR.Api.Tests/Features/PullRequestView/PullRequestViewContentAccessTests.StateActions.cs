// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the close and reopen endpoints of the PR view, and the actions and the bypass in the action access. The
///     substitute action writer takes every action on Forgejo pull requests and declares the bypass of branch policies, so
///     the tests reach the bypass report with the Forgejo pull request of the other tests.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string ClosePath = "pull-requests/view/close";
    private const string ReopenPath = "pull-requests/view/reopen";

    [Fact]
    public async Task AClientUserClosesThePullRequest_AndTheAnswerCarriesTheAccessOfTheClosedPullRequest()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Open);
        this._actionWriter.CloseAsync(default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            this.ShowReadiness(CodeReviewState.Closed, PullRequestMergeability.Unknown);
            return Task.CompletedTask;
        });
        var audits = new List<PullRequestActionAudit>();
        this._accountAudit.PullRequestStateChanged(Arg.Do<PullRequestActionAudit>(audits.Add), Arg.Any<string>());
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ClosePath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var result = await ReadJsonAsync(answer);
        Assert.Equal("closed", result.GetProperty("outcome").GetString());
        Assert.Equal("live", result.GetProperty("state").GetProperty("source").GetString());
        var access = result.GetProperty("access");
        Assert.Equal(TokenId, access.GetProperty("token").GetProperty("credentialId").GetGuid());
        Assert.True(Action(access, "reopen").GetProperty("available").GetBoolean());
        Assert.Equal("state_changed", Action(access, "close").GetProperty("code").GetString());
        await this._actionWriter.Received(1).CloseAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"),
            Arg.Any<CancellationToken>());
        var audit = Assert.Single(audits);
        Assert.Equal(user, audit.UserId);
        Assert.Equal(TokenId, audit.CredentialId);
        Assert.DoesNotContain("personal-token", audit.ToString(), StringComparison.Ordinal);
        this._accountAudit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), "close");
    }

    [Fact]
    public async Task AClientUserReopensAClosedPullRequest()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Closed);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReopenPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("reopened", (await ReadJsonAsync(answer)).GetProperty("outcome").GetString());
        await this._actionWriter.ReceivedWithAnyArgs(1).ReopenAsync(default!, default!, default);
        this._accountAudit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), "reopen");
    }

    [Theory]
    [InlineData(ClosePath, "close", CodeReviewState.Merged, "merged")]
    [InlineData(ClosePath, "close", CodeReviewState.Closed, "closed")]
    [InlineData(ReopenPath, "reopen", CodeReviewState.Open, "open")]
    [InlineData(ReopenPath, "reopen", CodeReviewState.Merged, "merged")]
    public async Task AStateThatDoesNotAllowTheChange_Is409WithTheCurrentState(string path, string action, CodeReviewState state, string expected)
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
        await this._actionWriter.DidNotReceiveWithAnyArgs().CloseAsync(default!, default!, default);
        await this._actionWriter.DidNotReceiveWithAnyArgs().ReopenAsync(default!, default!, default);
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), action, "state_changed");
    }

    [Fact]
    public async Task AViewerIsRefusedTheCloseWithActionRole_AndNothingIsWritten()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ClosePath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("action_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().CloseAsync(default!, default!, default);
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Is<PullRequestActionAudit>(audit => audit.UserId == viewer), "close", "action_role");
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_IsRefusedTheReopening()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowState(CodeReviewState.Closed);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ReopenPath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().ReopenAsync(default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
    }

    [Fact]
    public async Task ACloseUnderAnElevation_IsRecordedAsAWrite_AndTheReadinessOfTheAnswerAsARead()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowState(CodeReviewState.Open);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ClosePath}?{Identity}", null);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        var write = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested the closing of a pull request in client Client A", write.Summary, StringComparison.Ordinal);
        var read = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
        Assert.Contains("the readiness of a pull request", read.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PullRequestWriteFailure.StateChanged, 412, HttpStatusCode.Conflict, "state_changed")]
    [InlineData(PullRequestWriteFailure.TokenPermission, 403, HttpStatusCode.Forbidden, "token_permission")]
    [InlineData(PullRequestWriteFailure.TokenRefused, 401, HttpStatusCode.Forbidden, "token_refused")]
    [InlineData(PullRequestWriteFailure.SameAccountAsConnection, null, HttpStatusCode.Forbidden, "same_account_as_connection")]
    [InlineData(PullRequestWriteFailure.Throttled, 429, HttpStatusCode.TooManyRequests, "throttled")]
    [InlineData(PullRequestWriteFailure.Rejected, 422, HttpStatusCode.BadGateway, "write_refused")]
    [InlineData(PullRequestWriteFailure.Unconfirmed, 500, HttpStatusCode.BadGateway, "write_unconfirmed")]
    [InlineData(PullRequestWriteFailure.Unavailable, null, HttpStatusCode.BadGateway, "provider_unavailable")]
    public async Task ARefusalOfTheProviderToTheClose_AnswersWithItsCode(
        PullRequestWriteFailure failure,
        int? providerStatus,
        HttpStatusCode expected,
        string code)
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Open);
        this._actionWriter.CloseAsync(default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(failure, "Forgejo does not change the state of a merged pull request.", TimeSpan.FromSeconds(30), providerStatus));
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsync($"/clients/{scenario.ClientA}/{ClosePath}?{Identity}", null);

        Assert.Equal(expected, answer.StatusCode);
        Assert.Equal(code, (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "close", code);
        this._accountAudit.DidNotReceiveWithAnyArgs().PullRequestStateChanged(default!, default!);
    }

    [Fact]
    public async Task AClientThatDoesNotReachThePullRequestIs404_AndAMissingIdentityIs400_ForTheClose()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        await this.GrantAsync(user, scenario.ClientB, ClientRole.ClientUser);
        using var http = this.ClientFor(user, AppUserRole.User);

        var other = await http.PostAsync($"/clients/{scenario.ClientB}/{ClosePath}?{Identity}", null);
        var incomplete = await http.PostAsync($"/clients/{scenario.ClientA}/{ReopenPath}?provider=forgejo&repository=acme/shop&number=42", null);

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        await this._actionWriter.DidNotReceiveWithAnyArgs().CloseAsync(default!, default!, default);
        await this._actionWriter.DidNotReceiveWithAnyArgs().ReopenAsync(default!, default!, default);
    }

    [Fact]
    public async Task TheActionAccessListsTheActionsOfAnOpenPullRequest_AndNoBypassWithoutABlockingPolicy()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        Assert.Equal(
            ["merge", "close", "reopen", "ready", "draft"],
            access.GetProperty("actions").EnumerateArray().Select(action => action.GetProperty("name").GetString()));
        Assert.Equal("Mark as ready", Action(access, "ready").GetProperty("label").GetString());
        Assert.True(Action(access, "merge").GetProperty("available").GetBoolean());
        Assert.True(Action(access, "close").GetProperty("available").GetBoolean());
        Assert.Equal("state_changed", Action(access, "reopen").GetProperty("code").GetString());
        Assert.True(Action(access, "draft").GetProperty("available").GetBoolean());
        Assert.Equal("state_changed", Action(access, "ready").GetProperty("code").GetString());
        Assert.Equal("no_blocking_policy", access.GetProperty("bypass").GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheBypassOfABlockedPullRequest_IsOfferedToAClientAdministrator_AndRefusedToAClientUser()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var administrator = await factory.SeedUserAsync($"client-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, administrator, TenantRole.TenantUser);
        await this.GrantAsync(administrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowReadiness(
            CodeReviewState.Open, PullRequestMergeability.Blocked,
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "0 of 1 required approvals"));
        using var userHttp = this.ClientFor(user, AppUserRole.User);
        using var administratorHttp = this.ClientFor(administrator, AppUserRole.User);

        var ofUser = await ReadJsonAsync(await userHttp.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));
        var ofAdministrator = await ReadJsonAsync(await administratorHttp.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        Assert.Equal("bypass_role", ofUser.GetProperty("bypass").GetProperty("code").GetString());
        Assert.Equal("merge_blocked", Action(ofUser, "merge").GetProperty("code").GetString());
        Assert.True(ofAdministrator.GetProperty("bypass").GetProperty("available").GetBoolean());
        Assert.True(Action(ofAdministrator, "merge").GetProperty("available").GetBoolean());
    }

    // A platform administrator never bypasses branch policies, also with a membership of the client and under an elevation.
    [Fact]
    public async Task APlatformAdministratorWithAClientAdministratorMembershipUnderAnElevation_GetsNoBypass()
    {
        var scenario = await this.ScenarioAsync();
        await this.GrantAsync(scenario.Administrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowReadiness(
            CodeReviewState.Open, PullRequestMergeability.Blocked,
            new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "0 of 1 required approvals"));
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        Assert.Equal("bypass_role", access.GetProperty("bypass").GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheActionAccessOfAViewerAndOfAPlatformAdministratorWithoutAnElevation_RefusesEveryAction()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var viewerHttp = this.ClientFor(viewer, AppUserRole.User);
        using var administratorHttp = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var ofViewer = await ReadJsonAsync(await viewerHttp.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));
        var ofAdministrator = await ReadJsonAsync(await administratorHttp.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        foreach (var (access, code) in new[] { (ofViewer, "action_role"), (ofAdministrator, "elevation_required") })
        {
            Assert.Equal(5, access.GetProperty("actions").GetArrayLength());
            Assert.All(
                access.GetProperty("actions").EnumerateArray(), action =>
                {
                    Assert.False(action.GetProperty("available").GetBoolean());
                    Assert.Equal(code, action.GetProperty("code").GetString());
                });
            Assert.Equal(code, access.GetProperty("bypass").GetProperty("code").GetString());
        }
    }

    private static JsonElement Action(JsonElement access, string name) =>
        access.GetProperty("actions").EnumerateArray().Single(action => action.GetProperty("name").GetString() == name);

    // The overview reports the state, as the close and the reopening check the state of a fresh read of the overview.
    private void ShowState(CodeReviewState state)
    {
        this._reader.ReadOverviewAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewLiveOverview(
                "Live title", Description, state, new PullRequestIndexPerson("bob", "Bob"), "feature", "main",
                $"{Host}/acme/shop/pulls/42", new PullRequestViewRevision(FullHead, "base"), []));
    }

    private void ShowReadiness(CodeReviewState state, PullRequestMergeability mergeability, params PullRequestReadinessBlocker[] blockers)
    {
        this._readinessReader.ReadReadinessAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestReadiness(
                state,
                new PullRequestViewRevision(FullHead, "base"),
                "bob",
                [],
                mergeability,
                blockers,
                new PullRequestMergeOptions(
                    [new PullRequestMergeStrategy("merge", "Create merge commit")], "merge", null, new PullRequestBranchDeletion(true, false, false),
                    TakesMessage: true, TransitionWorkItems: false)));
    }
}
