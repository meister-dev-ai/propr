// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestIndex;

/// <summary>
///     The pull request list returns titles, authors and branches, which are content of the clients. A platform
///     administrator lists the clients of the System tenant and the clients that an elevation covers. The index store is a
///     substitute that returns one pull request per client it is asked for, titled with the id of the client.
/// </summary>
public sealed class PullRequestsContentAccessTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private static readonly PullRequestIndexTeam Payments = new("t1", "Payments", "Shop");

    private readonly IPullRequestIndexStore _store = CreateStore();
    private readonly List<ClientDto> _clients = [];

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_ListsNoPullRequestOfATenant_AndIsRefusedTheClient()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var list = await http.GetAsync("/pull-requests");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var body = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(scenario.ClientA.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(scenario.ClientB.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Title of {scenario.SystemClient}", body, StringComparison.OrdinalIgnoreCase);

        var single = await http.GetAsync($"/pull-requests?clientId={scenario.ClientA}");
        Assert.Equal(HttpStatusCode.Forbidden, single.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(single)).GetProperty("code").GetString());

        var refresh = await http.PostAsJsonAsync("/pull-requests/refresh", new { clientId = scenario.ClientA });
        Assert.Equal(HttpStatusCode.Forbidden, refresh.StatusCode);
        var all = await ReadJsonAsync(await http.PostAsJsonAsync("/pull-requests/refresh", new { }));
        Assert.DoesNotContain(all.EnumerateArray(), result => result.GetProperty("clientId").GetGuid() == scenario.ClientA);

        await this._store.DidNotReceive().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter => filter.ClientIds.Contains(scenario.ClientA) || filter.ClientIds.Contains(scenario.ClientB)),
            Arg.Any<CancellationToken>());
        await this._store.DidNotReceive().TryForceAsync(scenario.ClientA, Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(
            await factory.AuditEntriesAsync(scenario.Tenant),
            entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    [Fact]
    public async Task AnElevationForOneClient_ListsThePullRequestsOfThatClient_AndRecordsTheRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-12 build status", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var body = await (await http.GetAsync("/pull-requests")).Content.ReadAsStringAsync();
        Assert.Contains($"Title of {scenario.ClientA}", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(scenario.ClientB.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/pull-requests?clientId={scenario.ClientB}")).StatusCode);

        var refresh = await ReadJsonAsync(await http.PostAsJsonAsync("/pull-requests/refresh", new { clientId = scenario.ClientA }));
        Assert.True(Assert.Single(refresh.EnumerateArray()).GetProperty("forced").GetBoolean());

        var reads = (await factory.AuditEntriesAsync(scenario.Tenant))
            .Where(entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead)
            .ToList();
        var read = Assert.Single(reads);
        Assert.Contains("Client A", read.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUserListsTheClientsOfTheirRoles_AndRefreshesNoOtherClient()
    {
        var scenario = await this.ScenarioAsync();
        var user = await factory.SeedUserAsync($"member-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, user, TenantRole.TenantAdministrator);
        using var http = this.ClientFor(user, AppUserRole.User);

        var body = await (await http.GetAsync("/pull-requests")).Content.ReadAsStringAsync();
        Assert.Contains($"Title of {scenario.ClientA}", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(scenario.SystemClient.ToString(), body, StringComparison.OrdinalIgnoreCase);

        var refresh = await ReadJsonAsync(await http.PostAsJsonAsync("/pull-requests/refresh", new { clientId = scenario.SystemClient }));
        Assert.Empty(refresh.EnumerateArray());
        await this._store.DidNotReceive().TryForceAsync(scenario.SystemClient, Arg.Any<DateTimeOffset>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheAreaPathAndTeamFilters_ReachTheIndex_AndTheListCarriesTheAreaPathsAndTeams()
    {
        var scenario = await this.ScenarioAsync();
        var user = await factory.SeedUserAsync($"member-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, user, TenantRole.TenantAdministrator);
        using var http = this.ClientFor(user, AppUserRole.User);

        var body = await ReadJsonAsync(await http.GetAsync("/pull-requests?areaPath=Shop%5CPayments&team=t1"));

        await this._store.Received().QueryAsync(
            Arg.Is<PullRequestIndexFilter>(filter => filter.AreaPath == @"Shop\Payments" && filter.Team == "t1"), Arg.Any<CancellationToken>());
        var item = body.GetProperty("items").EnumerateArray().First();
        Assert.Equal(@"Shop\Payments", Assert.Single(item.GetProperty("areaPaths").EnumerateArray()).GetString());
        Assert.Equal("Payments", Assert.Single(item.GetProperty("teams").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(new[] { "Shop", @"Shop\Payments" }, body.GetProperty("facets").GetProperty("areaPaths").EnumerateArray().Select(path => path.GetString()));
        Assert.Equal("t1", Assert.Single(body.GetProperty("facets").GetProperty("teams").EnumerateArray()).GetProperty("id").GetString());
    }

    private static IPullRequestIndexStore CreateStore()
    {
        var store = Substitute.For<IPullRequestIndexStore>();
        store.GetClientStatesAsync(default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexClientState>());
        store.ListSourcesAsync(default, default).ReturnsForAnyArgs(Array.Empty<PullRequestIndexSource>());
        store.GetFacetsAsync(default!, default, default, default).ReturnsForAnyArgs(
            new PullRequestHubFacets([], [], [], ["Shop", @"Shop\Payments"], [Payments]));
        store.TryForceAsync(default, default, default, default).ReturnsForAnyArgs(true);
        store.QueryAsync(default!, default).ReturnsForAnyArgs(call =>
        {
            var clientIds = call.Arg<PullRequestIndexFilter>().ClientIds;
            return new PullRequestIndexListPage(
                clientIds.Select((clientId, index) => (IReadOnlyList<PullRequestIndexRow>)[Row(clientId, index + 1)]).ToList(), clientIds.Count);
        });
        return store;
    }

    private static PullRequestIndexRow Row(Guid clientId, int number)
    {
        var host = "https://git.example.com";
        var source = new PullRequestIndexSource(
            Guid.NewGuid(), clientId, Guid.NewGuid(), ScmProvider.Forgejo, host, host, "acme", clientId.ToString("N"), "acme",
            $"acme/{clientId:N}", "shop", "acme", $"acme/{clientId:N}", null, null, DateTimeOffset.MaxValue, null);
        var item = new PullRequestIndexItem(
            number, number.ToString(CultureInfo.InvariantCulture), $"Title of {clientId}", CodeReviewState.Open, null, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null, "feature", "main", "head", null, null, null);
        var classification = new PullRequestIndexClassification([@"Shop\Payments"], [Payments], DateTimeOffset.UtcNow, "head", item.UpdatedAt);
        return new PullRequestIndexRow(
            source, new PullRequestIndexEntry(source.Id, item, PullRequestBuildStatus.None, [], null, null, Classification: classification));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private HttpClient ClientFor(Guid userId, AppUserRole role)
    {
        var reviews = Substitute.For<IPullRequestReviewLookup>();
        reviews.GetLatestAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        reviews.GetActiveAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<PullRequestLatestReview>());
        var clients = Substitute.For<IClientAdminService>();
        clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => this._clients.ToList());
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPullRequestIndexStore>();
            services.AddSingleton(this._store);
            services.RemoveAll<IPullRequestReviewLookup>();
            services.AddSingleton(reviews);
            services.RemoveAll<IClientAdminService>();
            services.AddSingleton(clients);
            services.RemoveAll<PullRequestHubService>();
            services.RemoveAll<IPullRequestListRepositoryStore>();
            services.AddSingleton(Substitute.For<IPullRequestListRepositoryStore>());
            services.AddScoped<PullRequestHubService>();
        }));
        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, role));
        return http;
    }

    private async Task<Scenario> ScenarioAsync()
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var clientA = await factory.SeedClientAsync(tenant, "Client A");
        var clientB = await factory.SeedClientAsync(tenant, "Client B");
        var systemClient = await factory.SeedClientAsync(TenantCatalog.SystemTenantId, "Installation client");
        var administrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        this._clients.AddRange(
        [
            Client(clientA, "Client A"),
            Client(clientB, "Client B"),
            Client(systemClient, "Installation client"),
        ]);
        return new Scenario(tenant, clientA, clientB, systemClient, administrator);
    }

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private sealed record Scenario(Guid Tenant, Guid ClientA, Guid ClientB, Guid SystemClient, Guid Administrator);
}
