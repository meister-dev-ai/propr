// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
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
///     The filter sets of the Pull Requests tab belong to their user. A set can name only a client whose pull requests the
///     user can list. The store of the sets is an in-memory implementation of the port, and the clients come from a
///     substitute of the client service.
/// </summary>
public sealed class PullRequestFilterSetsApiTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private readonly InMemoryFilterSetStore _sets = new();
    private readonly List<ClientDto> _clients = [];

    [Fact]
    public async Task AUser_SavesListsRenamesAndDeletesTheirFilterSets()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.User);
        var filters = new
            { clientId = scenario.Client, states = new[] { "open", "draft" }, provider = "azureDevOps", areaPath = @" Shop\Payments ", team = "t1" };

        var created = await http.PostAsJsonAsync("/pull-requests/filter-sets", new { name = " Payments ", filters });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var set = await ReadJsonAsync(created);
        var id = set.GetProperty("id").GetGuid();
        Assert.Equal("Payments", set.GetProperty("name").GetString());
        Assert.Equal(@"Shop\Payments", set.GetProperty("filters").GetProperty("areaPath").GetString());
        Assert.Equal("azureDevOps", set.GetProperty("filters").GetProperty("provider").GetString());
        Assert.True(set.GetProperty("clientAvailable").GetBoolean());

        var taken = await http.PostAsJsonAsync("/pull-requests/filter-sets", new { name = "PAYMENTS", filters = new { } });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);

        var renamed = await http.PutAsJsonAsync($"/pull-requests/filter-sets/{id}", new { name = "Payments team", filters });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var listed = Assert.Single((await ReadJsonAsync(await http.GetAsync("/pull-requests/filter-sets"))).EnumerateArray());
        Assert.Equal("Payments team", listed.GetProperty("name").GetString());
        Assert.Equal(new[] { "open", "draft" }, listed.GetProperty("filters").GetProperty("states").EnumerateArray().Select(state => state.GetString()));

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/pull-requests/filter-sets/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/pull-requests/filter-sets/{id}")).StatusCode);
    }

    [Fact]
    public async Task ASetThatNamesAClientTheUserCannotList_IsRefused_AndAStoredOneReportsTheClientAsUnavailable()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.User);

        var refused = await http.PostAsJsonAsync(
            "/pull-requests/filter-sets", new { name = "Installation", filters = new { clientId = scenario.OtherClient } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(await this._sets.ListAsync(scenario.User, default));

        // The user lost the access to the client after saving the set.
        await this._sets.CreateAsync(scenario.User, "Earlier", Filters(scenario.OtherClient), DateTimeOffset.UtcNow, default);
        var listed = Assert.Single((await ReadJsonAsync(await http.GetAsync("/pull-requests/filter-sets"))).EnumerateArray());
        Assert.False(listed.GetProperty("clientAvailable").GetBoolean());
    }

    [Fact]
    public async Task AnInvalidSet_IsRefused()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.User);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/pull-requests/filter-sets", new { name = " ", filters = new { } })).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await http.PostAsJsonAsync("/pull-requests/filter-sets", new { name = "States", filters = new { states = Array.Empty<string>() } })).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await http.PostAsJsonAsync("/pull-requests/filter-sets", new { name = "Author", filters = new { authors = new[] { new string('a', 257) } } }))
            .StatusCode);
        Assert.Empty(await this._sets.ListAsync(scenario.User, default));
    }

    [Fact]
    public async Task AnotherUser_NeitherSeesNorChangesTheSets()
    {
        var scenario = await this.ScenarioAsync();
        var (_, set) = await this._sets.CreateAsync(scenario.User, "Mine", Filters(null), DateTimeOffset.UtcNow, default);
        var other = await factory.SeedUserAsync($"other-{Guid.NewGuid():N}", AppUserRole.User);
        using var http = this.ClientFor(other);

        Assert.Empty((await ReadJsonAsync(await http.GetAsync("/pull-requests/filter-sets"))).EnumerateArray());
        var change = await http.PutAsJsonAsync($"/pull-requests/filter-sets/{set!.Id}", new { name = "Taken", filters = new { } });
        Assert.Equal(HttpStatusCode.NotFound, change.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/pull-requests/filter-sets/{set.Id}")).StatusCode);
        Assert.Equal("Mine", Assert.Single(await this._sets.ListAsync(scenario.User, default)).Name);
    }

    [Fact]
    public async Task AnAnonymousCaller_IsRefused()
    {
        using var http = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/pull-requests/filter-sets")).StatusCode);
    }

    private static PullRequestFilterSetFilters Filters(Guid? clientId) => new(clientId, null, null, null, null, null, null, null, null, null);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private HttpClient ClientFor(Guid userId)
    {
        var clients = Substitute.For<IClientAdminService>();
        clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => this._clients.ToList());
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPullRequestFilterSetStore>();
            services.AddSingleton<IPullRequestFilterSetStore>(this._sets);
            services.RemoveAll<IPullRequestIndexStore>();
            services.AddSingleton(Substitute.For<IPullRequestIndexStore>());
            services.RemoveAll<IPullRequestReviewLookup>();
            services.AddSingleton(Substitute.For<IPullRequestReviewLookup>());
            services.RemoveAll<IClientAdminService>();
            services.AddSingleton(clients);
            services.RemoveAll<PullRequestHubService>();
            services.RemoveAll<IPullRequestListRepositoryStore>();
            services.AddSingleton(Substitute.For<IPullRequestListRepositoryStore>());
            services.AddScoped<PullRequestHubService>();
        }));
        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, AppUserRole.User));
        return http;
    }

    private async Task<Scenario> ScenarioAsync()
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var client = await factory.SeedClientAsync(tenant, "Client A");
        var otherClient = await factory.SeedClientAsync(TenantCatalog.SystemTenantId, "Installation client");
        var user = await factory.SeedUserAsync($"member-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(tenant, user, TenantRole.TenantAdministrator);
        this._clients.AddRange([Client(client, "Client A"), Client(otherClient, "Installation client")]);
        return new Scenario(user, client, otherClient);
    }

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private sealed record Scenario(Guid User, Guid Client, Guid OtherClient);

    // Keeps the sets in memory with the rules of the store: names unique per user without case, at most the limit per
    // user, and changes only to the sets of the user.
    private sealed class InMemoryFilterSetStore : IPullRequestFilterSetStore
    {
        private readonly List<(Guid UserId, PullRequestFilterSet Set)> _sets = [];
        private readonly Lock _gate = new();

        public Task<IReadOnlyList<PullRequestFilterSet>> ListAsync(Guid userId, CancellationToken ct)
        {
            lock (this._gate)
            {
                return Task.FromResult<IReadOnlyList<PullRequestFilterSet>>(
                    this._sets.Where(entry => entry.UserId == userId).Select(entry => entry.Set).OrderBy(set => set.Name).ToList());
            }
        }

        public Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> CreateAsync(
            Guid userId, string name, PullRequestFilterSetFilters filters, DateTimeOffset now, CancellationToken ct)
        {
            lock (this._gate)
            {
                if (this.Taken(userId, name, null))
                {
                    return Task.FromResult<(PullRequestFilterSetChange, PullRequestFilterSet?)>((PullRequestFilterSetChange.NameTaken, null));
                }

                var set = new PullRequestFilterSet(Guid.NewGuid(), name, filters, now, now);
                this._sets.Add((userId, set));
                return Task.FromResult<(PullRequestFilterSetChange, PullRequestFilterSet?)>((PullRequestFilterSetChange.Stored, set));
            }
        }

        public Task<(PullRequestFilterSetChange Change, PullRequestFilterSet? Set)> UpdateAsync(
            Guid userId, Guid id, string name, PullRequestFilterSetFilters filters, DateTimeOffset now, CancellationToken ct)
        {
            lock (this._gate)
            {
                var index = this._sets.FindIndex(entry => entry.UserId == userId && entry.Set.Id == id);
                if (index < 0)
                {
                    return Task.FromResult<(PullRequestFilterSetChange, PullRequestFilterSet?)>((PullRequestFilterSetChange.NotFound, null));
                }

                if (this.Taken(userId, name, id))
                {
                    return Task.FromResult<(PullRequestFilterSetChange, PullRequestFilterSet?)>((PullRequestFilterSetChange.NameTaken, null));
                }

                var set = this._sets[index].Set with { Name = name, Filters = filters, UpdatedAt = now };
                this._sets[index] = (userId, set);
                return Task.FromResult<(PullRequestFilterSetChange, PullRequestFilterSet?)>((PullRequestFilterSetChange.Stored, set));
            }
        }

        public Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct)
        {
            lock (this._gate)
            {
                return Task.FromResult(this._sets.RemoveAll(entry => entry.UserId == userId && entry.Set.Id == id) == 1);
            }
        }

        private bool Taken(Guid userId, string name, Guid? except) =>
            this._sets.Any(entry =>
                entry.UserId == userId && entry.Set.Id != except && string.Equals(entry.Set.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}
