// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     A merge runs the checks of the write access on a readiness of at most ten seconds, refuses a pull request that is not
///     open and options outside the merge options of the repository, compares the head commit that the user saw with the head
///     of the provider, records a bypass in the audit history of the tenant before the write, and writes the merged state
///     into the pull request list of the client.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string BypassReason = "The build agent is down, and the fix of the release has to ship today.";

    private readonly IPullRequestPolicyBypassAudit _bypassAudit = Substitute.For<IPullRequestPolicyBypassAudit>();

    [Fact]
    public async Task MergesWithTheTokenOfTheActionAccess_WithTheDefaultsOfTheRepository_AndWritesTheMergedStateIntoTheList()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.OnMerge = () => this._readiness.State = CodeReviewState.Merged;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(PullRequestActionOutcome.Merged, outcome.Outcome);
        Assert.Equal(new PullRequestMergeWrite(ReadinessHead, "merge", false, false, false, null, false, null), Assert.Single(this._actionWriter.Merges));
        Assert.Equal($"token-{AllRepositoriesToken}", Assert.Single(this._actionWriter.Tokens));
        Assert.NotNull(outcome.State);
        Assert.Equal(CodeReviewState.Merged, outcome.Access!.Readiness!.State);
        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, CodeReviewState.Merged, null, this._clock.GetUtcNow(), Arg.Any<CancellationToken>());
        this._audit.Received(1).PullRequestMerged(
            Arg.Is<PullRequestActionAudit>(audit => audit.CredentialId == AllRepositoriesToken && audit.Number == 42),
            new PullRequestMergeAudit(ReadinessHead, "merge", false, false, false, false),
            PullRequestActionOutcome.Merged);
        await this._bypassAudit.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
    }

    [Fact]
    public async Task AQueuedCompletion_AnswersQueued_AndLeavesTheStateOfTheList()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.MergeResult = new PullRequestMergeResult(true);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionOutcome.Queued, outcome!.Outcome);
        await this._index.DidNotReceiveWithAnyArgs().UpdateStateAfterActionAsync(default, default, default, default, default, default);
        this._audit.Received(1).PullRequestMerged(Arg.Any<PullRequestActionAudit>(), Arg.Any<PullRequestMergeAudit>(), PullRequestActionOutcome.Queued);
    }

    [Fact]
    public async Task ANoteOfTheWriter_ReachesTheAnswer()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.MergeResult = new PullRequestMergeResult(
            false, "Forgejo merged the pull request but did not delete the branch feature/x (HTTP 403).");
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge() with { DeleteSourceBranch = true }, default);

        Assert.Equal(PullRequestActionOutcome.Merged, outcome!.Outcome);
        Assert.Equal("Forgejo merged the pull request but did not delete the branch feature/x (HTTP 403).", outcome.Note);
        Assert.True(Assert.Single(this._actionWriter.Merges).DeleteSourceBranch);
    }

    [Fact]
    public async Task RefusesAStrategyOutsideTheMergeOptions_WithoutAWrite()
    {
        this._reader.Head = ReadinessHead;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge() with { Strategy = "squash" }, default);

        Assert.Equal(PullRequestActionRefusals.StrategyNotAllowed, outcome!.Refusal);
        Assert.Equal("The repository does not allow the merge strategy squash. It allows merge.", outcome.Message);
        Assert.Empty(this._actionWriter.Merges);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "merge", PullRequestActionRefusals.StrategyNotAllowed);
    }

    [Fact]
    public async Task RefusesAMergeAfterAPush_WithTheCurrentRevision_AndWritesNothing()
    {
        this._reader.Head = PushedHead;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionRefusals.RevisionChanged, outcome!.Refusal);
        Assert.Equal(PushedHead, outcome.Revision!.HeadSha);
        Assert.Empty(this._actionWriter.Merges);
        this._audit.DidNotReceiveWithAnyArgs().PullRequestMerged(default!, default!, default!);
    }

    [Theory]
    [InlineData(CodeReviewState.Merged)]
    [InlineData(CodeReviewState.Closed)]
    [InlineData(CodeReviewState.Draft)]
    public async Task RefusesAPullRequestThatIsNotOpen_WithItsState(CodeReviewState state)
    {
        this._reader.Head = ReadinessHead;
        this._readiness.State = state;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(state, outcome.PullRequestState);
        Assert.Empty(this._actionWriter.Merges);
    }

    [Fact]
    public async Task RefusesAMerge_WhileACompletionIsQueued()
    {
        this._reader.Head = ReadinessHead;
        this._readiness.CompletionQueued = true;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionRefusals.CompletionQueued, outcome!.Refusal);
        Assert.Empty(this._actionWriter.Merges);
    }

    [Fact]
    public async Task RefusesABypassToACallerWhoMayNotBypass_BeforeAnythingIsRead()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge() with { BypassReason = BypassReason }, default);

        Assert.Equal(PullRequestActionRefusals.BypassRole, outcome!.Refusal);
        Assert.Equal("Bypassing branch policies needs your membership in Alpha with the role Client administrator.", outcome.Message);
        Assert.Equal(0, this._readiness.Reads);
        Assert.Empty(this._actionWriter.Merges);
        await this._bypassAudit.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "merge", PullRequestActionRefusals.BypassRole);
    }

    [Fact]
    public async Task AClientViewerAskingForABypass_GetsTheRoleRefusalOfTheActions()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(
            new PullRequestCommentCaller(WriterId, false), false, ClientId, Identity, Merge() with { BypassReason = BypassReason }, default);

        Assert.Equal(PullRequestActionRefusals.ActionRole, outcome!.Refusal);
        Assert.Empty(this._actionWriter.Merges);
    }

    [Fact]
    public async Task RecordsABypassInTheAuditHistoryOfTheTenant_BeforeTheMerge()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Capabilities = this._actionWriter.Capabilities with { BypassesPolicies = true };
        var recordedBeforeWrite = false;
        this._bypassAudit.RecordAsync(Arg.Any<PullRequestPolicyBypass>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recordedBeforeWrite = this._actionWriter.Merges.Count == 0;
                return Task.CompletedTask;
            });
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, true, ClientId, Identity, Merge() with { BypassReason = BypassReason }, default);

        Assert.Equal(PullRequestActionOutcome.Merged, outcome!.Outcome);
        Assert.True(recordedBeforeWrite);
        await this._bypassAudit.Received(1).RecordAsync(
            Arg.Is<PullRequestPolicyBypass>(bypass =>
                bypass.UserId == WriterId && bypass.ClientId == ClientId && bypass.Number == 42 && bypass.HeadSha == ReadinessHead &&
                bypass.Reason == BypassReason),
            Arg.Any<CancellationToken>());
        Assert.Equal(BypassReason, Assert.Single(this._actionWriter.Merges).BypassReason);
        this._audit.Received(1).PullRequestMerged(
            Arg.Any<PullRequestActionAudit>(), Arg.Is<PullRequestMergeAudit>(merge => merge.Bypass), PullRequestActionOutcome.Merged);
    }

    [Fact]
    public async Task SendsNoMerge_WhenTheBypassCannotBeRecorded()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Capabilities = this._actionWriter.Capabilities with { BypassesPolicies = true };
        this._bypassAudit.RecordAsync(Arg.Any<PullRequestPolicyBypass>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, true, ClientId, Identity, Merge() with { BypassReason = BypassReason }, default);

        Assert.Equal(PullRequestActionRefusals.AuditUnavailable, outcome!.Refusal);
        Assert.Empty(this._actionWriter.Merges);
    }

    [Fact]
    public async Task RefusesABypassOnAProviderWithoutOne_AfterTheRoleChecks()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, true, ClientId, Identity, Merge() with { BypassReason = BypassReason }, default);

        Assert.Equal(PullRequestActionRefusals.ActionUnsupported, outcome!.Refusal);
        Assert.Equal("ProPR offers no bypass of branch policies on Forgejo. Merge the pull request without a bypass.", outcome.Message);
        Assert.Empty(this._actionWriter.Merges);
        await this._bypassAudit.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
    }

    // The readiness before the merge shows no blocker; a rule that the provider applies at the merge appears only in the
    // readiness that ProPR reads after the refusal, and that readiness reaches the answer.
    [Fact]
    public async Task AMergeThatTheProviderBlocks_CarriesTheBlockersOfANewReadinessRead()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.MergeBlocked, "Forgejo refused the merge: Does not have enough approvals", providerStatus: 405);
        this._actionWriter.BeforeOutcome = () =>
        {
            this._readiness.Blockers = [new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "0 of 1 required approvals")];
            this._readiness.Mergeability = PullRequestMergeability.Blocked;
        };
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionRefusals.MergeBlocked, outcome!.Refusal);
        Assert.Equal("Forgejo refused the merge: Does not have enough approvals", outcome.Message);
        Assert.Equal(405, outcome.ProviderStatus);
        Assert.Equal("0 of 1 required approvals", Assert.Single(outcome.Blockers!).Name);
        Assert.Equal(2, this._readiness.Reads);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "merge", PullRequestActionRefusals.MergeBlocked);
    }

    // The provider merged the pull request before the caller left, so the record and the merged state in the list do not
    // depend on the request.
    [Fact]
    public async Task AConfirmedMerge_IsRecordedAndListed_WhenTheRequestIsCancelledAfterTheMerge()
    {
        using var cancellation = new CancellationTokenSource();
        this._reader.Head = ReadinessHead;
        this._actionWriter.OnMerge = cancellation.Cancel;
        this._index.UpdateStateAfterActionAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(call => call.ArgAt<CancellationToken>(5).IsCancellationRequested
                ? Task.FromCanceled(call.ArgAt<CancellationToken>(5))
                : Task.CompletedTask);
        var service = this.ActionService(Token(AllRepositoriesToken));

        try
        {
            await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // The reads after the merge follow the cancellation of the request.
        }

        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, CodeReviewState.Merged, null, this._clock.GetUtcNow(), Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        this._audit.Received(1).PullRequestMerged(Arg.Any<PullRequestActionAudit>(), Arg.Any<PullRequestMergeAudit>(), PullRequestActionOutcome.Merged);
    }

    [Fact]
    public async Task AFailedUpdateOfTheList_KeepsTheMergeASuccess_AndItsRecord()
    {
        this._reader.Head = ReadinessHead;
        this._index.UpdateStateAfterActionAsync(default, default, default, default, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("The database is gone."));
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionOutcome.Merged, outcome!.Outcome);
        this._audit.Received(1).PullRequestMerged(Arg.Any<PullRequestActionAudit>(), Arg.Any<PullRequestMergeAudit>(), PullRequestActionOutcome.Merged);
    }

    [Fact]
    public async Task AMergeThatTheProviderBlocks_BecomesAConflict_WhenTheNewReadinessShowsConflicts()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.MergeBlocked, "GitHub refused the merge: Pull Request is not mergeable", providerStatus: 405);
        var service = this.ActionService(Token(AllRepositoriesToken));
        this._readiness.Mergeability = PullRequestMergeability.Conflicts;

        var outcome = await service.MergeAsync(Writer, false, ClientId, Identity, Merge(), default);

        Assert.Equal(PullRequestActionRefusals.MergeConflict, outcome!.Refusal);
    }

    [Theory]
    [InlineData(ScmProvider.Forgejo, null, null, null, null, false, null, "headSha")]
    [InlineData(ScmProvider.Forgejo, "2222222", null, null, null, false, null, "headSha")]
    [InlineData(ScmProvider.Forgejo, ReadinessHead, "octopus", null, null, false, null, "Unknown merge strategy")]
    [InlineData(ScmProvider.AzureDevOps, ReadinessHead, "merge", null, null, false, null, "Unknown merge strategy")]
    [InlineData(ScmProvider.GitHub, ReadinessHead, null, true, null, false, null, "squash")]
    [InlineData(ScmProvider.Forgejo, ReadinessHead, null, null, true, false, null, "work items")]
    [InlineData(ScmProvider.AzureDevOps, ReadinessHead, null, null, null, true, null, "reason of 1 to 500")]
    [InlineData(ScmProvider.AzureDevOps, ReadinessHead, null, null, null, true, "   ", "reason of 1 to 500")]
    [InlineData(ScmProvider.AzureDevOps, ReadinessHead, null, null, null, false, BypassReason, "bypassPolicies")]
    public void ValidateMerge_RefusesARequestThatTheProviderWouldNotTake(
        ScmProvider provider,
        string? head,
        string? strategy,
        bool? squash,
        bool? transition,
        bool bypass,
        string? reason,
        string expected)
    {
        var (request, error) = PullRequestActionService.ValidateMerge(provider, head, strategy, squash, null, null, transition, bypass, reason);

        Assert.Null(request);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMerge_LimitsTheMessageAndTheReason()
    {
        var (_, message) = PullRequestActionService.ValidateMerge(
            ScmProvider.Forgejo, ReadinessHead, null, null, null, new string('a', 8001), null, false, null);
        var (_, reason) = PullRequestActionService.ValidateMerge(
            ScmProvider.AzureDevOps, ReadinessHead, null, null, null, null, null, true, new string('a', 501));

        Assert.Contains("8000", message, StringComparison.Ordinal);
        Assert.Contains("1 to 500", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMerge_TakesTheStrategyNameOfTheProviderWithoutCase_AndABypassOnAzureDevOps()
    {
        var (merge, error) = PullRequestActionService.ValidateMerge(
            ScmProvider.AzureDevOps, ReadinessHead.ToUpperInvariant(), "REBASEMERGE", null, true, " Release notes ", true, true, $" {BypassReason} ");

        Assert.Null(error);
        Assert.Equal(new PullRequestMergeRequest(ReadinessHead.ToUpperInvariant(), "rebaseMerge", null, true, "Release notes", true, BypassReason), merge);
        Assert.True(merge!.BypassPolicies);
    }

    [Fact]
    public void Resolve_TakesTheDefaultsOfTheRepository()
    {
        var readiness = Readiness(
            new PullRequestMergeOptions(
                [new PullRequestMergeStrategy("merge", "Merge"), new PullRequestMergeStrategy("squash", "Squash")],
                "squash",
                null,
                new PullRequestBranchDeletion(true, true, false),
                TakesMessage: true,
                TransitionWorkItems: false));

        var (write, refusal) = PullRequestMergeCatalog.Resolve(ScmProvider.Forgejo, readiness, Merge());

        Assert.Null(refusal);
        Assert.Equal(new PullRequestMergeWrite(ReadinessHead, "squash", false, true, false, null, false, null), write);
    }

    [Theory]
    [InlineData(PullRequestSquashMode.Never, false, true, "never squashes")]
    [InlineData(PullRequestSquashMode.Always, true, false, "always squashes")]
    public void Resolve_RefusesASquashSettingThatTheProjectForbids(PullRequestSquashMode mode, bool projectDefault, bool requested, string expected)
    {
        var readiness = Readiness(
            new PullRequestMergeOptions(
                [new PullRequestMergeStrategy("merge", "Merge commit")],
                "merge",
                new PullRequestSquashOption(mode, projectDefault),
                new PullRequestBranchDeletion(true, false, false),
                TakesMessage: true,
                TransitionWorkItems: false));

        var (write, refusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitLab, readiness, Merge() with { Squash = requested });
        var (byDefault, noRefusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitLab, readiness, Merge());

        Assert.Null(write);
        Assert.Contains(expected, refusal, StringComparison.Ordinal);
        Assert.Null(noRefusal);
        Assert.Equal(projectDefault, byDefault!.Squash);
    }

    [Fact]
    public void Resolve_RefusesToDeleteTheBranchOfAFork_AndToKeepABranchThatTheRepositoryDeletes()
    {
        var fork = Readiness(Options(new PullRequestBranchDeletion(false, false, false)));
        var deleting = Readiness(Options(new PullRequestBranchDeletion(true, true, true)));

        var (_, forkRefusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, fork, Merge() with { DeleteSourceBranch = true });
        var (_, keepRefusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, deleting, Merge() with { DeleteSourceBranch = false });
        var (write, _) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, deleting, Merge());

        Assert.Contains("fork", forkRefusal, StringComparison.Ordinal);
        Assert.Contains("cannot be kept", keepRefusal, StringComparison.Ordinal);
        Assert.True(write!.DeleteSourceBranch);
        Assert.True(write.RepositoryDeletesSourceBranch);
    }

    [Fact]
    public void Resolve_SendsTheRequestedStrategy_WhenProPRCouldNotReadTheStrategiesOfTheRepository()
    {
        var readiness = Readiness(
            new PullRequestMergeOptions(
                [], null, null, new PullRequestBranchDeletion(true, false, false), TakesMessage: true, TransitionWorkItems: false,
                "ProPR could not read the merge methods of the repository."));

        var (requested, _) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, readiness, Merge() with { Strategy = "rebase" });
        var (none, _) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, readiness, Merge());

        Assert.Equal("rebase", requested!.Strategy);
        Assert.Null(none!.Strategy);
    }

    // GitLab takes no strategy at the merge, so an explicit strategy has to be the merge method that ProPR read from the
    // project.
    [Theory]
    [InlineData("merge", null)]
    [InlineData("ff", "which is merge")]
    public void Resolve_TakesAnExplicitGitLabStrategyOnlyWhenItIsTheMethodOfTheProject(string requested, string? expected)
    {
        var readiness = Readiness(
            new PullRequestMergeOptions(
                [new PullRequestMergeStrategy("merge", "Merge commit")], "merge", new PullRequestSquashOption(PullRequestSquashMode.Optional, false),
                new PullRequestBranchDeletion(true, false, false), TakesMessage: true, TransitionWorkItems: false));

        var (write, refusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitLab, readiness, Merge() with { Strategy = requested });

        if (expected is null)
        {
            Assert.Null(refusal);
            Assert.Equal("merge", write!.Strategy);
        }
        else
        {
            Assert.Null(write);
            Assert.Contains(expected, refusal, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Resolve_RefusesAnExplicitGitLabStrategy_WhenProPRCouldNotReadTheMethodOfTheProject()
    {
        var readiness = Readiness(
            new PullRequestMergeOptions(
                [], null, new PullRequestSquashOption(PullRequestSquashMode.Optional, false), new PullRequestBranchDeletion(true, false, false),
                TakesMessage: true, TransitionWorkItems: false, "ProPR could not read the merge method of the project."));

        var (refused, refusal) = PullRequestMergeCatalog.Resolve(ScmProvider.GitLab, readiness, Merge() with { Strategy = "ff" });
        var (withoutStrategy, none) = PullRequestMergeCatalog.Resolve(ScmProvider.GitLab, readiness, Merge());

        Assert.Null(refused);
        Assert.Contains("could not read", refusal, StringComparison.Ordinal);
        Assert.Null(none);
        Assert.Null(withoutStrategy!.Strategy);
    }

    [Fact]
    public void Resolve_PassesTheSourceBranchOfTheReadiness()
    {
        var readiness = Readiness(Options(new PullRequestBranchDeletion(true, true, false))) with { SourceBranch = "feature/totals" };

        var (write, _) = PullRequestMergeCatalog.Resolve(ScmProvider.GitHub, readiness, Merge());

        Assert.Equal("feature/totals", write!.SourceBranch);
    }

    private static PullRequestMergeRequest Merge() => new(ReadinessHead, null, null, null, null, null, null);

    private static PullRequestMergeOptions Options(PullRequestBranchDeletion deletion) =>
        new([new PullRequestMergeStrategy("merge", "Create a merge commit")], "merge", null, deletion, TakesMessage: true, TransitionWorkItems: false);

    private static PullRequestReadiness Readiness(PullRequestMergeOptions options) =>
        new(
            CodeReviewState.Open,
            new PullRequestViewRevision(ReadinessHead, null),
            "bob",
            [],
            PullRequestMergeability.Mergeable,
            [],
            options);
}
