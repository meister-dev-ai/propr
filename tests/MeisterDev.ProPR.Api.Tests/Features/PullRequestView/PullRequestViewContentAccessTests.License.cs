// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     The capability <c>pull-request-actions</c> gates the comments and the pull request actions of the PR view. A
///     substitute capability service answers every capability as available except <c>pull-request-actions</c>. Without
///     the capability, every write answers 409 with the premium payload before ProPR looks up a token or asks the
///     provider, and the access answers carry the typed code <c>unlicensed</c>. The reading endpoints, the reviewed marks
///     and the start of a review neither ask for the capability nor change their answers.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string UnlicensedMessage = "This installation's license does not cover pull request actions.";

    [Fact]
    public async Task WithoutTheCapability_EveryCommentWriteIs409WithThePremiumPayload_AndNoTokenIsLookedUp()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var licensing = Unlicensed();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, licensing));
        var comments = $"/clients/{scenario.ClientA}/pull-requests/view/comments";

        var answers = new[]
        {
            await http.PostAsJsonAsync($"{comments}?{Identity}", new { text = CommentText }),
            await http.PostAsJsonAsync(
                $"{comments}?{Identity}",
                new { text = CommentText, anchor = new { revisionKey = Revision, path = "src/pricing.ts", side = "new", line = 4 } }),
            await http.PostAsJsonAsync($"{comments}/replies?{Identity}", new { threadKey = "comment-1", text = "Done." }),
            await http.PutAsJsonAsync($"{comments}/status?{Identity}", new { threadKey = "comment-1", status = "fixed" }),
            await http.PutAsJsonAsync($"{comments}/own?{Identity}", new { threadKey = "comment-1", commentId = "1", text = "Changed." }),
            await http.DeleteAsync($"{comments}/own?{Identity}&threadKey=comment-1&commentId=1"),
        };

        foreach (var answer in answers)
        {
            await AssertUnlicensedAsync(answer);
        }

        Assert.DoesNotContain(this._writer.ReceivedCalls(), call => call.GetMethodInfo().Name.EndsWith("Async", StringComparison.Ordinal));
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
        await this._reader.DidNotReceiveWithAnyArgs().ReadConversationAsync(default!, default!, default);
    }

    [Fact]
    public async Task WithoutTheCapability_EveryActionIs409WithThePremiumPayload_AndNoProviderIsAsked()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var licensing = Unlicensed();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, licensing));
        var view = $"/clients/{scenario.ClientA}";

        var answers = new[]
        {
            await http.PutAsJsonAsync($"{view}/{Vote}?{Identity}", new { vote = "approve", headSha = FullHead }),
            await http.PostAsJsonAsync($"{view}/{MergePath}?{Identity}", new { headSha = FullHead }),
            await http.PostAsJsonAsync($"{view}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText }),
            await http.PostAsync($"{view}/{ClosePath}?{Identity}", null),
            await http.PostAsync($"{view}/{ReopenPath}?{Identity}", null),
            await http.PostAsync($"{view}/{ReadyPath}?{Identity}", null),
            await http.PostAsync($"{view}/{DraftPath}?{Identity}", null),
        };

        foreach (var answer in answers)
        {
            await AssertUnlicensedAsync(answer);
        }

        Assert.DoesNotContain(this._actionWriter.ReceivedCalls(), call => call.GetMethodInfo().Name.EndsWith("Async", StringComparison.Ordinal));
        Assert.DoesNotContain(this._readinessReader.ReceivedCalls(), call => call.GetMethodInfo().Name.EndsWith("Async", StringComparison.Ordinal));
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    // The access answers stay readable without the capability, so the PR view can explain why it offers no composer and
    // no action. The action access keeps the readiness, which the header of the PR view shows to every reader.
    [Fact]
    public async Task WithoutTheCapability_TheAccessAnswersCarryUnlicensed_AndTheActionAccessKeepsTheReadiness()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var licensing = Unlicensed();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, licensing));

        var comment = await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}");
        var action = await http.GetAsync($"/clients/{scenario.ClientA}/{ActionAccess}?{Identity}");

        Assert.Equal(HttpStatusCode.OK, comment.StatusCode);
        var commentAccess = await ReadJsonAsync(comment);
        Assert.False(commentAccess.GetProperty("canComment").GetBoolean());
        Assert.Equal("unlicensed", commentAccess.GetProperty("code").GetString());
        Assert.Equal(UnlicensedMessage, commentAccess.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.OK, action.StatusCode);
        var actionAccess = await ReadJsonAsync(action);
        Assert.Equal("unlicensed", actionAccess.GetProperty("code").GetString());
        Assert.Equal(UnlicensedMessage, actionAccess.GetProperty("message").GetString());
        Assert.NotEmpty(actionAccess.GetProperty("votes").EnumerateArray());
        Assert.NotEmpty(actionAccess.GetProperty("actions").EnumerateArray());
        Assert.All(
            actionAccess.GetProperty("votes").EnumerateArray()
                .Concat(actionAccess.GetProperty("actions").EnumerateArray())
                .Append(actionAccess.GetProperty("bypass")), offer =>
            {
                Assert.False(offer.GetProperty("available").GetBoolean());
                Assert.Equal("unlicensed", offer.GetProperty("code").GetString());
            });
        var readiness = actionAccess.GetProperty("readiness");
        Assert.Equal("open", readiness.GetProperty("state").GetString());
        Assert.Equal("mergeable", readiness.GetProperty("mergeability").GetString());
    }

    // The same requests that the capability refuses succeed once the capability service answers it as available.
    [Fact]
    public async Task WithTheCapability_TheSameWritesReachTheProvider()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowState(CodeReviewState.Open);
        var licensing = Licensed();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, licensing));

        var access = await ReadJsonAsync(await http.GetAsync($"/clients/{scenario.ClientA}/pull-requests/view/comment-access?{Identity}"));
        var post = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/pull-requests/view/comments?{Identity}", new { text = CommentText });
        var close = await http.PostAsync($"/clients/{scenario.ClientA}/{ClosePath}?{Identity}", null);

        Assert.True(access.GetProperty("canComment").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        await this._writer.ReceivedWithAnyArgs(1).PostGeneralAsync(default!, default!, default!, default);
        await this._actionWriter.ReceivedWithAnyArgs(1).CloseAsync(default!, default!, default);
        await licensing.Received().GetCapabilityAsync(PremiumCapabilityKey.PullRequestActions, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutTheCapability_TheReadingEndpointsAndTheReviewedMarksAnswerAsBefore_AndDoNotAskForIt()
    {
        this.StubCommits();
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var licensing = Unlicensed();
        using var http = this.ClientFor(user, AppUserRole.User, services => UseLicensing(services, licensing));
        var view = $"/clients/{scenario.ClientA}/pull-requests/view";

        var reads = new[]
        {
            await http.GetAsync($"{view}?{Identity}"),
            await http.GetAsync($"{view}/state?{Identity}"),
            await http.GetAsync($"{view}/threads?{Identity}"),
            await http.GetAsync($"{view}/files?{Identity}"),
            await http.GetAsync($"{view}/file-diff?{Identity}&revision={Revision}&path=src/pricing.ts"),
            await http.GetAsync($"{view}/revisions?{Identity}"),
            await http.GetAsync($"{view}/commits?{Identity}"),
            await http.GetAsync($"{view}/review-marks?{Identity}"),
            await http.PostAsync($"{view}/refresh?{Identity}", null),
        };
        var marked = await http.PutAsJsonAsync(
            $"{view}/review-marks?{Identity}", new { headSha = Listed, files = new[] { new { path = "src/pricing.ts", reviewed = true } } });

        foreach (var read in reads)
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        await licensing.DidNotReceive().GetCapabilityAsync(PremiumCapabilityKey.PullRequestActions, Arg.Any<CancellationToken>());
        await licensing.DidNotReceive().IsEnabledAsync(PremiumCapabilityKey.PullRequestActions, Arg.Any<CancellationToken>());
    }

    // The start of a review by coordinates runs through the coverage of the client to the provider without asking for
    // the capability. The provider substitute reports no pull request, so the start answers 404 from the provider.
    [Fact]
    public async Task WithoutTheCapability_AReviewStartReachesTheProvider_AndDoesNotAskForIt()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        var licensing = Unlicensed();
        var queries = Substitute.For<ICodeReviewQueryService>();
        queries.GetReviewAsync(default, default!, default).ReturnsForAnyArgs((ReviewDiscoveryItemDto?)null);
        using var http = this.ClientFor(
            user, AppUserRole.User, services =>
            {
                UseLicensing(services, licensing);
                services.RemoveAll<SubmitReviewByCoordinatesHandler>();
                services.AddScoped(provider => this.CreateReviewStart(provider, queries));
            });

        var start = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/reviewing/jobs/by-coordinates",
            new { providerScopePath = Host, providerProjectKey = "acme", repositoryId = "acme/shop", pullRequestId = 42 });

        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
        Assert.Equal("pullRequestNotFound", (await ReadJsonAsync(start)).GetProperty("outcome").GetString());
        await queries.ReceivedWithAnyArgs(1).GetReviewAsync(default, default!, default);
        await licensing.DidNotReceive().GetCapabilityAsync(PremiumCapabilityKey.PullRequestActions, Arg.Any<CancellationToken>());
        await licensing.DidNotReceive().IsEnabledAsync(PremiumCapabilityKey.PullRequestActions, Arg.Any<CancellationToken>());
    }

    private static async Task AssertUnlicensedAsync(HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var body = await ReadJsonAsync(answer);
        Assert.Equal("premium_feature_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(PremiumCapabilityKey.PullRequestActions, body.GetProperty("feature").GetString());
        Assert.Equal(UnlicensedMessage, body.GetProperty("message").GetString());
    }

    private static ILicensingCapabilityService Unlicensed() => Licensing(pullRequestActions: false);

    private static ILicensingCapabilityService Licensed() => Licensing(pullRequestActions: true);

    // Every other capability stays available, so multi-tenancy projects the tenant roles as the factory does.
    private static ILicensingCapabilityService Licensing(bool pullRequestActions)
    {
        static bool IsAvailable(string key, bool pullRequestActions) =>
            pullRequestActions || !string.Equals(key, PremiumCapabilityKey.PullRequestActions, StringComparison.Ordinal);

        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<bool>(IsAvailable(call.ArgAt<string>(0), pullRequestActions)));
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var key = call.ArgAt<string>(0);
            var available = IsAvailable(key, pullRequestActions);
            return new CapabilitySnapshot(
                key, key, true, PremiumCapabilityOverrideState.Default, available, available ? null : UnlicensedMessage,
                available ? null : PremiumCapabilityUnavailableReason.NotInLicense);
        });
        return licensing;
    }

    private static void UseLicensing(IServiceCollection services, ILicensingCapabilityService licensing)
    {
        services.RemoveAll<ILicensingCapabilityService>();
        services.AddSingleton(licensing);
    }

    // The coverage of the start reads the same index, connection and scope as the PR view, so the client covers the
    // pull request through its enabled scope.
    private SubmitReviewByCoordinatesHandler CreateReviewStart(IServiceProvider provider, ICodeReviewQueryService queries)
    {
        var registry = Substitute.For<IScmProviderRegistry>();
        registry.GetCodeReviewQueryService(ScmProvider.Forgejo).Returns(queries);
        var crawl = Substitute.For<ICrawlConfigurationRepository>();
        crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var webhooks = Substitute.For<IWebhookConfigurationRepository>();
        webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        var scopes = Substitute.For<IClientScmScopeRepository>();
        scopes.GetByConnectionIdAsync(default, default, default).ReturnsForAnyArgs(call =>
        [
            new ClientScmScopeDto(
                ScopeId, call.ArgAt<Guid>(0), ConnectionId, "organization", "acme", "acme", "Acme", "verified", true, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        return new SubmitReviewByCoordinatesHandler(
            crawl,
            webhooks,
            registry,
            Substitute.For<IPullRequestSynchronizationService>(),
            NullLogger<SubmitReviewByCoordinatesHandler>.Instance,
            provider.GetRequiredService<IPullRequestIndexStore>(),
            provider.GetRequiredService<IClientScmConnectionRepository>(),
            scopeRepository: scopes);
    }
}
