// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Api.Tests.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the PR view. The client list is metadata, the overview and the Reviews tab are content of the clients.
///     The index store and the review reader are substitutes: the index lists the pull request in every client it is
///     asked for, and every client the reader is asked for has one review job of it.
/// </summary>
public sealed class PullRequestViewAccessTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>
{
    private const string Host = "https://git.example.com";
    private const string Identity = "provider=forgejo&host=https://git.example.com&repository=acme/shop&number=42";

    private readonly IPullRequestIndexStore _index = CreateIndex();
    private readonly IPullRequestViewReviewReader _reviews = CreateReviews();
    private readonly List<ClientDto> _clients = [];

    [Fact]
    public async Task AViewerListsTheClientsOfTheirRoles_ResolvesOldCoordinates_AndIsRefusedOtherClients()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var clients = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/clients?{Identity}"));
        var client = Assert.Single(clients.GetProperty("clients").EnumerateArray());
        Assert.Equal(scenario.ClientA, client.GetProperty("clientId").GetGuid());
        Assert.True(client.GetProperty("indexed").GetBoolean());
        Assert.Equal(scenario.ClientA, clients.GetProperty("defaultClientId").GetGuid());

        var resolved = await http.GetAsync(
            $"/clients/{scenario.ClientA}/pull-requests/view/resolve?scope=https://GIT.example.com&project=acme&repository=ACME/SHOP&number=42");
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var identity = await ReadJsonAsync(resolved);
        Assert.Equal(Host, identity.GetProperty("hostBaseUrl").GetString());
        Assert.Equal("acme/shop", identity.GetProperty("repositoryId").GetString());
        Assert.Equal(42, identity.GetProperty("number").GetInt32());

