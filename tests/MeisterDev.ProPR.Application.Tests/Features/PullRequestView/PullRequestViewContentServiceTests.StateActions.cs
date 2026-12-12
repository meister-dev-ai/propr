// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     A close and a reopening run the checks of the write access, check the state of the pull request on an overview that
///     ProPR reads from the provider, change the state with the token of the action access, and write the new state into the
///     pull request list of the client. The action access lists the actions of the provider with their availability.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    [Fact]
    public async Task ClosesWithTheTokenOfTheActionAccess_AndWritesTheClosedStateWithTheClosingTimeIntoTheList()
    {
        this._actionWriter.OnStateChange = _ => this._readiness.State = CodeReviewState.Closed;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(PullRequestActionOutcome.Closed, outcome.Outcome);
        Assert.Equal([PullRequestActions.Close], this._actionWriter.StateChanges);
        Assert.Equal($"token-{AllRepositoriesToken}", Assert.Single(this._actionWriter.Tokens));
        Assert.NotNull(outcome.State);
        Assert.Equal(CodeReviewState.Closed, outcome.Access!.Readiness!.State);
        Assert.True(outcome.Access.Actions.Single(action => action.Name == PullRequestActions.Reopen).Available);
        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, CodeReviewState.Closed, null, this._clock.GetUtcNow(), Arg.Any<CancellationToken>());
        this._audit.Received(1).PullRequestStateChanged(
            Arg.Is<PullRequestActionAudit>(audit => audit.CredentialId == AllRepositoriesToken && audit.Number == 42), PullRequestActions.Close);
    }

    [Fact]
    public async Task ReopensAClosedPullRequest_AndKeepsADraftADraftInTheList()
    {
        this._reader.State = CodeReviewState.Closed;
        this._actionWriter.OnStateChange = _ => this._readiness.State = CodeReviewState.Draft;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Reopen, default);

        Assert.Equal(PullRequestActionOutcome.Reopened, outcome!.Outcome);
        Assert.Equal([PullRequestActions.Reopen], this._actionWriter.StateChanges);
        Received.InOrder(() =>
        {
            this._index.UpdateStateAfterActionAsync(
                this._listed.Source.Id, 42, CodeReviewState.Open, null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
            this._index.UpdateStateAfterActionAsync(
                this._listed.Source.Id, 42, CodeReviewState.Draft, null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        });
        this._audit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), PullRequestActions.Reopen);
    }

    [Theory]
    [InlineData(PullRequestActions.Close, CodeReviewState.Merged)]
    [InlineData(PullRequestActions.Close, CodeReviewState.Closed)]
    [InlineData(PullRequestActions.Reopen, CodeReviewState.Open)]
    [InlineData(PullRequestActions.Reopen, CodeReviewState.Merged)]
    public async Task RefusesAChangeThatTheStateOfTheProviderDoesNotAllow_WithTheState_AndWritesNothing(string action, CodeReviewState state)
    {
        this._reader.State = state;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, action, default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(state, outcome.PullRequestState);
        Assert.Empty(this._actionWriter.StateChanges);
        await this._index.DidNotReceiveWithAnyArgs().UpdateStateAfterActionAsync(default, default, default, default, default, default);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), action, PullRequestActionRefusals.StateChanged);
    }

    // The header can show a state of up to a minute ago, so the check reads the overview from the provider.
    [Fact]
    public async Task ChecksTheStateOnAnOverviewReadFromTheProvider_NotOnTheCopy()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));
        await this.Service().GetOverviewAsync(ClientId, Identity, default);
        this._reader.State = CodeReviewState.Merged;

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(CodeReviewState.Merged, outcome.PullRequestState);
        Assert.Equal(2, this._reader.OverviewReads);
    }

    // The readiness of the action access stays in the copy for a minute, so a refusal for a state that the provider changed
    // makes it stale, and the next action access offers the actions of the new state.
    [Fact]
    public async Task ARefusalForAChangedState_MakesTheStoredReadinessStale()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));
        await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);
        this._reader.State = CodeReviewState.Closed;
        this._readiness.State = CodeReviewState.Closed;

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);
        var access = await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(2, this._readiness.Reads);
        Assert.True(Action(access!, PullRequestActions.Reopen).Available);
    }

    [Fact]
    public async Task AClientViewerGetsTheRoleRefusal_AndProPRReadsNothing()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(new PullRequestCommentCaller(WriterId, false), ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(PullRequestActionRefusals.ActionRole, outcome!.Refusal);
        Assert.Equal(0, this._reader.OverviewReads);
        Assert.Empty(this._actionWriter.StateChanges);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), PullRequestActions.Close, PullRequestActionRefusals.ActionRole);
    }

    [Fact]
    public async Task AnActionThatTheWriterDoesNotCarryOut_IsUnsupported_BeforeAnyRead()
    {
        this._actionWriter.Capabilities = new PullRequestActionCapabilities([PullRequestVotes.Approve], [PullRequestActions.Merge]);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Reopen, default);

        Assert.Equal(PullRequestActionRefusals.ActionUnsupported, outcome!.Refusal);
        Assert.Equal(0, this._reader.OverviewReads);
    }

    [Fact]
    public async Task AnOverviewThatTheProviderDoesNotAnswer_IsNotLive()
    {
        this._reader.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo failed.");
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(PullRequestActionRefusals.NotLive, outcome!.Refusal);
        Assert.Equal("ProPR cannot read this pull request live now, so closing it is not possible.", outcome.Message);
        Assert.Empty(this._actionWriter.StateChanges);
    }

    [Theory]
    [InlineData(PullRequestWriteFailure.StateChanged, PullRequestActionRefusals.StateChanged)]
    [InlineData(PullRequestWriteFailure.TokenPermission, PullRequestActionRefusals.TokenPermission)]
    [InlineData(PullRequestWriteFailure.Unconfirmed, PullRequestActionRefusals.WriteUnconfirmed)]
    public async Task ARefusalOfTheProvider_AnswersWithItsCode_AndLeavesTheList(PullRequestWriteFailure failure, string code)
    {
        this._actionWriter.Failure = new PullRequestWriteException(failure, "Forgejo refused to close the pull request.", providerStatus: 412);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(code, outcome!.Refusal);
        await this._index.DidNotReceiveWithAnyArgs().UpdateStateAfterActionAsync(default, default, default, default, default, default);
        this._audit.DidNotReceiveWithAnyArgs().PullRequestStateChanged(default!, default!);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), PullRequestActions.Close, code);
    }

    [Fact]
    public async Task ATokenOfTheConnectionsAccount_IsRefusedWithTheAccountInTheMessage()
    {
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.SameAccountAsConnection, "The personal token belongs to the account of the connection.");
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(PullRequestActionRefusals.SameAccountAsConnection, outcome!.Refusal);
        Assert.Contains("add a token of another Forgejo account", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedTokenIsRecordedOnIt()
    {
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.TokenRefused, "Forgejo refused the personal token.", providerStatus: 401);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Close, default);

        Assert.Equal(PullRequestActionRefusals.TokenRefused, outcome!.Refusal);
        await this._tokens.Received(1).RecordVerificationAsync(
            WriterId, AllRepositoriesToken, $"protected-{AllRepositoriesToken}", Arg.Any<PersonalScmVerificationResult>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheActionAccessListsTheActionsOfForgejo_WithTheStateRulesAndTheActionsThatTheWriterCarriesOut()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestActions.All, access!.Actions.Select(action => action.Name));
        Assert.Equal(["Merge", "Close", "Reopen", "Mark as ready", "Mark as draft"], access.Actions.Select(action => action.Label));
        Assert.True(Action(access, PullRequestActions.Merge).Available);
        Assert.True(Action(access, PullRequestActions.Close).Available);
        Assert.Equal(PullRequestActionRefusals.StateChanged, Action(access, PullRequestActions.Reopen).Code);
        Assert.Equal(PullRequestActionRefusals.StateChanged, Action(access, PullRequestActions.Ready).Code);
        Assert.True(Action(access, PullRequestActions.Draft).Available);
        Assert.Null(access.Bypass);
    }

    [Fact]
    public async Task TheActionAccessOfAClosedPullRequest_OffersTheReopening()
    {
        this._readiness.State = CodeReviewState.Closed;

        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.True(Action(access!, PullRequestActions.Reopen).Available);
        Assert.Equal(PullRequestActionRefusals.StateChanged, Action(access!, PullRequestActions.Close).Code);
        Assert.Equal("This pull request is closed. Reopen it before you merge it.", Action(access!, PullRequestActions.Merge).Message);
    }

    [Fact]
    public async Task TheActionAccessOfAViewer_RefusesEveryActionWithTheRole()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, false, ClientId, Identity, false, true, default);

        Assert.Equal(5, access!.Actions.Count);
        Assert.All(access.Actions, action => Assert.Equal(PullRequestActionRefusals.ActionRole, action.Code));
    }

    // A writer with the bypass offers it to a member with the role Client administrator when only branch policies block.
    [Fact]
    public async Task TheActionAccessOffersTheBypassToAnAdministratorMember_AndKeepsTheBlockedCompletionAvailable()
    {
        this._actionWriter.Capabilities = this._actionWriter.Capabilities with { BypassesPolicies = true };
        this._readiness.Mergeability = PullRequestMergeability.Blocked;
        this._readiness.Blockers = [new PullRequestReadinessBlocker(PullRequestBlockerKinds.Approvals, "Minimum number of reviewers", "rejected")];
        var service = this.ActionService(Token(AllRepositoriesToken));

        var member = await service.GetAccessAsync(Writer with { MayBypass = true }, ClientId, Identity, false, true, default);
        var user = await service.GetAccessAsync(Writer, ClientId, Identity, false, true, default);

        Assert.True(member!.Bypass!.Available);
        Assert.True(Action(member, PullRequestActions.Merge).Available);
        Assert.NotNull(Action(member, PullRequestActions.Merge).Message);
        Assert.Equal(PullRequestActionRefusals.BypassRole, user!.Bypass!.Code);
        Assert.Equal("Bypassing branch policies needs your membership in Alpha with the role Client administrator.", user.Bypass.Message);
        Assert.Equal(PullRequestActionRefusals.MergeBlocked, Action(user, PullRequestActions.Merge).Code);
        Assert.Equal("Forgejo does not merge the pull request now: Minimum number of reviewers.", Action(user, PullRequestActions.Merge).Message);
    }

    private static PullRequestActionEntry Action(PullRequestActionAccess access, string name) => access.Actions.Single(action => action.Name == name);
}
