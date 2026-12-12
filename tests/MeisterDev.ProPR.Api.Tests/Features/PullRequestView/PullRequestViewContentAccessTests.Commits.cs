// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

// Access to the commits of a pull request and to the changes of one commit, which the file list and the diff return when
// the request names the commit. The commit list and the changes of a commit are content of the pull request.
public sealed partial class PullRequestViewContentAccessTests
{
    private const string NewerCommit = "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2";
    private const string OlderCommit = "c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1";
    private const string OutsideCommit = "dddddddddddddddddddddddddddddddddddddddd";

    [Fact]
    public async Task AViewerReadsTheCommitsAndTheChangesOfACommit_AndIsRefusedACommitOutsideThePullRequest()
    {
        this.StubCommits();
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);
        var view = $"/clients/{scenario.ClientA}/pull-requests/view";

        var commits = await ReadJsonAsync(await http.GetAsync($"{view}/commits?{Identity}"));
        var files = await ReadJsonAsync(await http.GetAsync($"{view}/files?{Identity}&commit={NewerCommit.ToUpperInvariant()}"));
        var diff = await ReadJsonAsync(await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=src/codes.ts&commit={NewerCommit}"));
        var outside = await http.GetAsync($"{view}/files?{Identity}&commit={OutsideCommit}");
        var outsideDiff = await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=src/codes.ts&commit={OutsideCommit}");
        var malformed = await http.GetAsync($"{view}/files?{Identity}&commit=c2c2c2");
        var combined = await http.GetAsync($"{view}/files?{Identity}&commit={NewerCommit}&compareTo={Reviewed}");
        var unchanged = await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=README.md&commit={NewerCommit}");

        Assert.Equal("live", commits.GetProperty("source").GetString());
        Assert.Equal(Revision, commits.GetProperty("revision").GetProperty("key").GetString());
        Assert.Equal(PullRequestViewCommits.MaxCommits, commits.GetProperty("limit").GetInt32());
        Assert.False(commits.GetProperty("truncated").GetBoolean());
        var newest = commits.GetProperty("commits")[0];
        Assert.Equal(NewerCommit, newest.GetProperty("sha").GetString());
        Assert.Equal("Add the codes", newest.GetProperty("subject").GetString());
        Assert.Equal("Add the codes\n\nEach code has a percentage.", newest.GetProperty("message").GetString());
        Assert.Equal(OlderCommit, Assert.Single(newest.GetProperty("parents").EnumerateArray()).GetString());
        Assert.Equal(NewerCommit, files.GetProperty("commit").GetString());
        Assert.Equal(OlderCommit, files.GetProperty("commitParent").GetString());
        Assert.Equal(Revision, files.GetProperty("revision").GetProperty("key").GetString());
        var file = Assert.Single(files.GetProperty("files").EnumerateArray());
        Assert.Equal("src/codes.ts", file.GetProperty("filePath").GetString());
        Assert.Equal(Revision, file.GetProperty("revisionKey").GetString());
        Assert.Equal(NewerCommit, diff.GetProperty("commit").GetString());
        Assert.Equal("--- /dev/null\n+++ b/src/codes.ts\n@@ -0,0 +1 @@\n+export const codes = []\n", diff.GetProperty("unifiedDiff").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
        Assert.Contains("not in the commit list", (await ReadJsonAsync(outside)).GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, outsideDiff.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, combined.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unchanged.StatusCode);
        await this._reader.DidNotReceive().ReadCommitChangesAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Is<PullRequestViewCommit>(commit => commit.Sha == OutsideCommit), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_IsRefusedTheCommitsAndTheChangesOfACommit()
    {
        this.StubCommits();
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var view = $"/clients/{scenario.ClientA}/pull-requests/view";

        var commits = await http.GetAsync($"{view}/commits?{Identity}");
        var files = await http.GetAsync($"{view}/files?{Identity}&commit={NewerCommit}");
        var diff = await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=src/codes.ts&commit={NewerCommit}");

        foreach (var refused in new[] { commits, files, diff })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("elevation_required", (await ReadJsonAsync(refused)).GetProperty("code").GetString());
        }

        Assert.DoesNotContain(this._reader.ReceivedCalls(), call => call.GetMethodInfo().Name != "get_Provider");
    }

    [Fact]
    public async Task AnElevationAdmitsTheCommits_AndRecordsEachReadAsAContentRead()
    {
        this.StubCommits();
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-16 commits of a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var view = $"/clients/{scenario.ClientA}/pull-requests/view";

        var commits = await http.GetAsync($"{view}/commits?{Identity}");
        var files = await http.GetAsync($"{view}/files?{Identity}&commit={NewerCommit}");
        var diff = await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=src/codes.ts&commit={NewerCommit}");

        Assert.Equal(HttpStatusCode.OK, commits.StatusCode);
        Assert.Equal(HttpStatusCode.OK, files.StatusCode);
        Assert.Equal(HttpStatusCode.OK, diff.StatusCode);
        var reads = (await factory.AuditEntriesAsync(scenario.Tenant))
            .Where(entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead)
            .Select(entry => entry.Summary)
            .ToList();
        Assert.Equal(3, reads.Count);
        Assert.Contains(reads, summary => summary.Contains("the commits of a pull request", StringComparison.Ordinal));
        Assert.Contains(reads, summary => summary.Contains("the changed files of a pull request", StringComparison.Ordinal));
        Assert.Contains(reads, summary => summary.Contains("the diff of a file of a pull request", StringComparison.Ordinal));
    }

    // The newer commit adds src/codes.ts against the older commit, its first parent.
    private void StubCommits()
    {
        this._reader.ReadCommitsAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestViewCommits(
                [
                    new PullRequestViewCommit(
                        NewerCommit, [OlderCommit], "Add the codes\n\nEach code has a percentage.", false, "Bob", DateTimeOffset.UnixEpoch.AddHours(1)),
                    new PullRequestViewCommit(OlderCommit, [], "Start", false, "Bob", DateTimeOffset.UnixEpoch),
                ],
                false));
        var added = new PullRequestViewChangedFile("src/codes.ts", null, ChangeType.Add, 1, 0);
        this._reader.ReadCommitChangesAsync(default!, default!, default).ReturnsForAnyArgs(
            new PullRequestViewChanges(new PullRequestViewRevision(NewerCommit, OlderCommit), [added], []));
        this._reader.ReadCommitFileDiffAsync(default!, default!, default!, default).ReturnsForAnyArgs(
            new PullRequestViewFileDiff(
                added.Path, null, added.ChangeType, FileDiffAvailability.Available,
                "--- /dev/null\n+++ b/src/codes.ts\n@@ -0,0 +1 @@\n+export const codes = []\n",
                null, 1, 0));
    }
}
