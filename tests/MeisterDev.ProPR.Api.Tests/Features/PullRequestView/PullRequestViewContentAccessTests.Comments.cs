// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the comment endpoints of the PR view: the comment access, general comments, replies and statuses. The
///     comment service runs with a substitute token store, which holds one Forgejo token for every user, and a substitute
///     writer.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string CommentText = "Please rename the variable.";

    private static readonly Guid TokenId = Guid.Parse("70707070-0000-4000-8000-0000000000e1");

    private readonly IPersonalScmCredentialStore _tokens = CreateTokens();
    private readonly ISecretProtectionCodec _protection = Substitute.For<ISecretProtectionCodec>();
    private readonly IUserAccountAuditLog _accountAudit = Substitute.For<IUserAccountAuditLog>();
    private readonly IPullRequestCommentWriter _writer = CreateWriter();

    [Fact]
    public async Task AViewerReadsTheCommentAccess_AndIsRefusedEveryWriteWithCommentRole()
    {
        var scenario = await this.ScenarioAsync();
        var viewer = await factory.SeedUserAsync($"viewer-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, viewer, TenantRole.TenantUser);
        await this.GrantAsync(viewer, scenario.ClientA, ClientRole.ClientViewer);
        using var http = this.ClientFor(viewer, AppUserRole.User);
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments";

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var post = await http.PostAsJsonAsync($"{comments}?{Identity}", new { text = CommentText });
        var reply = await http.PostAsJsonAsync($"{comments}/replies?{Identity}", new { threadKey = "comment-1", text = CommentText });
        var status = await http.PutAsJsonAsync($"{comments}/status?{Identity}", new { threadKey = "comment-1", status = "fixed" });

        Assert.False(access.GetProperty("canComment").GetBoolean());
        Assert.Equal("comment_role", access.GetProperty("code").GetString());
        Assert.Equal("forgejo", access.GetProperty("provider").GetString());
        foreach (var refused in new[] { post, reply, status })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("comment_role", (await ReadJsonAsync(refused)).GetProperty("code").GetString());
        }

        Assert.Empty(this._writer.ReceivedCalls().Where(call => call.GetMethodInfo().Name.EndsWith("Async", StringComparison.Ordinal)));
        this._accountAudit.Received(3).PullRequestCommentRefused(Arg.Any<PullRequestCommentAudit>(), Arg.Any<string>(), "comment_role");
    }

    [Fact]
    public async Task AClientUserPostsAndReplies_WithTheTokenThatTheCommentAccessNames()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments";

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var post = await http.PostAsJsonAsync($"{comments}?{Identity}", new { text = CommentText });
        var reply = await http.PostAsJsonAsync($"{comments}/replies?{Identity}", new { threadKey = "comment-1", text = "Done." });

        Assert.True(access.GetProperty("canComment").GetBoolean());
        Assert.Equal(TokenId, access.GetProperty("token").GetProperty("credentialId").GetGuid());
        Assert.Equal("alice", access.GetProperty("token").GetProperty("accountLogin").GetString());
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var written = await ReadJsonAsync(post);
        Assert.Equal("9001", written.GetProperty("commentId").GetString());
        Assert.Equal("comment-9001", written.GetProperty("threadKey").GetString());
        Assert.Equal("live", written.GetProperty("state").GetProperty("source").GetString());
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        await this._writer.Received(1).PostGeneralAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"), CommentText,
            Arg.Any<CancellationToken>());
        await this._writer.Received(1).ReplyAsync(
            Arg.Any<PullRequestViewTarget>(), Arg.Any<ProviderWriteCredential>(), Arg.Is<PullRequestViewThread>(thread => thread.ThreadId == "comment-1"),
            "Done.", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheAuditEventsOfAWriteHoldNeitherTheTextNorTheToken()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var audits = new List<PullRequestCommentAudit>();
        this._accountAudit.PullRequestCommentPosted(Arg.Do<PullRequestCommentAudit>(audits.Add));
        using var http = this.ClientFor(user, AppUserRole.User);

        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", new { text = CommentText });

        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var audit = Assert.Single(audits);
        Assert.Equal(user, audit.UserId);
        Assert.Equal(scenario.ClientA, audit.ClientId);
        Assert.Equal(TokenId, audit.CredentialId);
        Assert.Equal("9001", audit.CommentId);
        Assert.DoesNotContain(CommentText, audit.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("personal-token", audit.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownStatusOrAnEmptyText_Is400BeforeATokenIsLookedUp()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments";

        var status = await http.PutAsJsonAsync($"{comments}/status?{Identity}", new { threadKey = "comment-1", status = "done" });
        var empty = await http.PostAsJsonAsync($"{comments}?{Identity}", new { text = "  " });
        var tooLong = await http.PostAsJsonAsync($"{comments}?{Identity}", new { text = new string('a', 8001) });
        var withoutThread = await http.PostAsJsonAsync($"{comments}/replies?{Identity}", new { text = "Done." });

        foreach (var refused in new[] { status, empty, tooLong, withoutThread })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Contains("wontFix", (await ReadJsonAsync(status)).GetProperty("error").GetString(), StringComparison.Ordinal);
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Fact]
    public async Task ALimitOfTheProvider_Is429WithRetryAfter()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this._writer.PostGeneralAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(PullRequestWriteFailure.Throttled, "limited", TimeSpan.FromSeconds(40), 429));
        using var http = this.ClientFor(user, AppUserRole.User);

        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", new { text = CommentText });

        Assert.Equal(HttpStatusCode.TooManyRequests, post.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(40), post.Headers.RetryAfter?.Delta);
        var body = await ReadJsonAsync(post);
        Assert.Equal("throttled", body.GetProperty("code").GetString());
        Assert.Equal(40, body.GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public async Task APlatformAdministratorWithoutAnElevation_GetsElevationRequiredAndWritesNothing()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", new { text = CommentText });

        Assert.False(access.GetProperty("canComment").GetBoolean());
        Assert.Equal("elevation_required", access.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Equal("elevation_required", (await ReadJsonAsync(post)).GetProperty("code").GetString());
        await this._writer.DidNotReceiveWithAnyArgs().PostGeneralAsync(default!, default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
    }

    [Fact]
    public async Task APlatformAdministratorWritesUnderAnElevation_AndTheTenantRecordsTheRequest()
    {
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-16 answer a question on a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", new { text = CommentText });

        Assert.True(access.GetProperty("canComment").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var write = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested a new comment on a pull request in client Client A", write.Summary, StringComparison.Ordinal);
        Assert.Contains("Target: pull request 42 of repository acme/shop on Forgejo https://git.example.com", write.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(CommentText, write.Summary + write.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("personal-token", write.Summary + write.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostWithUserInformation_Is400_AndStaysOutOfTheTenantAuditHistory()
    {
        const string WithCredentials = "provider=forgejo&host=https://alice:secret-password@git.example.com&repository=acme/shop&number=42";
        var scenario = await this.ScenarioAsync();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        var start = await http.PostAsJsonAsync(
            "/admin/elevations",
            new { tenantId = scenario.Tenant, clientId = scenario.ClientA, reason = "TICKET-17 answer a question on a pull request", durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);

        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{WithCredentials}", new { text = CommentText });
        var threads = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/threads?{WithCredentials}");

        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, threads.StatusCode);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        Assert.DoesNotContain(entries, entry => (entry.Summary + entry.Detail).Contains("secret-password", StringComparison.Ordinal));
    }

    private static IPersonalScmCredentialStore CreateTokens()
    {
        var token = new PersonalScmCredentialDto(
            TokenId, ScmProvider.Forgejo, Host, "acme", "Forgejo work", "alice", PersonalScmRepositorySelection.All, [], DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var tokens = Substitute.For<IPersonalScmCredentialStore>();
        tokens.ListTargetsAsync(default, default).ReturnsForAnyArgs(new PersonalScmCredentialOptions(true, []));
        tokens.ListAsync(default, default).ReturnsForAnyArgs([token]);
        tokens.GetAsync(default, default, default).ReturnsForAnyArgs(call => new StoredPersonalScmCredential(call.ArgAt<Guid>(0), token, "protected"));
        return tokens;
    }

    private static IPullRequestCommentWriter CreateWriter()
    {
        var writer = Substitute.For<IPullRequestCommentWriter>();
        writer.Provider.Returns(ScmProvider.Forgejo);
        writer.Capabilities.Returns(
            new PullRequestCommentCapabilities([], "Forgejo has no API to resolve a conversation.")
            {
                EditableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
                DeletableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
            });
        writer.PostGeneralAsync(default!, default!, default!, default).ReturnsForAnyArgs(new PullRequestCommentWritten("9001", "comment-9001"));
        writer.ReplyAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(new PullRequestCommentWritten("9002", "comment-9002"));
        return writer;
    }

    private PullRequestCommentService CreateCommentService(IServiceProvider provider)
    {
        this._protection.Unprotect(default!, default!).ReturnsForAnyArgs("personal-token");
        var content = provider.GetRequiredService<PullRequestViewContentService>();
        return new PullRequestCommentService(
            content,
            this.CreateWriteAccess(provider),
            [this._writer],
            this._accountAudit,
            NullLogger<PullRequestCommentService>.Instance);
    }

    private async Task<Guid> ClientUserAsync(Scenario scenario)
    {
        var user = await factory.SeedUserAsync($"user-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, user, TenantRole.TenantUser);
        await this.GrantAsync(user, scenario.ClientA, ClientRole.ClientUser);
        return user;
    }
}
