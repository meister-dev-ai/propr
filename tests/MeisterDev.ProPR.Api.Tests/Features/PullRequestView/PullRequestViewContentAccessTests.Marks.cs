// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

// The revision list and the reviewed marks. The reader lists the commits "head" and Listed, and the head of the pull
// request is "head", so a mark at Listed is checked with the comparison of that commit, which lists src/pricing.ts.
// Marked is a commit outside the pull request.
public sealed partial class PullRequestViewContentAccessTests
{
    private const string Listed = "3333333333333333333333333333333333333333";
    private const string Marked = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly MemoryMarkStore _marks = new();

    // Each user reads and changes only their own marks. A mark on a file that changed since its head commit is outdated,
    // and a mark on a file that did not change is valid.
    [Fact]
    public async Task EachUserReadsAndChangesOnlyTheirOwnMarks()
    {
        var scenario = await this.ScenarioAsync();
        var alice = await this.ViewerAsync(scenario);
        var bob = await this.ViewerAsync(scenario);
        using var aliceHttp = this.ClientFor(alice, AppUserRole.User);
        using var bobHttp = this.ClientFor(bob, AppUserRole.User);
        var marks = $"/clients/{scenario.ClientA}/pull-requests/view/review-marks?{Identity}";

        var marked = await aliceHttp.PutAsJsonAsync(
            marks,
            new
            {
                headSha = Listed,
                files = new[] { new { path = "src/other.ts", reviewed = true }, new { path = "src/pricing.ts", reviewed = true } }
            });
        var bobsMarks = await ReadJsonAsync(await bobHttp.GetAsync(marks));
        var alicesMarks = await ReadJsonAsync(await aliceHttp.GetAsync(marks));
        var unmarked = await aliceHttp.PutAsJsonAsync(marks, new { headSha = Listed, files = new[] { new { path = "src/pricing.ts", reviewed = false } } });
        var afterUnmark = await ReadJsonAsync(await aliceHttp.GetAsync(marks));

        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        Assert.Empty(bobsMarks.GetProperty("marks").EnumerateArray());
        Assert.Equal(Listed, alicesMarks.GetProperty("lastMarkedHeadSha").GetString());
        Assert.Equal("head", alicesMarks.GetProperty("revision").GetProperty("headSha").GetString());
        Assert.Equal(
            [("src/other.ts", "valid"), ("src/pricing.ts", "outdated")],
            alicesMarks.GetProperty("marks").EnumerateArray()
                .Select(mark => (mark.GetProperty("filePath").GetString(), mark.GetProperty("status").GetString())));
        Assert.Equal(HttpStatusCode.NoContent, unmarked.StatusCode);
        Assert.Equal("src/other.ts", Assert.Single(afterUnmark.GetProperty("marks").EnumerateArray()).GetProperty("filePath").GetString());
    }

