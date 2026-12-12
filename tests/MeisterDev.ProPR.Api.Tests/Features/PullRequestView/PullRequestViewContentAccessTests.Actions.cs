// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the action access of the PR view. The action service runs with the token store of the comment tests and a
///     substitute readiness reader, which answers an open Forgejo pull request of bob.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string ActionAccess = "pull-requests/view/action-access";

    private readonly IPullRequestReadinessReader _readinessReader = CreateReadinessReader();

    [Fact]
    public async Task AViewerReadsTheReadiness_AndEveryVoteIsRefusedWithActionRole()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        Assert.Equal("forgejo", access.GetProperty("provider").GetString());
        Assert.Equal("action_role", access.GetProperty("code").GetString());
        Assert.Equal(2, access.GetProperty("votes").GetArrayLength());
        Assert.All(
            access.GetProperty("votes").EnumerateArray(), vote =>
            {
                Assert.False(vote.GetProperty("available").GetBoolean());
                Assert.Equal("action_role", vote.GetProperty("code").GetString());
            });
        var readiness = access.GetProperty("readiness");
        Assert.Equal("open", readiness.GetProperty("state").GetString());
        Assert.Equal("mergeable", readiness.GetProperty("mergeability").GetString());
        Assert.Equal("head:base:", readiness.GetProperty("revision").GetProperty("key").GetString());
    }

    [Fact]
    public async Task AClientUserGetsTheVotesOfForgejo_WithTheTokenOfTheComments()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}&fresh=true"));

        Assert.Equal(JsonValueKind.Null, access.GetProperty("code").ValueKind);
        Assert.Equal(TokenId, access.GetProperty("token").GetProperty("credentialId").GetGuid());
        Assert.False(access.GetProperty("isAuthor").GetBoolean());
        Assert.Equal("approve", access.GetProperty("currentVote").GetString());
        Assert.Equal(
            ["approve", "requestChanges"],
            access.GetProperty("votes").EnumerateArray().Select(vote => vote.GetProperty("name").GetString()));
        Assert.All(access.GetProperty("votes").EnumerateArray(), vote => Assert.True(vote.GetProperty("available").GetBoolean()));
        var reviewer = Assert.Single(access.GetProperty("readiness").GetProperty("reviewers").EnumerateArray());
        Assert.Equal("approve", reviewer.GetProperty("vote").GetString());
        Assert.Equal("merge", access.GetProperty("readiness").GetProperty("mergeOptions").GetProperty("defaultStrategy").GetString());
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_GetsElevationRequired_AndProPRReadsNoReadiness()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}"));

        Assert.Equal("elevation_required", access.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, access.GetProperty("readiness").ValueKind);
        Assert.Equal(2, access.GetProperty("votes").GetArrayLength());
        Assert.All(access.GetProperty("votes").EnumerateArray(), vote => Assert.Equal("elevation_required", vote.GetProperty("code").GetString()));
        await this._readinessReader.DidNotReceiveWithAnyArgs().ReadReadinessAsync(default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    // The readiness can hold text of the provider, so an elevated read counts as a content read of the tenant.
    [Fact]
    public async Task AnElevationAdmitsTheReadiness_AndRecordsTheRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var access = await ReadJsonAsync(answer);
        Assert.Equal("open", access.GetProperty("readiness").GetProperty("state").GetString());
        var read = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
        Assert.Contains("the readiness of a pull request", read.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProPRWithholdsTheReadiness_WhenItCannotRecordTheReadOfAnElevation()
    {
        var scenario = await this.ScenarioAsync();
        using (var starter = this.ClientFor(scenario.Administrator, AppUserRole.Admin))
        {
            await StartElevationAsync(starter, scenario);
        }

        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin, FailContentReadRecords);

        var answer = await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.DoesNotContain("readiness", await answer.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    [Fact]
    public async Task AClientThatDoesNotReachThePullRequestIs404_AndAMissingIdentityIs400()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        await this.GrantAsync(user, scenario.ClientB, ClientRole.ClientUser);
        using var http = this.ClientFor(user, AppUserRole.User);

        var other = await http.GetAsync($"/clients/{scenario.ClientB}/{ActionAccess}?{Identity}");
        var incomplete = await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?provider=forgejo&repository=acme/shop&number=42");

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        await this._readinessReader.DidNotReceiveWithAnyArgs().ReadReadinessAsync(default!, default);
    }

    private static IPullRequestReadinessReader CreateReadinessReader()
    {
        var reader = Substitute.For<IPullRequestReadinessReader>();
        reader.Provider.Returns(ScmProvider.Forgejo);
        reader.ReadReadinessAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestReadiness(
                CodeReviewState.Open,
                new PullRequestViewRevision("head", "base"),
                "bob",
                [new PullRequestReadinessReviewer("alice", "Alice", PullRequestVotes.Approve)],
                PullRequestMergeability.Mergeable,
                [],
                new PullRequestMergeOptions(
                    [new PullRequestMergeStrategy("merge", "Create merge commit")],
                    "merge",
                    null,
                    new PullRequestBranchDeletion(true, false, false),
                    TakesMessage: true,
                    TransitionWorkItems: false)));
        return reader;
    }

    private static async Task StartElevationAsync(HttpClient http, Scenario scenario)
    {
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-16 readiness of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
    }

    // Replaces the elevation service with one that resolves the grants of the real service and fails to record a read.
    private static void FailContentReadRecords(IServiceCollection services)
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(IPlatformAdminElevationService));
        services.Remove(original);
        services.AddScoped(provider =>
        {
            var inner = (IPlatformAdminElevationService)(original.ImplementationFactory?.Invoke(provider)
                                                         ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
            var failing = Substitute.For<IPlatformAdminElevationService>();
            failing.ResolveAsync(default, default!, default).ReturnsForAnyArgs(call =>
                inner.ResolveAsync(call.ArgAt<Guid>(0), call.ArgAt<IReadOnlyCollection<Guid>>(1), call.ArgAt<CancellationToken>(2)));
            failing.RecordReadsAsync(default, default!, default)
                .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("The audit history is not available.")));
            return failing;
        });
    }

    private PullRequestWriteAccess CreateWriteAccess(IServiceProvider provider) =>
        new(
            provider.GetRequiredService<PullRequestViewContentService>(),
            this._tokens,
            this._protection,
            Substitute.For<IClientRegistry>());
}