        var unknown = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/resolve?scope={Host}&project=acme&repository=acme/other&number=42");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var unknownNumber = await http.GetAsync(
            $"/clients/{scenario.ClientA}/pull-requests/view/resolve?scope={Host}&project=acme&repository=acme/shop&number=99");
        Assert.Equal(HttpStatusCode.NotFound, unknownNumber.StatusCode);

        var overview = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view?{Identity}");
        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        Assert.Equal("Title in the index", (await ReadJsonAsync(overview)).GetProperty("title").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/clients/{scenario.ClientB}/pull-requests/view?{Identity}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await http.GetAsync($"/clients/{scenario.ClientB}/pull-requests/view/resolve?repository=acme/shop&number=42")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"/pull-requests/view/reviews?{Identity}&clientId={scenario.ClientB}")).StatusCode);

        var reviews = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/reviews?{Identity}"));
        Assert.Equal(new[] { scenario.ClientA }, reviews.GetProperty("jobs").EnumerateArray().Select(job => job.GetProperty("clientId").GetGuid()));
        Assert.All(reviews.GetProperty("jobs").EnumerateArray(), job => Assert.True(job.GetProperty("hasProtocol").GetBoolean()));
        Assert.All(reviews.GetProperty("threadPasses").EnumerateArray(), pass => Assert.False(pass.GetProperty("hasProtocol").GetBoolean()));
    }

    // Every client the reader is asked for has a thread pass. The viewer holds a role in Client A only, so the pass of
    // Client B is never read and never listed, and the totals of the passes come from the reader.
    [Fact]
    public async Task AViewerSeesTheThreadPassesOfTheirClientsOnly()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var reviews = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/reviews?{Identity}&clientId={scenario.ClientA}&page=2147483647"));

        Assert.Equal(
            new[] { scenario.ClientA },
            reviews.GetProperty("threadPasses").EnumerateArray().Select(pass => pass.GetProperty("clientId").GetGuid()));
        Assert.Equal(1, reviews.GetProperty("totalThreadPasses").GetInt32());
        Assert.Equal(new[] { scenario.ClientA }, reviews.GetProperty("clients").EnumerateArray().Select(client => client.GetProperty("clientId").GetGuid()));
        Assert.Equal(int.MaxValue / 20, reviews.GetProperty("page").GetInt32());
        await this._reviews.DidNotReceive().ReadThreadPassesAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(scenario.ClientB)), Arg.Any<PullRequestIdentity>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_ReadsTheReviewsOfTheSystemClientOnly_AndIsRefusedARequestedClient()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var clients = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/clients?{Identity}"));
        var listed = clients.GetProperty("clients").EnumerateArray().ToList();
        Assert.Equal(3, listed.Count);
        Assert.False(listed.Single(client => client.GetProperty("clientId").GetGuid() == scenario.ClientA).GetProperty("contentReadable").GetBoolean());
        Assert.Equal(scenario.SystemClient, clients.GetProperty("defaultClientId").GetGuid());

        var reviews = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/reviews?{Identity}"));
        Assert.Equal(new[] { scenario.SystemClient }, reviews.GetProperty("jobs").EnumerateArray().Select(job => job.GetProperty("clientId").GetGuid()));

        var requested = await http.GetAsync($"/pull-requests/view/reviews?{Identity}&clientId={scenario.ClientA}");
        Assert.Equal(HttpStatusCode.Forbidden, requested.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(requested)).GetProperty("code").GetString());

        var overview = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view?{Identity}");
        Assert.Equal(HttpStatusCode.Forbidden, overview.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(overview)).GetProperty("code").GetString());

        await this._reviews.DidNotReceive().ReadJobsAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(scenario.ClientA) || ids.Contains(scenario.ClientB)),
            Arg.Any<PullRequestIdentity>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    [Fact]
    public async Task AnElevationForOneClient_AddsItsReviews_AndRecordsTheRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-14 review of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var reviews = await ReadJsonAsync(await http.GetAsync($"/pull-requests/view/reviews?{Identity}&clientId={scenario.ClientA}"));

        Assert.Equal(
            new[] { scenario.ClientA, scenario.SystemClient }.Order(),
            reviews.GetProperty("jobs").EnumerateArray().Select(job => job.GetProperty("clientId").GetGuid()).Order());
        Assert.Equal(2, reviews.GetProperty("totalJobs").GetInt32());
        var read = Assert.Single(
            (await factory.AuditEntriesAsync(scenario.Tenant)).Where(entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead));
        Assert.Contains("Client A", read.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnonymousCallerIsRefused()
    {
        using var http = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"/pull-requests/view/clients?{Identity}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"/pull-requests/view/reviews?{Identity}")).StatusCode);
    }

    private static IPullRequestIndexStore CreateIndex()
    {
        var index = Substitute.For<IPullRequestIndexStore>();
        index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<IReadOnlyCollection<Guid>>().Select(clientId =>
            {
                var source = Source(clientId);
                var item = new PullRequestIndexItem(
                    42, "42", "Title in the index", CodeReviewState.Open, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "feature", "main",
                    "head", null, null, null);
                return new PullRequestIndexMatch(source, new PullRequestIndexEntry(source.Id, item, PullRequestBuildStatus.None, [], null, null));
            }).ToList());
        index.FindSourcesAsync(default, default!, default).ReturnsForAnyArgs(call =>
            string.Equals(call.Arg<string>(), "acme/shop", StringComparison.OrdinalIgnoreCase)
                ? [Source(call.Arg<Guid>())]
                : Array.Empty<PullRequestIndexSource>());

        // The index of every source lists pull request 42 and no other.
        index.GetEntriesAsync(default, default!, default).ReturnsForAnyArgs(call =>
            call.Arg<IReadOnlyCollection<int>>().Contains(42)
                ? new Dictionary<int, PullRequestIndexEntry>
                {
                    [42] = new(
                        call.Arg<Guid>(),
                        new PullRequestIndexItem(
                            42, "42", "Title in the index", CodeReviewState.Open, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "feature",
                            "main", "head", null, null, null),
                        PullRequestBuildStatus.None,
                        [],
                        null,
                        null),
                }
                : new Dictionary<int, PullRequestIndexEntry>());
        return index;
    }

    private static IPullRequestViewReviewReader CreateReviews()
    {
        var reviews = Substitute.For<IPullRequestViewReviewReader>();
        reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([]);
        reviews.FindLegacyJobAsync(default, default, default, default!, default, default).ReturnsForAnyArgs((PullRequestLegacyJob?)null);
        reviews.ReadThreadPassesAsync(default!, default!, default, default).ReturnsForAnyArgs(call =>
        {
            var clientIds = call.Arg<IReadOnlyCollection<Guid>>().ToList();
            var passes = clientIds
                .Select(clientId => new PullRequestViewThreadPass(
                    clientId,
                    new PrThreadPassSummaryDto(
                        Guid.NewGuid(), ThreadPassJobStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, 10, 1, 0.01m, false),
                    false))
                .ToList();
            return new PullRequestViewThreadPassPage(passes, passes.Count, 0.01m * passes.Count, false, clientIds);
        });
        reviews.ReadContributionPayloadsAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestViewContributionSamples.None);
        reviews.ReadJobCoordinatesAsync(default, default!, default).ReturnsForAnyArgs([]);
        reviews.ReadWatermarkAsync(default, default!, default, default).ReturnsForAnyArgs((PrReviewWatermark?)null);
        reviews.ReadReviewActivityAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestReviewActivity.None);
        reviews.ReadJobsAsync(default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            var clientIds = call.Arg<IReadOnlyCollection<Guid>>().ToList();
            var jobs = clientIds
                .Select(clientId => new PullRequestViewJob(
                    clientId,
                    new PrJobSummaryDto(Guid.NewGuid(), JobStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 10, 5, [], null, false),
                    true))
                .ToList();
            return new PullRequestViewJobPage(jobs, new PullRequestViewJobTotals(jobs.Count, 10L * jobs.Count, 5L * jobs.Count, [], clientIds, false, false));
        });
        return reviews;
    }

    private static PullRequestIndexSource Source(Guid clientId) => new(
        Guid.NewGuid(), clientId, Guid.NewGuid(), ScmProvider.Forgejo, Host, Host, "acme", "acme/shop", "acme", "acme/shop", "shop", "acme",
        "acme/shop", null, null, DateTimeOffset.MaxValue, null);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private async Task GrantAsync(Guid userId, Guid clientId, ClientRole role)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.UserClientRoles.Add(
            new UserClientRoleRecord { Id = Guid.NewGuid(), UserId = userId, ClientId = clientId, Role = role, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    private HttpClient ClientFor(Guid userId, AppUserRole role)
    {
        var clients = Substitute.For<IClientAdminService>();
        clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => this._clients.ToList());
        var crawl = Substitute.For<ICrawlConfigurationRepository>();
        crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var webhooks = Substitute.For<IWebhookConfigurationRepository>();
        webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var memories = Substitute.For<IThreadMemoryRepository>();
        memories.GetDigestsForPullRequestAsync(default, default!, default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, 50));
        memories.FilterIdsByPullRequestAsync(default, default!, default!, default!, default, default, default!, default).ReturnsForAnyArgs([]);
        memories.GetDigestsByIdsAsync(default, default!, default).ReturnsForAnyArgs([]);
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPullRequestIndexStore>();
            services.AddSingleton(this._index);
            services.RemoveAll<IPullRequestViewReviewReader>();
            services.AddSingleton(this._reviews);
            services.RemoveAll<IClientAdminService>();
            services.AddSingleton(clients);
            services.RemoveAll<IThreadMemoryRepository>();
            services.AddSingleton(memories);
            services.RemoveAll<PullRequestCoverageResolver>();
            services.AddScoped(provider => new PullRequestCoverageResolver(crawl, webhooks, provider.GetRequiredService<IScmProviderRegistry>()));
            services.RemoveAll<PullRequestViewService>();
            services.AddScoped<PullRequestViewService>();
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
        this._clients.AddRange([Client(clientA, "Client A"), Client(clientB, "Client B"), Client(systemClient, "Installation client")]);
        return new Scenario(tenant, clientA, clientB, systemClient, administrator);
    }

    private sealed record Scenario(Guid Tenant, Guid ClientA, Guid ClientB, Guid SystemClient, Guid Administrator);
}
