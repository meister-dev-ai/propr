// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     Publishing a draft and converting a pull request to a draft run the checks of a close, pass the title of the
///     overview that ProPR read from the provider and the node id of the readiness to the writer, and write the new state
///     and the title that the provider answered into the pull request list of the client.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    [Fact]
    public async Task PublishesADraftWithTheTitleOfTheProviderAndTheNodeIdOfTheReadiness_AndWritesTheOpenStateAndTheAnsweredTitleIntoTheList()
    {
        this._reader.State = CodeReviewState.Draft;
        this._reader.Title = "WIP: Add discount codes";
        this._readiness.State = CodeReviewState.Draft;
        this._readiness.NodeId = "PR_kwDOAbCdEf4AAAAB";
        this._actionWriter.AnsweredTitle = "Add discount codes";
        this._actionWriter.OnStateChange = _ => this._readiness.State = CodeReviewState.Open;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Ready, default);

        Assert.Equal(PullRequestActionOutcome.Ready, outcome!.Outcome);
        Assert.Equal([PullRequestActions.Ready], this._actionWriter.StateChanges);
        Assert.Equal(new PullRequestDraftWrite(false, "WIP: Add discount codes", "PR_kwDOAbCdEf4AAAAB"), Assert.Single(this._actionWriter.DraftWrites));
        Assert.True(outcome.Access!.Actions.Single(action => action.Name == PullRequestActions.Draft).Available);
        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, CodeReviewState.Open, "Add discount codes", this._clock.GetUtcNow(), Arg.Any<CancellationToken>());
        this._audit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), PullRequestActions.Ready);
    }

    // Azure DevOps removes the votes of a pull request that becomes a draft, so the list takes the reviewers of the
    // readiness after the conversion.
    [Fact]
    public async Task ConvertsAnOpenPullRequestToADraft_AndWritesTheDraftStateAndTheReviewersIntoTheList()
    {
        this._readiness.Reviewers = [new PullRequestReadinessReviewer("alice", "Alice", PullRequestVotes.Approve)];
        this._actionWriter.OnStateChange = _ =>
        {
            this._readiness.State = CodeReviewState.Draft;
            this._readiness.Reviewers = [new PullRequestReadinessReviewer("alice", "Alice", null)];
        };
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Draft, default);

        Assert.Equal(PullRequestActionOutcome.Drafted, outcome!.Outcome);
        Assert.True(Assert.Single(this._actionWriter.DraftWrites).Draft);
        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, CodeReviewState.Draft, null, this._clock.GetUtcNow(), Arg.Any<CancellationToken>());
        await this._index.Received(1).UpdateVotesAfterActionAsync(
            this._listed.Source.Id,
            42,
            Arg.Is<IReadOnlyList<PullRequestIndexReviewer>>(reviewers =>
                reviewers.Single().Person.Login == "alice" && reviewers.Single().Vote == PullRequestVote.None),
            Arg.Any<CancellationToken>());
        this._audit.Received(1).PullRequestStateChanged(Arg.Any<PullRequestActionAudit>(), PullRequestActions.Draft);
    }

    // Forgejo and GitLab mark a draft by a prefix of the title, so the list takes the title of the answer together with
    // the new state, and the list does not show the draft state with the title of the other state.
    [Theory]
    [InlineData(PullRequestActions.Ready, CodeReviewState.Draft, "Draft: Add discount codes", "Add discount codes", CodeReviewState.Open)]
    [InlineData(PullRequestActions.Draft, CodeReviewState.Open, "Add discount codes", "WIP: Add discount codes", CodeReviewState.Draft)]
    public async Task ADraftChange_WritesTheTitleThatTheProviderAnsweredIntoTheList_WithTheNewState(
        string action,
        CodeReviewState before,
        string title,
        string answered,
        CodeReviewState after)
    {
        this._reader.State = before;
        this._reader.Title = title;
        this._readiness.State = before;
        this._actionWriter.AnsweredTitle = answered;
        this._actionWriter.OnStateChange = _ => this._readiness.State = after;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, action, default);

        Assert.True(outcome!.Succeeded);
        await this._index.Received(1).UpdateStateAfterActionAsync(
            this._listed.Source.Id, 42, after, answered, this._clock.GetUtcNow(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PullRequestActions.Ready, CodeReviewState.Open)]
    [InlineData(PullRequestActions.Ready, CodeReviewState.Closed)]
    [InlineData(PullRequestActions.Draft, CodeReviewState.Draft)]
    [InlineData(PullRequestActions.Draft, CodeReviewState.Merged)]
    public async Task RefusesADraftChangeThatTheStateOfTheProviderDoesNotAllow_AndWritesNothing(string action, CodeReviewState state)
    {
        this._reader.State = state;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, action, default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(state, outcome.PullRequestState);
        Assert.Empty(this._actionWriter.DraftWrites);
        await this._index.DidNotReceiveWithAnyArgs().UpdateStateAfterActionAsync(default, default, default, default, default, default);
    }

    [Fact]
    public async Task AReadinessThatTheProviderDoesNotAnswer_KeepsTheDraftChangeBack_AsNotLive()
    {
        this._reader.State = CodeReviewState.Draft;
        this._readiness.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo failed.");
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Ready, default);

        Assert.Equal(PullRequestActionRefusals.NotLive, outcome!.Refusal);
        Assert.Equal("ProPR cannot read this pull request live now, so publishing it is not possible.", outcome.Message);
        Assert.Empty(this._actionWriter.DraftWrites);
    }

    [Fact]
    public async Task ATitlePrefixThatTheInstanceDoesNotKnow_AnswersUnsupportedWithTheMessageOfTheWriter()
    {
        this._reader.State = CodeReviewState.Draft;
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.ActionUnsupported, "Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.");
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.ChangeStateAsync(Writer, ClientId, Identity, PullRequestActions.Ready, default);

        Assert.Equal(PullRequestActionRefusals.ActionUnsupported, outcome!.Refusal);
        Assert.Equal("Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.", outcome.Message);
        this._audit.Received(1).PullRequestActionRefused(
            Arg.Any<PullRequestActionAudit>(), PullRequestActions.Ready, PullRequestActionRefusals.ActionUnsupported);
    }

    [Fact]
    public async Task TheActionAccessOfADraft_OffersThePublishing_WithTheNoteThatForgejoChangesTheTitle()
    {
        this._readiness.State = CodeReviewState.Draft;

        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        var ready = Action(access!, PullRequestActions.Ready);
        Assert.True(ready.Available);
        Assert.Equal("Forgejo marks a draft by the prefix WIP: of its title, so ProPR changes the title.", ready.Message);
        Assert.Equal("This pull request is already a draft.", Action(access!, PullRequestActions.Draft).Message);
    }
}
