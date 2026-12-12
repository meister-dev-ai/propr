// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.TestSupport;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     The endpoints of a review: collecting, changing, deleting and posting drafts, the form of a request, the license, the
///     roles, and that nobody reads the drafts of another user.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private readonly MemoryReviewDraftStore _drafts = new();

    [Fact]
    public async Task AUserCollectsDrafts_ChangesOne_AndSubmitsThemTogether()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ServeRenamedDiff();
        this._writer.PostFileThreadAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(new PullRequestCommentWritten("9003", null));
        using var http = this.ClientFor(user, AppUserRole.User);
        var review = ReviewPath(scenario.ClientA);

        var general = await CreatedAsync(await http.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }));
        var line = await CreatedAsync(
            await http.PostAsJsonAsync(
                $"{review}?{Identity}",
                new { text = "On the line.", anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "old", line = 4 } }));
        var reply = await CreatedAsync(await http.PostAsJsonAsync($"{review}?{Identity}", new { text = "Done.", threadKey = "comment-1" }));
        var changed = await http.PutAsJsonAsync($"{review}/{general.GetProperty("id").GetGuid()}?{Identity}", new { text = "Changed." });
        var listed = (await ReadJsonAsync(await http.GetAsync($"{review}?{Identity}"))).GetProperty("drafts");

        Assert.Equal(["comment", "line", "reply"], new[] { general, line, reply }.Select(draft => draft.GetProperty("kind").GetString()));
        Assert.Equal("old", line.GetProperty("anchor").GetProperty("side").GetString());
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(["Changed.", "On the line.", "Done."], listed.EnumerateArray().Select(draft => draft.GetProperty("text").GetString()));
        Assert.All(listed.EnumerateArray(), draft => Assert.Equal("in_review", draft.GetProperty("state").GetString()));
        await this._writer.DidNotReceiveWithAnyArgs().PostGeneralAsync(default!, default!, default!, default);

        var withoutDrafts = await http.PostAsJsonAsync($"{review}/submit?{Identity}", new { draftIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.BadRequest, withoutDrafts.StatusCode);

        var submitted = await SubmitAsync(http, review, general, line, reply);

        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var body = await ReadJsonAsync(submitted);
        Assert.Equal(
            ["9001", "9003", "9002"],
            body.GetProperty("results").EnumerateArray().Select(result => result.GetProperty("written").GetProperty("commentId").GetString()));
        Assert.Empty(body.GetProperty("drafts").EnumerateArray());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("state").ValueKind);
        await this._writer.Received(1).PostGeneralAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Any<ProviderWriteCredential>(), "Changed.", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACommentOfTheChatJoinsTheReviewOnce()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var message = Guid.NewGuid();

        var first = await CreatedAsync(
            await http.PostAsJsonAsync($"{ReviewPath(scenario.ClientA)}?{Identity}", new { text = CommentText, chatMessageId = message }));
        var second = await http.PostAsJsonAsync($"{ReviewPath(scenario.ClientA)}?{Identity}", new { text = CommentText, chatMessageId = message });

        Assert.Equal(message, first.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("draft_unavailable", (await ReadJsonAsync(second)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ADraftWithFieldsThatDoNotFitTogether_Is400()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4 };
        var requests = new object[]
        {
            new { text = " " },
            new { text = new string('t', 8001) },
            new { text = CommentText, threadKey = " " },
            new { text = CommentText, threadKey = "comment-1", anchor },
            new { text = CommentText, threadKey = "comment-1", status = "fixed" },
            new { status = "fixed" },
            new { threadKey = "comment-1", status = "done" },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "left", line = 4 } },
        };

        foreach (var request in requests)
        {
            var post = await http.PostAsJsonAsync($"{ReviewPath(scenario.ClientA)}?{Identity}", request);

            Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await ReadJsonAsync(post)).GetProperty("error").GetString()));
        }

        Assert.Empty(this._drafts.All);
    }

    [Fact]
    public async Task ARefusedDraftStaysWithTheReason_AndAPostedDraftCannotBePostedAgain()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this._writer.PostGeneralAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(PullRequestWriteFailure.Throttled, "Forgejo limits the requests.", TimeSpan.FromSeconds(30)));
        using var http = this.ClientFor(user, AppUserRole.User);
        var review = ReviewPath(scenario.ClientA);
        var draft = await CreatedAsync(await http.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }));
        var post = $"{review}/{draft.GetProperty("id").GetGuid()}/post?{Identity}";

        var submitted = await ReadJsonAsync(await SubmitAsync(http, review, draft));
        var throttled = await http.PostAsync(post, null);
        this._writer.PostGeneralAsync(default!, default!, default!, default).ReturnsForAnyArgs(new PullRequestCommentWritten("9001", "comment-9001"));
        var posted = await http.PostAsync(post, null);
        var again = await http.PostAsync(post, null);

        var refused = Assert.Single(submitted.GetProperty("results").EnumerateArray()).GetProperty("refused");
        Assert.Equal(("throttled", 30), (refused.GetProperty("code").GetString(), refused.GetProperty("retryAfterSeconds").GetInt32()));
        Assert.Equal("throttled", Assert.Single(submitted.GetProperty("drafts").EnumerateArray()).GetProperty("refusalCode").GetString());
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("draft_unavailable", (await ReadJsonAsync(again)).GetProperty("code").GetString());
        Assert.Empty(this._drafts.All);
    }

    [Fact]
    public async Task AnotherUserOfTheClientNeitherReadsNorChangesNorPostsADraft()
    {
        var scenario = await this.ScenarioAsync();
        using var asOwner = this.ClientFor(await this.ClientUserAsync(scenario), AppUserRole.User);
        using var asOther = this.ClientFor(await this.ClientUserAsync(scenario), AppUserRole.User);
        var review = ReviewPath(scenario.ClientA);
        var id = (await CreatedAsync(await asOwner.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }))).GetProperty("id").GetGuid();

        var listed = await ReadJsonAsync(await asOther.GetAsync($"{review}?{Identity}"));
        var changed = await asOther.PutAsJsonAsync($"{review}/{id}?{Identity}", new { text = "Changed." });
        var posted = await asOther.PostAsync($"{review}/{id}/post?{Identity}", null);
        await asOther.DeleteAsync($"{review}/{id}?{Identity}");
        await asOther.DeleteAsync($"{review}?{Identity}");

        Assert.Empty(listed.GetProperty("drafts").EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, posted.StatusCode);
        Assert.Equal(CommentText, Assert.Single(this._drafts.All).Content.Text);

        Assert.Equal(HttpStatusCode.NoContent, (await asOwner.DeleteAsync($"{review}/{id}?{Identity}")).StatusCode);
        Assert.Empty(this._drafts.All);
    }

    [Fact]
    public async Task WithoutTheCapability_EveryWriteOfAReviewIs409_AndTheUserStillReadsAndDeletesTheDrafts()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var licensed = this.ClientFor(user, AppUserRole.User);
        var review = ReviewPath(scenario.ClientA);
        var id = (await CreatedAsync(await licensed.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }))).GetProperty("id").GetGuid();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, Unlicensed()));

        await AssertUnlicensedAsync(await http.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }));
        await AssertUnlicensedAsync(await http.PutAsJsonAsync($"{review}/{id}?{Identity}", new { text = "Changed." }));
        await AssertUnlicensedAsync(await http.PostAsync($"{review}/{id}/post?{Identity}", null));
        await AssertUnlicensedAsync(await http.PostAsJsonAsync($"{review}/submit?{Identity}", new { draftIds = new[] { id } }));

        Assert.Single((await ReadJsonAsync(await http.GetAsync($"{review}?{Identity}"))).GetProperty("drafts").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{review}?{Identity}")).StatusCode);
        Assert.Empty(this._drafts.All);
    }

    [Fact]
    public async Task AViewerAndAnAdministratorWithoutAnElevation_CannotWriteAReview()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        var stranger = await factory.SeedUserAsync($"stranger-{Guid.NewGuid():N}", AppUserRole.User);
        using var asViewer = this.ClientFor(viewer, AppUserRole.User);
        using var asStranger = this.ClientFor(stranger, AppUserRole.User);
        using var asAdministrator = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var review = ReviewPath(scenario.ClientA);

        var byViewer = await asViewer.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText });
        Assert.Equal((HttpStatusCode.Forbidden, "comment_role"), (byViewer.StatusCode, (await ReadJsonAsync(byViewer)).GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await asStranger.GetAsync($"{review}?{Identity}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await asStranger.PostAsJsonAsync($"{review}/submit?{Identity}", new { draftIds = new[] { Guid.NewGuid() } })).StatusCode);
        foreach (var answer in new[]
                 {
                     await asAdministrator.GetAsync($"{review}?{Identity}"),
                     await asAdministrator.PostAsJsonAsync($"{review}?{Identity}", new { text = CommentText }),
                     await asAdministrator.PostAsJsonAsync($"{review}/submit?{Identity}", new { draftIds = new[] { Guid.NewGuid() } }),
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Equal("elevation_required", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        }

        Assert.Empty(this._drafts.All);
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient http, string review, params JsonElement[] drafts) =>
        http.PostAsJsonAsync($"{review}/submit?{Identity}", new { draftIds = drafts.Select(draft => draft.GetProperty("id").GetGuid()) });

    private static string ReviewPath(Guid clientId) => $"/clients/{clientId}/pull-requests/view/review-drafts";

    private static async Task<JsonElement> CreatedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadJsonAsync(response);
    }
}
