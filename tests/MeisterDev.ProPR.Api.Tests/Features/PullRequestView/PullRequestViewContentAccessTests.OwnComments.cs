// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the endpoints that edit and delete own comments. The conversation of the substitute reader holds the
///     general comment comment-1 of alice, and the token of every user belongs to alice unless a test changes it.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    [Fact]
    public async Task AClientUserEditsAndDeletesAnOwnComment_AndTheAccessListsTheKindsOfThread()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var own = $"/clients/{scenario.ClientA}/pull-requests/view/comments/own";

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var edit = await http.PutAsJsonAsync($"{own}?{Identity}", new { threadKey = "comment-1", commentId = "1", text = "Looks good to me." });
        var delete = await http.DeleteAsync($"{own}?{Identity}&threadKey=comment-1&commentId=1");

        Assert.Equal(["general", "file"], access.GetProperty("editableThreadKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
        Assert.Equal(["general", "file"], access.GetProperty("deletableThreadKinds").EnumerateArray().Select(kind => kind.GetString()).ToArray());
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var edited = await ReadJsonAsync(edit);
        Assert.Equal("1", edited.GetProperty("commentId").GetString());
        Assert.Equal("comment-1", edited.GetProperty("threadKey").GetString());
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        Assert.Equal("1", (await ReadJsonAsync(delete)).GetProperty("commentId").GetString());
        await this._writer.Received(1).EditAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"),
            Arg.Is<PullRequestViewThread>(thread => thread.ThreadId == "comment-1"), Arg.Is<PullRequestViewComment>(comment => comment.CommentId == "1"),
            "Looks good to me.", Arg.Any<CancellationToken>());
        await this._writer.Received(1).DeleteAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Any<ProviderWriteCredential>(), Arg.Any<PullRequestViewThread>(),
            Arg.Is<PullRequestViewComment>(comment => comment.CommentId == "1"), Arg.Any<CancellationToken>());
        this._accountAudit.Received(1).PullRequestCommentEdited(Arg.Is<PullRequestCommentAudit>(audit => audit.UserId == user && audit.CommentId == "1"));
        this._accountAudit.Received(1).PullRequestCommentDeleted(Arg.Is<PullRequestCommentAudit>(audit => audit.UserId == user && audit.CommentId == "1"));
    }

    [Fact]
    public async Task ACommentOfAnotherAccount_Is403NotOwnComment_AndAViewerGetsCommentRole()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        var carol = new PersonalScmCredentialDto(
            TokenId, ScmProvider.Forgejo, Host, "acme", "Forgejo work", "carol", PersonalScmRepositorySelection.All, [], DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        this._tokens.ListAsync(user, Arg.Any<CancellationToken>()).Returns([carol]);
        using var http = this.ClientFor(user, AppUserRole.User);
        using var viewerHttp = this.ClientFor(viewer, AppUserRole.User);
        var own = $"/clients/{scenario.ClientA}/pull-requests/view/comments/own";

        var edit = await http.PutAsJsonAsync($"{own}?{Identity}", new { threadKey = "comment-1", commentId = "1", text = "Changed." });
        var delete = await http.DeleteAsync($"{own}?{Identity}&threadKey=comment-1&commentId=1");
        var viewerDelete = await viewerHttp.DeleteAsync($"{own}?{Identity}&threadKey=comment-1&commentId=1");

        foreach (var refused in new[] { edit, delete })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var body = await ReadJsonAsync(refused);
            Assert.Equal("not_own_comment", body.GetProperty("code").GetString());
            Assert.Contains("carol", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, viewerDelete.StatusCode);
        Assert.Equal("comment_role", (await ReadJsonAsync(viewerDelete)).GetProperty("code").GetString());
        await this._writer.DidNotReceiveWithAnyArgs().EditAsync(default!, default!, default!, default!, default!, default);
        await this._writer.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task AMissingCommentIdOrThreadKeyOrAnEmptyText_Is400BeforeATokenIsLookedUp_AndAnUnknownCommentIs404()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var own = $"/clients/{scenario.ClientA}/pull-requests/view/comments/own";

        var withoutComment = await http.PutAsJsonAsync($"{own}?{Identity}", new { threadKey = "comment-1", text = "Changed." });
        var emptyText = await http.PutAsJsonAsync($"{own}?{Identity}", new { threadKey = "comment-1", commentId = "1", text = " " });
        var deleteWithoutThread = await http.DeleteAsync($"{own}?{Identity}&commentId=1");
        foreach (var refused in new[] { withoutComment, emptyText, deleteWithoutThread })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);

        var unknown = await http.DeleteAsync($"{own}?{Identity}&threadKey=comment-1&commentId=2");

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("comment_not_found", (await ReadJsonAsync(unknown)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task APlatformAdministratorDeletesUnderAnElevation_AndTheTenantRecordsTheRequest()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-18 remove a duplicate comment", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var delete = await http.DeleteAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments/own?{Identity}&threadKey=comment-1&commentId=1");

        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var write = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested the deletion of a comment on a pull request in client Client A", write.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("personal-token", write.Summary + write.Detail, StringComparison.Ordinal);
    }
}
