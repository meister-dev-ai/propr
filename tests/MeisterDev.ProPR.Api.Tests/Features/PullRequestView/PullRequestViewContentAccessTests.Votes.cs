// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the vote endpoint of the PR view. The action service runs with the token store of the comment tests, the
///     substitute readiness reader of the action access and a substitute action writer.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string Vote = "pull-requests/view/vote";
    private const string FullHead = "5555555555555555555555555555555555555555";
    private const string ChangeRequestText = "Please split the change.";

    private readonly IPullRequestActionWriter _actionWriter = CreateActionWriter();

    [Fact]
    public async Task AViewerIsRefusedTheVoteWithActionRole_AndNothingIsWritten()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var answer = await http.PutAsJsonAsync($"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "approve", headSha = FullHead });

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("action_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().VoteAsync(default!, default!, default!, default);
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Is<PullRequestActionAudit>(audit => audit.UserId == viewer), "vote", "action_role");
    }

    [Fact]
    public async Task AClientUserRequestsChanges_AndTheAnswerCarriesTheNewAccess_WhileTheAuditEventHoldsNoText()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        var audits = new List<PullRequestActionAudit>();
        this._accountAudit.PullRequestVoted(Arg.Do<PullRequestActionAudit>(audits.Add), Arg.Any<string>(), Arg.Any<string?>());
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PutAsJsonAsync(
            $"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "requestChanges", headSha = FullHead, text = ChangeRequestText });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var result = await ReadJsonAsync(answer);
        Assert.Equal("voted", result.GetProperty("outcome").GetString());
        Assert.Equal("live", result.GetProperty("state").GetProperty("source").GetString());
        Assert.Equal(TokenId, result.GetProperty("access").GetProperty("token").GetProperty("credentialId").GetGuid());
        await this._actionWriter.Received(1).VoteAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"),
            Arg.Is<PullRequestVoteWrite>(vote => vote.Vote == "requestChanges" && vote.HeadSha == FullHead && vote.Text == ChangeRequestText),
            Arg.Any<CancellationToken>());
        var audit = Assert.Single(audits);
        Assert.Equal(TokenId, audit.CredentialId);
        Assert.DoesNotContain(ChangeRequestText, audit.ToString(), StringComparison.Ordinal);
        this._accountAudit.Received(1).PullRequestVoted(Arg.Any<PullRequestActionAudit>(), "requestChanges", FullHead);
    }

    [Fact]
    public async Task AVoteWithAnOlderHead_Is409WithTheCurrentRevision()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PutAsJsonAsync($"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "approve", headSha = new string('6', 40) });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("revision_changed", refused.GetProperty("code").GetString());
        Assert.Equal(FullHead, refused.GetProperty("revision").GetProperty("headSha").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().VoteAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task AnUnknownVoteAShortHeadOrAMissingText_Is400BeforeATokenIsLookedUp()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var vote = $"/clients/{scenario.ClientA}/{Vote}?{Identity}";

        var unknown = await http.PutAsJsonAsync(vote, new { vote = "lgtm", headSha = FullHead });
        var withoutHead = await http.PutAsJsonAsync(vote, new { vote = "approve" });
        var shortHead = await http.PutAsJsonAsync(vote, new { vote = "approve", headSha = "5555555" });
        var withoutText = await http.PutAsJsonAsync(vote, new { vote = "requestChanges", headSha = FullHead });
        var tooLong = await http.PutAsJsonAsync(vote, new { vote = "requestChanges", headSha = FullHead, text = new string('a', 8001) });

        foreach (var refused in new[] { unknown, withoutHead, shortHead, withoutText, tooLong })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
        await this._actionWriter.DidNotReceiveWithAnyArgs().VoteAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_IsRefusedTheVote()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var answer = await http.PutAsJsonAsync($"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "approve", headSha = FullHead });

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().VoteAsync(default!, default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
    }

    [Fact]
    public async Task AVoteUnderAnElevation_IsRecordedAsAWrite_AndTheReadinessOfTheAnswerAsARead()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PutAsJsonAsync($"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "approve", headSha = FullHead });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        var write = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested a vote on a pull request in client Client A", write.Summary, StringComparison.Ordinal);
        var read = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
        Assert.Contains("the readiness of a pull request", read.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnElevationThatEndsDuringTheVote_KeepsTheVote_AndWithholdsTheReadinessOfTheAnswer()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        using (var starter = this.ClientFor(scenario.Administrator, AppUserRole.Admin))
        {
            await StartElevationAsync(starter, scenario);
        }

        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin, EndElevationAfterTheFirstCheck);

        var answer = await http.PutAsJsonAsync($"/clients/{scenario.ClientA}/{Vote}?{Identity}", new { vote = "approve", headSha = FullHead });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var result = await ReadJsonAsync(answer);
        Assert.Equal("voted", result.GetProperty("outcome").GetString());
        var access = result.GetProperty("access");
        Assert.Equal("elevation_required", access.GetProperty("code").GetString());
        Assert.StartsWith("ProPR recorded your vote.", access.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, access.GetProperty("readiness").ValueKind);
        Assert.Equal(JsonValueKind.Null, access.GetProperty("currentVote").ValueKind);
        await this._actionWriter.ReceivedWithAnyArgs(1).VoteAsync(default!, default!, default!, default);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.DoesNotContain(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    // Replaces the elevation service with one that answers the first check of a request with the grants of the real
    // service, as the content filter sees them before the vote, and every later check with refused grants, as after the
    // end of the elevation.
    private static void EndElevationAfterTheFirstCheck(IServiceCollection services)
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(IPlatformAdminElevationService));
        services.Remove(original);
        services.AddScoped(provider =>
        {
            var inner = (IPlatformAdminElevationService)(original.ImplementationFactory?.Invoke(provider)
                                                         ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
            var checks = 0;
            var ending = Substitute.For<IPlatformAdminElevationService>();
            ending.ResolveAsync(default, default!, default).ReturnsForAnyArgs(async call =>
            {
                var grants = await inner.ResolveAsync(call.ArgAt<Guid>(0), call.ArgAt<IReadOnlyCollection<Guid>>(1), call.ArgAt<CancellationToken>(2));
                return ++checks == 1
                    ? grants
                    : grants.Select(grant => grant with { Kind = ContentAccessKind.Refused, Elevation = null }).ToList();
            });
            ending.RecordReadsAsync(default, default!, default).ReturnsForAnyArgs(call =>
                inner.RecordReadsAsync(call.ArgAt<Guid>(0), call.ArgAt<IReadOnlyList<ContentRead>>(1), call.ArgAt<CancellationToken>(2)));
            return ending;
        });
    }

    private static IPullRequestActionWriter CreateActionWriter()
    {
        var writer = Substitute.For<IPullRequestActionWriter>();
        writer.Provider.Returns(ScmProvider.Forgejo);
        writer.Capabilities.Returns(
            new PullRequestActionCapabilities(
                [PullRequestVotes.Approve, PullRequestVotes.RequestChanges],
                PullRequestActions.All,
                BypassesPolicies: true));
        return writer;
    }

    // The overview and the readiness report the head commit, as the vote compares the head that the user saw with them.
    private void ShowHead(string head)
    {
        this._reader.ReadOverviewAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewLiveOverview(
                "Live title", Description, CodeReviewState.Open, new PullRequestIndexPerson("bob", "Bob"), "feature", "main",
                $"{Host}/acme/shop/pulls/42", new PullRequestViewRevision(head, "base"), []));
    }

    private PullRequestActionService CreateActionService(IServiceProvider provider)
    {
        this._protection.Unprotect(default!, default!).ReturnsForAnyArgs("personal-token");
        return new PullRequestActionService(
            provider.GetRequiredService<PullRequestWriteAccess>(),
            provider.GetRequiredService<PullRequestViewContentService>(),
            [this._actionWriter],
            provider.GetRequiredService<IPullRequestIndexStore>(),
            this._accountAudit,
            this._bypassAudit ?? new TenantAuditPolicyBypassWriter(
                provider.GetRequiredService<IDbContextFactory<MeisterProPRDbContext>>(), TimeProvider.System),
            TimeProvider.System,
            NullLogger<PullRequestActionService>.Instance);
    }
}