    // A change of the marks names the current head or a revision of the pull request. After a force push removed the head
    // commit of a mark from the revision list, the user who marked the file still compares with that commit, and another
    // viewer is refused.
    [Fact]
    public async Task AChangeOutsideTheRevisionsIsRefused_AndTheHeadOfAMarkStaysAComparisonForItsUser()
    {
        var scenario = await this.ScenarioAsync();
        var alice = await this.ViewerAsync(scenario);
        var bob = await this.ViewerAsync(scenario);
        using var aliceHttp = this.ClientFor(alice, AppUserRole.User);
        using var bobHttp = this.ClientFor(bob, AppUserRole.User);
        var marks = $"/clients/{scenario.ClientA}/pull-requests/view/review-marks?{Identity}";
        var files = $"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}&compareTo={Listed}";
        var file = new { path = "src/pricing.ts", reviewed = true };

        var outside = await aliceHttp.PutAsJsonAsync(marks, new { headSha = Marked, files = new[] { file } });
        var listed = await aliceHttp.PutAsJsonAsync(marks, new { headSha = Listed, files = new[] { file } });
        this._reader.ReadRevisionsAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewRevisions([new PullRequestViewRevisionEntry("head", null, "Apply the discount", "Bob", DateTimeOffset.UnixEpoch)], false));
        var compared = await aliceHttp.GetAsync(files);
        var refused = await bobHttp.GetAsync(files);

        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
        Assert.StartsWith("headSha is neither", (await ReadJsonAsync(outside)).GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, listed.StatusCode);
        Assert.Equal([Listed], this._marks.All.Select(mark => mark.HeadSha));
        Assert.Equal(HttpStatusCode.OK, compared.StatusCode);
        Assert.Equal(Listed, (await ReadJsonAsync(compared)).GetProperty("compareTo").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    // ProPR reads no provider for the marks of a platform administrator, also during an elevation, so reading the marks
    // records no content read, and a mark at an earlier head commit is outdated.
    [Fact]
    public async Task AnElevatedAdministratorReadsTheMarksWithoutAProviderRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-17 reviewed marks of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        await this._marks.SetAsync(
            scenario.Administrator,
            scenario.ClientA,
            new PullRequestIdentity(ScmProvider.Forgejo, Host, "acme/shop", 42),
            Listed,
            new Dictionary<string, string?> { ["src/other.ts"] = null },
            [],
            DateTimeOffset.UnixEpoch,
            default);
        this._reader.ClearReceivedCalls();

        var marks = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/review-marks?{Identity}");

        Assert.Equal(HttpStatusCode.OK, marks.StatusCode);
        Assert.Equal("outdated", Assert.Single((await ReadJsonAsync(marks)).GetProperty("marks").EnumerateArray()).GetProperty("status").GetString());
        Assert.Empty(this._reader.ReceivedCalls().Where(call => call.GetMethodInfo().Name != "get_Provider"));
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    // A change names a full head commit and lists each file once, with a valid path. A caller without a role in the client
    // is refused, and a client that does not reach the pull request receives 404.
    [Fact]
    public async Task RefusesMalformedChanges_CallersWithoutARole_AndClientsThatDoNotReachThePullRequest()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await this.ViewerAsync(scenario);
        var stranger = await factory.SeedUserAsync($"stranger-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, stranger, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientB, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);
        using var strangerHttp = this.ClientFor(stranger, AppUserRole.User);
        var marks = $"/clients/{scenario.ClientA}/pull-requests/view/review-marks?{Identity}";
        var file = new { path = "src/pricing.ts", reviewed = true };

        object[] malformed =
        [
            new { headSha = "aaaaaaa", files = new[] { file } },
            new { headSha = Marked, files = Array.Empty<object>() },
            new { headSha = Marked, files = new[] { file, file } },
            new { headSha = Marked, files = new[] { new { path = "", reviewed = true } } },
            new { headSha = Marked, files = new[] { new { path = new string('a', 1025), reviewed = true } } },
            new { headSha = Marked, files = Enumerable.Range(0, 3001).Select(index => new { path = $"src/{index}.ts", reviewed = true }).ToArray() },
        ];
        var refused = new List<HttpStatusCode>();
        foreach (var body in malformed)
        {
            refused.Add((await http.PutAsJsonAsync(marks, body)).StatusCode);
        }

        var withoutRole = await strangerHttp.GetAsync(marks);
        var withoutRoleChange = await strangerHttp.PutAsJsonAsync(marks, new { headSha = Marked, files = new[] { file } });
        var notReached = await http.GetAsync($"/clients/{scenario.ClientB}/pull-requests/view/review-marks?{Identity}");
        var notReachedChange = await http.PutAsJsonAsync(
            $"/clients/{scenario.ClientB}/pull-requests/view/review-marks?{Identity}", new { headSha = Marked, files = new[] { file } });
        var anonymous = await factory.CreateClient().GetAsync(marks);

        Assert.All(refused, status => Assert.Equal(HttpStatusCode.BadRequest, status));
        Assert.Equal(HttpStatusCode.Forbidden, withoutRole.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, withoutRoleChange.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notReached.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notReachedChange.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Empty(this._marks.All);
    }

    // The revision list is content. A viewer reads it, and the file list accepts each of its commits as comparison. A
    // platform administrator without an elevation is refused the list and reads their marks without a provider read.
    [Fact]
    public async Task AViewerReadsTheRevisions_AndComparesWithAListedCommit()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await this.ViewerAsync(scenario);
        using var http = this.ClientFor(viewer, AppUserRole.User);
        using var administrator = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var revisions = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/revisions?{Identity}"));
        var compared = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/files?{Identity}&compareTo={Listed}");
        var refusedRevisions = await administrator.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/revisions?{Identity}");
        this._reader.ClearReceivedCalls();
        var administratorMarks = await administrator.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/review-marks?{Identity}");

        Assert.Equal("live", revisions.GetProperty("source").GetString());
        Assert.Equal(
            ["head", Listed],
            revisions.GetProperty("revisions").EnumerateArray().Select(revision => revision.GetProperty("headSha").GetString()));
        Assert.Equal("Add discount codes", revisions.GetProperty("revisions")[1].GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, compared.StatusCode);
        Assert.Equal(Listed, (await ReadJsonAsync(compared)).GetProperty("compareTo").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, refusedRevisions.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(refusedRevisions)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, administratorMarks.StatusCode);
        Assert.Empty(this._reader.ReceivedCalls().Where(call => call.GetMethodInfo().Name != "get_Provider"));
    }

    // With an elevation, a read of the revision list is recorded under its resource.
    [Fact]
    public async Task AnElevationAdmitsTheRevisions_AndRecordsTheRead()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-16 revisions of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var revisions = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/revisions?{Identity}");

        Assert.Equal(HttpStatusCode.OK, revisions.StatusCode);
        var read = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
        Assert.Contains("the revisions of a pull request", read.Summary, StringComparison.Ordinal);
    }

    private async Task<Guid> ViewerAsync(Scenario scenario)
    {
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        return viewer;
    }

    // Keeps the marks in memory, per user, client, pull request and path.
    private sealed class MemoryMarkStore : IPullRequestReviewMarkStore
    {
        private readonly ConcurrentDictionary<(Guid User, Guid Client, string PullRequest, string Path), PullRequestReviewMark> _marks = new();

        public IReadOnlyCollection<PullRequestReviewMark> All => this._marks.Values.ToList();

        public Task<IReadOnlyList<PullRequestReviewMark>> ReadAsync(Guid userId, Guid clientId, PullRequestIdentity identity, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PullRequestReviewMark>>(
                this._marks
                    .Where(entry => entry.Key.User == userId && entry.Key.Client == clientId && entry.Key.PullRequest == identity.Key)
                    .Select(entry => entry.Value)
                    .OrderBy(mark => mark.FilePath, StringComparer.Ordinal)
                    .ToList());

        public Task<bool> SetAsync(
            Guid userId,
            Guid clientId,
            PullRequestIdentity identity,
            string headSha,
            IReadOnlyDictionary<string, string?> marked,
            IReadOnlyCollection<string> unmarked,
            DateTimeOffset now,
            CancellationToken ct)
        {
            foreach (var path in unmarked)
            {
                this._marks.TryRemove((userId, clientId, identity.Key, path), out _);
            }

            foreach (var (path, diffVersion) in marked)
            {
                this._marks[(userId, clientId, identity.Key, path)] = new PullRequestReviewMark(path, headSha, now, diffVersion);
            }

            return Task.FromResult(true);
        }

        public Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(0);
    }
}
