// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Comments on lines through the comment endpoint: the form of the anchor, the refusals of a new revision, of lines
///     outside the diff and of a position that the provider refused, and the roles.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    // The renamed file of the reader, with lines 3 to 5 on both sides.
    private const string RenamedDiff = "--- a/src/prices.ts\n+++ b/src/pricing.ts\n@@ -3,3 +3,3 @@\n a\n-b\n+c\n d\n";

    [Fact]
    public async Task AMalformedAnchor_Is400BeforeATokenIsLookedUp()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var requests = new object[]
        {
            new { text = CommentText, anchor = new { revisionKey = "", path = "src/pricing.ts", side = "new", line = 4 } },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "left", line = 4 } },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 0 } },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4, startLine = 5 } },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "old", line = 4, oldLine = 4 } },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4, startColumn = 3 } },
            new
            {
                text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4, startColumn = 5, endColumn = 5 }
            },
            new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4, quote = new string('q', 1501) } },
            new
            {
                text = new string('t', 6500),
                anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4, quote = new string('q', 1500) }
            },
        };

        foreach (var request in requests)
        {
            var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", request);

            Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await ReadJsonAsync(post)).GetProperty("error").GetString()));
        }

        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Fact]
    public async Task ALineCommentOnAnEarlierRevision_Is409WithTheCurrentRevision()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);

        var post = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}",
            new { text = CommentText, anchor = new { revisionKey = "earlier:base:", path = "src/pricing.ts", side = "new", line = 4 } });

        Assert.Equal(HttpStatusCode.Conflict, post.StatusCode);
        var body = await ReadJsonAsync(post);
        Assert.Equal("revision_changed", body.GetProperty("code").GetString());
        Assert.Equal(Revision, body.GetProperty("revision").GetProperty("key").GetString());
        Assert.Equal("head", body.GetProperty("revision").GetProperty("headSha").GetString());
        await this._writer.DidNotReceiveWithAnyArgs().PostFileThreadAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task LinesOutsideTheDiff_And_APositionThatTheProviderRefused_Are409()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ServeRenamedDiff();
        this._writer.PostFileThreadAsync(default!, default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(PullRequestWriteFailure.AnchorRefused, "Forgejo refused the comment on this line (HTTP 422).", providerStatus: 422));
        using var http = this.ClientFor(user, AppUserRole.User);
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}";

        var outside = await http.PostAsJsonAsync(
            comments, new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 9 } });
        var refused = await http.PostAsJsonAsync(
            comments, new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "old", line = 4 } });

        Assert.Equal(HttpStatusCode.Conflict, outside.StatusCode);
        Assert.Equal("line_outside_diff", (await ReadJsonAsync(outside)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await ReadJsonAsync(refused);
        Assert.Equal("anchor_refused", body.GetProperty("code").GetString());
        Assert.Equal(422, body.GetProperty("providerStatus").GetInt32());
    }

    [Fact]
    public async Task AClientUserCommentsOnLines_AndTheWriterReceivesThePathsOfTheFileList()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ServeRenamedDiff();
        this._writer.PostFileThreadAsync(default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(new PullRequestCommentWritten("9003", null));
        using var http = this.ClientFor(user, AppUserRole.User);

        var post = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}",
            new
            {
                text = CommentText,
                anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "OLD", line = 5, startLine = 3, quote = "b" },
            });

        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        Assert.Equal("9003", (await ReadJsonAsync(post)).GetProperty("commentId").GetString());
        await this._writer.Received(1).PostFileThreadAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Any<ProviderWriteCredential>(),
            Arg.Is<PullRequestLineAnchor>(anchor =>
                anchor.Side == PullRequestDiffSide.Old && anchor.SidePath == "src/prices.ts" && anchor.StartLine == 3 && anchor.Line == 5),
            $"{CommentText}\n\n> ~~~\n> b\n> ~~~",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AViewerAndAnAdministratorWithoutAnElevation_AreRefusedALineComment()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var asViewer = this.ClientFor(viewer, AppUserRole.User);
        using var asAdministrator = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}";
        var request = new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4 } };

        var byViewer = await asViewer.PostAsJsonAsync(comments, request);
        var byAdministrator = await asAdministrator.PostAsJsonAsync(comments, request);

        Assert.Equal(HttpStatusCode.Forbidden, byViewer.StatusCode);
        Assert.Equal("comment_role", (await ReadJsonAsync(byViewer)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, byAdministrator.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(byAdministrator)).GetProperty("code").GetString());
        await this._writer.DidNotReceiveWithAnyArgs().PostFileThreadAsync(default!, default!, default!, default!, default);
    }

    private void ServeRenamedDiff() =>
        this._reader.ReadFileDiffAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(
            new PullRequestViewFileDiff("src/pricing.ts", "src/prices.ts", ChangeType.Rename, FileDiffAvailability.Available, RenamedDiff, null, 1, 1));
}
