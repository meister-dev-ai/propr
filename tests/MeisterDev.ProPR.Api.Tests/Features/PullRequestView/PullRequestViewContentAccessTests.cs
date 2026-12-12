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
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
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
///     Access to the live content of the PR view: the overview, the conversation, the changed files, the diff of a file,
///     the revisions, the state, the refresh and the reviewed marks.
///     The index lists the pull request in Client A only, through an enabled scope on an active connection, so Client A
///     covers it and ProPR reads it live with the substitute reader. The idle time is zero, so no copy is stored and
///     every request reaches the reader. The factory runs without a database connection string, so the test registers the
///     services of the PR view itself.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests(ElevationApiFactory factory) : IClassFixture<ElevationApiFactory>, IDisposable
{
    private const string Host = "https://git.example.com";
    private const string Identity = "provider=forgejo&host=https://git.example.com&repository=acme/shop&number=42";
    private const string Description = "Adds discount codes.";
    private const string Reviewed = "abcdef0123456789abcdef0123456789abcdef01";
    private const string Revision = "head:base:";

    private static readonly Guid ConnectionId = Guid.Parse("0c0c0c0c-0000-4000-8000-0000000000c1");
    private static readonly Guid ScopeId = Guid.Parse("0d0d0d0d-0000-4000-8000-0000000000d1");

    private readonly IPullRequestViewReader _reader = CreateReader();
    private readonly List<ClientDto> _clients = [];

    // Every client of a test runs on a test host of its own. A host keeps the file watchers of its configuration open,
    // and the class fixture disposes the hosts only after the last test of the class. Until then, the hosts of all tests
    // hold inotify instances, and a full test run can reach the inotify instance limit of the user and fail the start
    // of other test hosts. The hosts of a test are therefore disposed when the test ends.
    private readonly List<WebApplicationFactory<Program>> _hosts = [];
    private Guid _indexedClient;

    /// <summary>Disposes the test hosts of the test.</summary>
    public void Dispose()
    {
        foreach (var host in this._hosts)
        {
            host.Dispose();
        }
    }

    [Fact]
    public async Task AViewerReadsTheLiveContent_AndGets404ForAClientThatDoesNotReachThePullRequest()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        await this.GrantAsync(viewer, scenario.ClientB, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var overview = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view?{Identity}"));
        var threads = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/threads?{Identity}"));
        var state = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/state?{Identity}");
        var refresh = await http.PostAsync($"/clients/{scenario.ClientA}/pull-requests/view/refresh?{Identity}", null);

        Assert.Equal("live", overview.GetProperty("contentSource").GetString());
        Assert.Equal("Live title", overview.GetProperty("title").GetString());
        Assert.Equal(Description, overview.GetProperty("description").GetString());
        Assert.Equal("open", Assert.Single(overview.GetProperty("linkedItems").EnumerateArray()).GetProperty("state").GetString());
        Assert.Equal("live", threads.GetProperty("source").GetString());
        var comment = Assert.Single(Assert.Single(threads.GetProperty("threads").EnumerateArray()).GetProperty("comments").EnumerateArray());
        Assert.Equal("Looks good.", comment.GetProperty("body").GetString());
        Assert.Equal("Alice", comment.GetProperty("authorDisplayName").GetString());
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        Assert.Equal(1, (await ReadJsonAsync(state)).GetProperty("threadCount").GetInt32());
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/clients/{scenario.ClientB}/pull-requests/view/threads?{Identity}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/clients/{scenario.ClientB}/pull-requests/view/state?{Identity}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync($"/clients/{scenario.ClientB}/pull-requests/view/refresh?{Identity}", null)).StatusCode);
    }

    // The file list carries the revision key, which a diff request names. A diff request of an earlier revision receives
    // 409 with the current revision, and a path that the pull request does not change receives 404.
    [Fact]
    public async Task AViewerReadsTheFilesAndADiff_AndGets409ForAnEarlierRevision()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);

        var files = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}"));
        var diff = await ReadJsonAsync(
            await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}&path=src/pricing.ts"));
        var outdated = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision=old:base:&path=src/pricing.ts");
        var unchanged = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}&path=README.md");
        var withoutPath = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}");

        Assert.Equal("live", files.GetProperty("source").GetString());
        Assert.Equal(Revision, files.GetProperty("revision").GetProperty("key").GetString());
        Assert.Equal(Reviewed, files.GetProperty("lastReviewedHeadSha").GetString());
        var file = Assert.Single(files.GetProperty("files").EnumerateArray());
        Assert.Equal("src/pricing.ts", file.GetProperty("filePath").GetString());
        Assert.Equal("src/prices.ts", file.GetProperty("originalPath").GetString());
        Assert.Equal("Renamed", file.GetProperty("changeType").GetString());
        Assert.Equal(Revision, file.GetProperty("revisionKey").GetString());
        Assert.Equal("--- a/src/prices.ts\n+++ b/src/pricing.ts\n", diff.GetProperty("unifiedDiff").GetString());
        Assert.Equal("Available", diff.GetProperty("availability").GetString());
        Assert.Equal(Revision, diff.GetProperty("revisionKey").GetString());
        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        var conflict = await ReadJsonAsync(outdated);
        Assert.Equal("revision_changed", conflict.GetProperty("code").GetString());
        Assert.Equal("head", conflict.GetProperty("revision").GetProperty("headSha").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unchanged.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withoutPath.StatusCode);
    }

    // A comparison names the full head commit of a completed ProPR review of the pull request in the client. Another
    // value receives 400 without a provider read, and a known one is answered in lower case.
    [Fact]
    public async Task AcceptsOnlyTheHeadOfACompletedReviewAsComparison()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);
        var files = $"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}";

        var malformed = await http.GetAsync($"{files}&compareTo=1111111");
        var unknown = await http.GetAsync($"{files}&compareTo={new string('2', 40)}");
        var unknownDiff = await http.GetAsync(
            $"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}&path=src/pricing.ts&compareTo={new string('2', 40)}");
        var reviewed = await http.GetAsync($"{files}&compareTo={Reviewed.ToUpperInvariant()}");

        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownDiff.StatusCode);
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        Assert.Equal(Reviewed, (await ReadJsonAsync(reviewed)).GetProperty("compareTo").GetString());
        await this._reader.Received(1).ReadChangesAsync(Arg.Any<PullRequestViewTarget>(), Reviewed, Arg.Any<CancellationToken>());
        await this._reader.DidNotReceive().ReadChangesAsync(Arg.Any<PullRequestViewTarget>(), new string('2', 40), Arg.Any<CancellationToken>());
    }

    // The state is metadata. A platform administrator without an elevation polls it, and ProPR reads no provider for it,
    // while the content endpoints and the refresh, which reads content from the provider, are refused.
    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_GetsTheStateWithoutAProviderRead_AndIsRefusedTheContent()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var state = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/state?{Identity}");
        var overview = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view?{Identity}");
        var threads = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/threads?{Identity}");
        var refresh = await http.PostAsync($"/clients/{scenario.ClientA}/pull-requests/view/refresh?{Identity}", null);
        var files = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}");
        var diff = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}&path=src/pricing.ts");

        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        Assert.Equal("unavailable", (await ReadJsonAsync(state)).GetProperty("source").GetString());
        foreach (var refused in new[] { overview, threads, refresh, files, diff })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("elevation_required", (await ReadJsonAsync(refused)).GetProperty("code").GetString());
        }

        Assert.Empty(this._reader.ReceivedCalls().Where(call => call.GetMethodInfo().Name != "get_Provider"));
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    // With an elevation, every content read is recorded under its resource. The state stays metadata and adds no record.
    [Fact]
    public async Task AnElevationAdmitsTheContentEndpoints_AndRecordsEachContentRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-15 conversation of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var overview = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view?{Identity}");
        var threads = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/threads?{Identity}");
        var state = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/state?{Identity}");
        var files = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}");
        var diff = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/file-diff?{Identity}&revision={Revision}&path=src/pricing.ts");

        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        Assert.Equal(HttpStatusCode.OK, threads.StatusCode);
        Assert.Equal(HttpStatusCode.OK, files.StatusCode);
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
        Assert.Equal("live", (await ReadJsonAsync(state)).GetProperty("source").GetString());
        var reads = (await factory.AuditEntriesAsync(scenario.Tenant))
            .Where(entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead)
            .Select(entry => entry.Summary)
            .ToList();
        Assert.Equal(4, reads.Count);
        Assert.Contains(reads, summary => summary.Contains("the conversation of a pull request", StringComparison.Ordinal));
        Assert.Contains(reads, summary => summary.Contains("the overview of a pull request", StringComparison.Ordinal));
        Assert.Contains(reads, summary => summary.Contains("the changed files of a pull request", StringComparison.Ordinal));
        Assert.Contains(reads, summary => summary.Contains("the diff of a file of a pull request", StringComparison.Ordinal));
    }

    private static IPullRequestViewReader CreateReader()
    {
        var reader = Substitute.For<IPullRequestViewReader>();
        reader.Provider.Returns(ScmProvider.Forgejo);
        reader.ReadOverviewAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewLiveOverview(
                "Live title", Description, CodeReviewState.Open, new PullRequestIndexPerson("bob", "Bob"), "feature", "main",
                $"{Host}/acme/shop/pulls/42", new PullRequestViewRevision("head", "base"),
                [new PullRequestViewLinkedItem("3", "Issue", "Discount codes", "open", $"{Host}/acme/shop/issues/3")]));
        reader.ReadConversationAsync(default!, default!, default).ReturnsForAnyArgs(call => PullRequestViewOwnership.Mark(
            [
                new PullRequestViewThread(
                    "comment-1", null, PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch,
                    [new PullRequestViewComment("1", "alice", "Alice", null, false, DateTimeOffset.UnixEpoch, null, "Looks good.")]),
            ],
            call.Arg<ThreadOwnershipResolver>()));
        var renamed = new PullRequestViewChangedFile("src/pricing.ts", "src/prices.ts", ChangeType.Rename, 0, 0);
        reader.ReadChangesAsync(default!, default, default).ReturnsForAnyArgs(
            new PullRequestViewChanges(new PullRequestViewRevision("head", "base"), [renamed], []));
        reader.ReadRevisionsAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewRevisions(
                [
                    new PullRequestViewRevisionEntry("head", null, "Apply the discount", "Bob", DateTimeOffset.UnixEpoch.AddHours(1)),
                    new PullRequestViewRevisionEntry(Listed, null, "Add discount codes", "Bob", DateTimeOffset.UnixEpoch),
                ],
                false));
        reader.ReadFileDiffAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(
            new PullRequestViewFileDiff(
                renamed.Path, renamed.OriginalPath, renamed.ChangeType, FileDiffAvailability.Available, "--- a/src/prices.ts\n+++ b/src/pricing.ts\n", null,
                0, 0));
        return reader;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static ClientDto Client(Guid id, string name) =>
        new(id, name, true, DateTimeOffset.UtcNow, CommentResolutionBehavior.Silent, null, null, null, true);

    private static PullRequestIndexSource Source(Guid clientId) => new(
        Guid.NewGuid(), clientId, ConnectionId, ScmProvider.Forgejo, Host, Host, "acme", "acme/shop", "acme", "acme/shop", "shop", "acme",
        "acme/shop", null, null, DateTimeOffset.MaxValue, null, ScopeIds: [ScopeId]);

    private IPullRequestIndexStore CreateIndex()
    {
        var index = Substitute.For<IPullRequestIndexStore>();
        index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<IReadOnlyCollection<Guid>>().Where(clientId => clientId == this._indexedClient).Select(clientId =>
            {
                var source = Source(clientId);
                var item = new PullRequestIndexItem(
                    42, "42", "Title in the index", CodeReviewState.Open, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "feature", "main",
                    "head", null, null, null);
                return new PullRequestIndexMatch(source, new PullRequestIndexEntry(source.Id, item, PullRequestBuildStatus.None, [], null, null));
            }).ToList());
        index.FindSourcesAsync(default, default!, default).ReturnsForAnyArgs(call =>
            call.Arg<Guid>() == this._indexedClient ? [Source(call.Arg<Guid>())] : Array.Empty<PullRequestIndexSource>());
        return index;
    }

    private async Task GrantAsync(Guid userId, Guid clientId, ClientRole role)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.UserClientRoles.Add(
            new UserClientRoleRecord { Id = Guid.NewGuid(), UserId = userId, ClientId = clientId, Role = role, AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    private HttpClient ClientFor(Guid userId, AppUserRole role, Action<IServiceCollection>? configure = null)
    {
        var index = this.CreateIndex();
        var reviews = Substitute.For<IPullRequestViewReviewReader>();
        reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([]);
        reviews.ReadJobCoordinatesAsync(default, default!, default).ReturnsForAnyArgs([]);
        reviews.ReadWatermarkAsync(default, default!, default, default).ReturnsForAnyArgs((PrReviewWatermark?)null);
        reviews.ReadReviewActivityAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestReviewActivity.None);
        reviews.FindLegacyJobAsync(default, default, default, default!, default, default).ReturnsForAnyArgs((PullRequestLegacyJob?)null);
        reviews.ReadReviewedHeadsAsync(default, default!, default).ReturnsForAnyArgs([Reviewed]);
        var clients = Substitute.For<IClientAdminService>();
        clients.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => this._clients.ToList());
        var crawl = Substitute.For<ICrawlConfigurationRepository>();
        crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var webhooks = Substitute.For<IWebhookConfigurationRepository>();
        webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetByClientIdAsync(default, default).ReturnsForAnyArgs(call =>
        [
            new ClientScmConnectionDto(
                ConnectionId, call.Arg<Guid>(), ScmProvider.Forgejo, Host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Forgejo", true,
                "verified", null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        var scopes = Substitute.For<IClientScmScopeRepository>();
        scopes.GetByConnectionIdAsync(default, default, default).ReturnsForAnyArgs(call =>
        [
            new ClientScmScopeDto(
                ScopeId, call.ArgAt<Guid>(0), ConnectionId, "organization", "acme", "acme", "Acme", "verified", true, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPullRequestIndexStore>();
            services.AddSingleton(index);
            services.RemoveAll<IPullRequestViewReviewReader>();
            services.AddSingleton(reviews);
            services.RemoveAll<IClientAdminService>();
            services.AddSingleton(clients);
            services.RemoveAll<IClientScmConnectionRepository>();
            services.AddSingleton(connections);
            services.RemoveAll<PullRequestCoverageResolver>();
            services.AddScoped(provider => new PullRequestCoverageResolver(
                crawl, webhooks, provider.GetRequiredService<IScmProviderRegistry>(), index, connections, scopes));
            services.RemoveAll<PullRequestViewService>();
            services.AddScoped<PullRequestViewService>();
            services.RemoveAll<IPullRequestViewReader>();
            services.AddSingleton(this._reader);
            services.RemoveAll<IPullRequestViewCopyStore>();
            services.AddSingleton(Substitute.For<IPullRequestViewCopyStore>());
            services.RemoveAll<IPullRequestReviewMarkStore>();
            services.AddSingleton<IPullRequestReviewMarkStore>(this._marks);
            services.RemoveAll<IPullRequestReviewDraftStore>();
            services.AddSingleton<IPullRequestReviewDraftStore>(this._drafts);
            services.RemoveAll<PullRequestReviewDraftService>();
            services.AddScoped<PullRequestReviewDraftService>();
            services.RemoveAll<PullRequestViewContentService>();
            services.AddScoped<PullRequestViewContentService>();
            services.RemoveAll<PullRequestCommentService>();
            services.AddScoped(this.CreateCommentService);
            services.RemoveAll<IPullRequestReadinessReader>();
            services.AddSingleton(this._readinessReader);
            services.RemoveAll<PullRequestWriteAccess>();
            services.AddScoped(this.CreateWriteAccess);
            services.RemoveAll<PullRequestActionService>();
            services.AddScoped(this.CreateActionService);
            services.Configure<PullRequestViewCopyOptions>(options => options.IdleTime = TimeSpan.Zero);
            configure?.Invoke(services);
        }));
        this._hosts.Add(host);
        var http = host.CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, role));
        return http;
    }

    private async Task<Scenario> ScenarioAsync()
    {
        var tenant = await factory.SeedTenantAsync("Acme");
        var clientA = await factory.SeedClientAsync(tenant, "Client A");
        var clientB = await factory.SeedClientAsync(tenant, "Client B");
        var administrator = await factory.SeedUserAsync($"operator-{Guid.NewGuid():N}", AppUserRole.Admin);
        this._clients.AddRange([Client(clientA, "Client A"), Client(clientB, "Client B")]);
        this._indexedClient = clientA;
        return new Scenario(tenant, clientA, clientB, administrator);
    }

    private sealed record Scenario(Guid Tenant, Guid ClientA, Guid ClientB, Guid Administrator);
}
