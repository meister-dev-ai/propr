// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Json;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestView;

/// <summary>
///     Access to the merge endpoint of the PR view. The substitute action writer declares the bypass of branch policies,
///     so the tests reach the bypass path with the Forgejo pull request of the other tests; the Azure DevOps writer is the
///     writer with the bypass in production.
/// </summary>
public sealed partial class PullRequestViewContentAccessTests
{
    private const string MergePath = "pull-requests/view/merge";
    private const string MergeMessage = "Ship the discount codes.";
    private const string BypassReasonText = "The build agent is down, and the fix of the release has to ship today.";

    private IPullRequestPolicyBypassAudit? _bypassAudit;

    [Fact]
    public async Task AClientUserMerges_AndTheAnswerIs200WithMergedAndTheNote_WhileTheAuditEventHoldsNoMessage()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(new PullRequestMergeResult(false, "Forgejo merged the pull request but did not delete the branch feature (HTTP 403)."));
        var audits = new List<object>();
        this._accountAudit.PullRequestMerged(Arg.Do<PullRequestActionAudit>(audits.Add), Arg.Do<PullRequestMergeAudit>(audits.Add), Arg.Any<string>());
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}",
            new { headSha = FullHead, strategy = "merge", deleteSourceBranch = true, message = MergeMessage });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var result = await ReadJsonAsync(answer);
        Assert.Equal("merged", result.GetProperty("outcome").GetString());
        Assert.Equal("Forgejo merged the pull request but did not delete the branch feature (HTTP 403).", result.GetProperty("note").GetString());
        Assert.Equal(TokenId, result.GetProperty("access").GetProperty("token").GetProperty("credentialId").GetGuid());
        await this._actionWriter.Received(1).MergeAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Is<ProviderWriteCredential>(credential => credential.Token == "personal-token"),
            new PullRequestMergeWrite(FullHead, "merge", false, true, false, MergeMessage, false, null),
            Arg.Any<CancellationToken>());
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.DoesNotContain(MergeMessage, audit.ToString(), StringComparison.Ordinal));
        this._accountAudit.Received(1).PullRequestMerged(
            Arg.Is<PullRequestActionAudit>(audit => audit.UserId == user && audit.CredentialId == TokenId),
            new PullRequestMergeAudit(FullHead, "merge", false, true, false, false),
            "merged");
    }

    [Fact]
    public async Task AQueuedCompletion_Is202WithQueued()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default).ReturnsForAnyArgs(new PullRequestMergeResult(true));
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.Accepted, answer.StatusCode);
        Assert.Equal("queued", (await ReadJsonAsync(answer)).GetProperty("outcome").GetString());
        this._accountAudit.Received(1).PullRequestMerged(Arg.Any<PullRequestActionAudit>(), Arg.Any<PullRequestMergeAudit>(), "queued");
    }

    [Fact]
    public async Task AnInvalidRequest_Is400BeforeATokenIsLookedUp()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        using var http = this.ClientFor(user, AppUserRole.User);
        var merge = $"/clients/{scenario.ClientA}/{MergePath}?{Identity}";

        var withoutHead = await http.PostAsJsonAsync(merge, new { strategy = "merge" });
        var shortHead = await http.PostAsJsonAsync(merge, new { headSha = "5555555" });
        var unknownStrategy = await http.PostAsJsonAsync(merge, new { headSha = FullHead, strategy = "octopus" });
        var squash = await http.PostAsJsonAsync(merge, new { headSha = FullHead, squash = true });
        var tooLong = await http.PostAsJsonAsync(merge, new { headSha = FullHead, message = new string('a', 8001) });
        var bypassWithoutReason = await http.PostAsJsonAsync(merge, new { headSha = FullHead, bypassPolicies = true });
        var reasonTooLong = await http.PostAsJsonAsync(merge, new { headSha = FullHead, bypassPolicies = true, bypassReason = new string('a', 501) });

        foreach (var refused in new[] { withoutHead, shortHead, unknownStrategy, squash, tooLong, bypassWithoutReason, reasonTooLong })
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Contains("bypassReason", (await ReadJsonAsync(bypassWithoutReason)).GetProperty("error").GetString(), StringComparison.Ordinal);
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ABypassOfAClientUser_IsRefusedWithBypassRole_AndNothingIsWritten()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("bypass_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == IPullRequestPolicyBypassAudit.EventType);
        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Is<PullRequestActionAudit>(audit => audit.UserId == user), "merge", "bypass_role");
    }

    [Fact]
    public async Task ABypassOfAPlatformAdministratorWithAClientAdministratorMembershipUnderAnElevation_IsRefusedWithBypassRole()
    {
        var scenario = await this.ScenarioAsync();
        await this.GrantAsync(scenario.Administrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("bypass_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == IPullRequestPolicyBypassAudit.EventType);
    }

    [Fact]
    public async Task ABypassOfAClientAdministrator_WritesTheTenantAuditEntryWithTheReason_AndTheAuditEventHoldsNoReason()
    {
        var scenario = await this.ScenarioAsync();
        var administrator = await factory.SeedUserAsync($"client-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, administrator, TenantRole.TenantUser);
        await this.GrantAsync(administrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default).ReturnsForAnyArgs(PullRequestMergeResult.Merged);
        var audits = new List<object>();
        this._accountAudit.PullRequestMerged(Arg.Do<PullRequestActionAudit>(audits.Add), Arg.Do<PullRequestMergeAudit>(audits.Add), Arg.Any<string>());
        using var http = this.ClientFor(administrator, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var entry = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == IPullRequestPolicyBypassAudit.EventType);
        Assert.Equal(administrator, entry.ActorUserId);
        Assert.Contains("#42", entry.Summary, StringComparison.Ordinal);
        Assert.Contains("Client A", entry.Summary, StringComparison.Ordinal);
        Assert.Contains(BypassReasonText, entry.Detail, StringComparison.Ordinal);
        Assert.Contains(FullHead, entry.Detail, StringComparison.Ordinal);
        await this._actionWriter.Received(1).MergeAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Any<ProviderWriteCredential>(),
            Arg.Is<PullRequestMergeWrite>(merge => merge.BypassReason == BypassReasonText),
            Arg.Any<CancellationToken>());
        Assert.All(audits, audit => Assert.DoesNotContain(BypassReasonText, audit.ToString(), StringComparison.Ordinal));
        this._accountAudit.Received(1).PullRequestMerged(Arg.Any<PullRequestActionAudit>(), Arg.Is<PullRequestMergeAudit>(merge => merge.Bypass), "merged");
    }

    // A tenant administrator holds the role Client administrator in every client of the tenant, but a bypass needs a
    // membership of the user in the client with that role.
    [Fact]
    public async Task ABypassOfATenantAdministratorWithoutAMembershipOfTheClient_IsRefusedWithBypassRole()
    {
        var scenario = await this.ScenarioAsync();
        var tenantAdministrator = await factory.SeedUserAsync($"tenant-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, tenantAdministrator, TenantRole.TenantAdministrator);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(tenantAdministrator, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Equal("bypass_role", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
        Assert.DoesNotContain(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == IPullRequestPolicyBypassAudit.EventType);
    }

    [Fact]
    public async Task ABypassOfATenantAdministratorWithAClientAdministratorMembership_IsSent()
    {
        var scenario = await this.ScenarioAsync();
        var tenantAdministrator = await factory.SeedUserAsync($"tenant-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, tenantAdministrator, TenantRole.TenantAdministrator);
        await this.GrantAsync(tenantAdministrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default).ReturnsForAnyArgs(PullRequestMergeResult.Merged);
        using var http = this.ClientFor(tenantAdministrator, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var entry = Assert.Single(await factory.AuditEntriesAsync(scenario.Tenant), entry => entry.EventType == IPullRequestPolicyBypassAudit.EventType);
        Assert.Equal(tenantAdministrator, entry.ActorUserId);
        await this._actionWriter.Received(1).MergeAsync(
            Arg.Any<PullRequestViewTarget>(),
            Arg.Any<ProviderWriteCredential>(),
            Arg.Is<PullRequestMergeWrite>(merge => merge.BypassReason == BypassReasonText),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ABypassThatCannotBeRecorded_Is503WithAuditUnavailable_AndNothingIsWritten()
    {
        var scenario = await this.ScenarioAsync();
        var administrator = await factory.SeedUserAsync($"client-admin-{Guid.NewGuid():N}", AppUserRole.User);
        await factory.SeedMembershipAsync(scenario.Tenant, administrator, TenantRole.TenantUser);
        await this.GrantAsync(administrator, scenario.ClientA, ClientRole.ClientAdministrator);
        this.ShowHead(FullHead);
        this._bypassAudit = Substitute.For<IPullRequestPolicyBypassAudit>();
        this._bypassAudit.RecordAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("The audit history is not available."));
        using var http = this.ClientFor(administrator, AppUserRole.User);

        var answer = await http.PostAsJsonAsync(
            $"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, bypassPolicies = true, bypassReason = BypassReasonText });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Equal("audit_unavailable", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task AMergeUnderAnElevation_IsRecordedAsAWrite_AndTheReadinessOfTheAnswerAsARead()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default).ReturnsForAnyArgs(PullRequestMergeResult.Merged);
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        var write = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.Contains("requested the merge of a pull request in client Client A", write.Summary, StringComparison.Ordinal);
        Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    // The blockers of a refused merge come from a readiness read after the refusal, which is a content read of its own.
    [Fact]
    public async Task ABlockedMergeUnderAnElevation_RecordsItsBlockersAsAContentRead()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        this.BlockTheMerge();
        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin);
        await StartElevationAsync(http, scenario);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("merge_blocked", refused.GetProperty("code").GetString());
        Assert.Equal("0 of 1 required approvals", Assert.Single(refused.GetProperty("blockers").EnumerateArray()).GetProperty("name").GetString());
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        var read = Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
        Assert.Contains("the readiness of a pull request", read.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABlockedMergeWhoseElevationEndedDuringTheMerge_HoldsNoBlockers()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        this.BlockTheMerge();
        using (var starter = this.ClientFor(scenario.Administrator, AppUserRole.Admin))
        {
            await StartElevationAsync(starter, scenario);
        }

        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin, EndElevationAfterTheFirstCheck);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("merge_blocked", refused.GetProperty("code").GetString());
        Assert.False(refused.TryGetProperty("blockers", out var blockers) && blockers.ValueKind != System.Text.Json.JsonValueKind.Null);
        Assert.EndsWith("so the answer holds no blockers.", refused.GetProperty("error").GetString(), StringComparison.Ordinal);
        var entries = await factory.AuditEntriesAsync(scenario.Tenant);
        Assert.Single(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentWrite);
        Assert.DoesNotContain(entries, entry => entry.EventType == PlatformAdminElevationAuditEvents.ContentRead);
    }

    [Fact]
    public async Task ABlockedMergeWhoseReadCannotBeRecorded_HoldsNoBlockers()
    {
        var scenario = await this.ScenarioAsync();
        this.ShowHead(FullHead);
        this.BlockTheMerge();
        using (var starter = this.ClientFor(scenario.Administrator, AppUserRole.Admin))
        {
            await StartElevationAsync(starter, scenario);
        }

        using var http = this.ClientFor(scenario.Administrator, AppUserRole.Admin, FailEveryRecordAfterTheFirst);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("merge_blocked", refused.GetProperty("code").GetString());
        Assert.False(refused.TryGetProperty("blockers", out var blockers) && blockers.ValueKind != System.Text.Json.JsonValueKind.Null);
        Assert.Contains("could not record the read of the blockers", refused.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMergeWithAnOlderHead_Is409WithTheCurrentRevision()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = new string('6', 40) });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal("revision_changed", refused.GetProperty("code").GetString());
        Assert.Equal(FullHead, refused.GetProperty("revision").GetProperty("headSha").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task AStrategyThatTheRepositoryDoesNotAllow_Is409StrategyNotAllowed()
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead, strategy = "squash" });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        Assert.Equal("strategy_not_allowed", (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(CodeReviewState.Merged, false, "state_changed")]
    [InlineData(CodeReviewState.Draft, false, "state_changed")]
    [InlineData(CodeReviewState.Open, true, "completion_queued")]
    public async Task APullRequestThatTheReadinessShowsAsNotMergeable_Is409(CodeReviewState state, bool queued, string code)
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        this._readinessReader.ReadReadinessAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestReadiness(
                state,
                new PullRequestViewRevision(FullHead, "base"),
                "bob",
                [],
                PullRequestMergeability.Unknown,
                [],
                new PullRequestMergeOptions(
                    [new PullRequestMergeStrategy("merge", "Create merge commit")], "merge", null, new PullRequestBranchDeletion(true, false, false),
                    TakesMessage: true, TransitionWorkItems: false)) { CompletionQueued = queued });
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        Assert.Equal(code, (await ReadJsonAsync(answer)).GetProperty("code").GetString());
        await this._actionWriter.DidNotReceiveWithAnyArgs().MergeAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(PullRequestWriteFailure.MergeBlocked, 405, HttpStatusCode.Conflict, "merge_blocked")]
    [InlineData(PullRequestWriteFailure.MergeConflict, 409, HttpStatusCode.Conflict, "merge_conflict")]
    [InlineData(PullRequestWriteFailure.StrategyNotAllowed, 405, HttpStatusCode.Conflict, "strategy_not_allowed")]
    [InlineData(PullRequestWriteFailure.RevisionChanged, 409, HttpStatusCode.Conflict, "revision_changed")]
    [InlineData(PullRequestWriteFailure.StateChanged, 405, HttpStatusCode.Conflict, "state_changed")]
    [InlineData(PullRequestWriteFailure.TokenPermission, 405, HttpStatusCode.Forbidden, "token_permission")]
    [InlineData(PullRequestWriteFailure.Throttled, 429, HttpStatusCode.TooManyRequests, "throttled")]
    [InlineData(PullRequestWriteFailure.Rejected, 422, HttpStatusCode.BadGateway, "write_refused")]
    [InlineData(PullRequestWriteFailure.Unconfirmed, 500, HttpStatusCode.BadGateway, "write_unconfirmed")]
    [InlineData(PullRequestWriteFailure.Unavailable, null, HttpStatusCode.BadGateway, "provider_unavailable")]
    public async Task ARefusalOfTheProvider_AnswersWithItsCode(PullRequestWriteFailure failure, int? providerStatus, HttpStatusCode expected, string code)
    {
        var scenario = await this.ScenarioAsync();
        var user = await this.ClientUserAsync(scenario);
        this.ShowHead(FullHead);
        this._actionWriter.MergeAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(failure, "Forgejo refused the merge: Does not have enough approvals", TimeSpan.FromSeconds(30), providerStatus));
        using var http = this.ClientFor(user, AppUserRole.User);

        var answer = await http.PostAsJsonAsync($"/clients/{scenario.ClientA}/{MergePath}?{Identity}", new { headSha = FullHead });

        Assert.Equal(expected, answer.StatusCode);
        var refused = await ReadJsonAsync(answer);
        Assert.Equal(code, refused.GetProperty("code").GetString());
        if (failure == PullRequestWriteFailure.MergeBlocked)
        {
            Assert.Equal("Forgejo refused the merge: Does not have enough approvals", refused.GetProperty("error").GetString());
            Assert.Equal(405, refused.GetProperty("providerStatus").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Array, refused.GetProperty("blockers").ValueKind);
        }

        if (failure == PullRequestWriteFailure.Throttled)
        {
            Assert.Equal("30", answer.Headers.RetryAfter!.ToString());
        }

        this._accountAudit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "merge", code);
    }

    // The provider refuses the merge for a missing approval, which the readiness shows as a blocker.
    private void BlockTheMerge()
    {
        this._actionWriter.MergeAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(
            new PullRequestWriteException(
                PullRequestWriteFailure.MergeBlocked, "Forgejo refused the merge: Does not have enough approvals", providerStatus: 405));
        this._readinessReader.ReadReadinessAsync(default!, default).ReturnsForAnyArgs(
            new PullRequestReadiness(
                CodeReviewState.Open,
                new PullRequestViewRevision(FullHead, "base"),
                "bob",
                [],
                PullRequestMergeability.Blocked,
                [new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "0 of 1 required approvals")],
                new PullRequestMergeOptions(
                    [new PullRequestMergeStrategy("merge", "Create merge commit")], "merge", null, new PullRequestBranchDeletion(true, false, false),
                    TakesMessage: true, TransitionWorkItems: false)));
    }

    // Replaces the elevation service with one that records the first entry of a request, the write that the content filter
    // records before the merge, and fails every later record.
    private static void FailEveryRecordAfterTheFirst(IServiceCollection services)
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(IPlatformAdminElevationService));
        services.Remove(original);
        services.AddScoped(provider =>
        {
            var inner = (IPlatformAdminElevationService)(original.ImplementationFactory?.Invoke(provider)
                                                         ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
            var records = 0;
            var failing = Substitute.For<IPlatformAdminElevationService>();
            failing.ResolveAsync(default, default!, default).ReturnsForAnyArgs(call =>
                inner.ResolveAsync(call.ArgAt<Guid>(0), call.ArgAt<IReadOnlyCollection<Guid>>(1), call.ArgAt<CancellationToken>(2)));
            failing.RecordReadsAsync(default, default!, default).ReturnsForAnyArgs(call =>
                ++records == 1
                    ? inner.RecordReadsAsync(call.ArgAt<Guid>(0), call.ArgAt<IReadOnlyList<ContentRead>>(1), call.ArgAt<CancellationToken>(2))
                    : Task.FromException(new InvalidOperationException("The audit history is not available.")));
            return failing;
        });
    }
}
