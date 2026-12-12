// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     A vote runs the checks of the vote menu again on a readiness of at most ten seconds, compares the head commit that the
///     user saw with the head of the provider, casts the vote with the token of the vote menu, and writes the reviewers of
///     the readiness read afterwards into the pull request list of the client.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string PushedHead = "4444444444444444444444444444444444444444";

    private readonly RecordingActionWriter _actionWriter = new();

    [Fact]
    public async Task ApprovesWithTheTokenOfTheVoteMenu_AndWritesTheNewVoteIntoTheList()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.OnVote = () => this._readiness.Reviewers = [new PullRequestReadinessReviewer("alice", "Alice", PullRequestVotes.Approve)];
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(PullRequestActionOutcome.Voted, outcome.Outcome);
        Assert.Equal(new PullRequestVoteWrite(PullRequestVotes.Approve, ReadinessHead, null, null, false), Assert.Single(this._actionWriter.Votes));
        Assert.Equal($"token-{AllRepositoriesToken}", Assert.Single(this._actionWriter.Tokens));
        Assert.NotNull(outcome.State);

        // The readiness after the vote comes from the provider, not from the copy that the check before the vote read.
        Assert.Equal(2, this._readiness.Reads);
        Assert.Equal(PullRequestVotes.Approve, outcome.Access!.CurrentVote);
        await this._index.Received(1).UpdateVotesAfterActionAsync(
            this._listed.Source.Id,
            42,
            Arg.Is<IReadOnlyList<PullRequestIndexReviewer>>(reviewers =>
                reviewers.Single().Person.Login == "alice" && reviewers.Single().Vote == PullRequestVote.Approved),
            Arg.Any<CancellationToken>());
        this._audit.Received(1).PullRequestVoted(
            Arg.Is<PullRequestActionAudit>(audit => audit.CredentialId == AllRepositoriesToken && audit.Number == 42), PullRequestVotes.Approve, ReadinessHead);
    }

    [Fact]
    public async Task RefusesAVoteAfterAPush_WithTheCurrentRevision_AndWritesNothing()
    {
        this._reader.Head = PushedHead;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);

        Assert.Equal(PullRequestActionRefusals.RevisionChanged, outcome!.Refusal);
        Assert.Equal(PushedHead, outcome.Revision!.HeadSha);
        Assert.Empty(this._actionWriter.Votes);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "vote", PullRequestActionRefusals.RevisionChanged);
        this._audit.DidNotReceiveWithAnyArgs().PullRequestVoted(default!, default!, default);
    }

    [Fact]
    public async Task RefusesTheVoteOfTheAuthor_WithoutAWriteAtTheProvider()
    {
        this._reader.Head = ReadinessHead;
        this._readiness.Author = "alice";
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);

        Assert.Equal(PullRequestActionRefusals.OwnPullRequest, outcome!.Refusal);
        Assert.Equal("Forgejo does not let authors approve or reject their own pull requests.", outcome.Message);
        Assert.Null(outcome.PullRequestState);
        Assert.Empty(this._actionWriter.Votes);
    }

    [Fact]
    public async Task RefusesAVoteOnAMergedPullRequest_WithItsState()
    {
        this._reader.Head = ReadinessHead;
        this._readiness.State = CodeReviewState.Merged;
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);

        Assert.Equal(PullRequestActionRefusals.StateChanged, outcome!.Refusal);
        Assert.Equal(CodeReviewState.Merged, outcome.PullRequestState);
        Assert.Empty(this._actionWriter.Votes);
    }

    [Fact]
    public async Task RefusesAResetOnForgejo_AsAVoteThatForgejoDoesNotHave()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Reset, null, null), default);

        Assert.Equal(PullRequestActionRefusals.ActionUnsupported, outcome!.Refusal);
        Assert.Equal(0, this._readiness.Reads);
        Assert.Empty(this._actionWriter.Votes);
    }

    [Fact]
    public async Task AClientViewerGetsTheRoleRefusal_AndNothingIsRead()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(
            new PullRequestCommentCaller(WriterId, false), ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null),
            default);

        Assert.Equal(PullRequestActionRefusals.ActionRole, outcome!.Refusal);
        Assert.Equal(0, this._readiness.Reads);
        Assert.Empty(this._actionWriter.Votes);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "vote", PullRequestActionRefusals.ActionRole);
    }

    [Fact]
    public async Task ARefusalOfTheTokenIsRecordedOnIt_AndTheNextVoteMenuReadsTheProvider()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.TokenRefused, "Forgejo refused the personal token.", providerStatus: 401);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);
        await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestActionRefusals.TokenRefused, outcome!.Refusal);
        await this._tokens.Received(1).RecordVerificationAsync(
            WriterId, AllRepositoriesToken, $"protected-{AllRepositoriesToken}", Arg.Any<PersonalScmVerificationResult>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, this._readiness.Reads);
        this._audit.Received(1).PullRequestActionRefused(Arg.Any<PullRequestActionAudit>(), "vote", PullRequestActionRefusals.TokenRefused);
    }

    [Fact]
    public async Task AMissingPermissionOfTheAccount_LeavesTheTokenUsable()
    {
        this._reader.Head = ReadinessHead;
        this._actionWriter.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.TokenPermission, "GitLab refused to approve the merge request with your token (HTTP 401).", providerStatus: 401);
        var service = this.ActionService(Token(AllRepositoriesToken));

        var outcome = await service.VoteAsync(Writer, ClientId, Identity, new PullRequestVoteRequest(PullRequestVotes.Approve, ReadinessHead, null), default);

        Assert.Equal(PullRequestActionRefusals.TokenPermission, outcome!.Refusal);
        Assert.Equal(401, outcome.ProviderStatus);
        await this._tokens.DidNotReceiveWithAnyArgs().RecordVerificationAsync(default, default, default!, default!, default);
    }

    [Theory]
    [InlineData(ScmProvider.Forgejo, "bogus", ReadinessHead, null, "Unknown vote")]
    [InlineData(ScmProvider.Forgejo, "approve", null, null, "headSha")]
    [InlineData(ScmProvider.Forgejo, "approve", "2222222", null, "headSha")]
    [InlineData(ScmProvider.Forgejo, "requestChanges", ReadinessHead, null, "requires a text")]
    [InlineData(ScmProvider.Forgejo, "approve", ReadinessHead, "Looks good.", "takes no text")]
    [InlineData(ScmProvider.GitLab, "requestChanges", ReadinessHead, "Please split it.", "takes no text")]
    public void ValidateVote_RefusesARequestThatNoProviderWouldTake(ScmProvider provider, string vote, string? head, string? text, string expected)
    {
        var (request, error) = PullRequestActionService.ValidateVote(provider, vote, head, text);

        Assert.Null(request);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateVote_LimitsTheTextToTheLengthOfComments()
    {
        var (_, error) = PullRequestActionService.ValidateVote(ScmProvider.Forgejo, "requestChanges", ReadinessHead, new string('a', 8001));

        Assert.Contains("8000", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateVote_TakesAResetWithoutAHead_AndAVoteOfAnotherProviderForTheRefusalAfterTheChecks()
    {
        var (reset, resetError) = PullRequestActionService.ValidateVote(ScmProvider.GitLab, "Reset", null, null);
        var (reject, rejectError) = PullRequestActionService.ValidateVote(ScmProvider.Forgejo, "REJECT", ReadinessHead.ToUpperInvariant(), null);

        Assert.Null(resetError);
        Assert.Equal(new PullRequestVoteRequest(PullRequestVotes.Reset, null, null), reset);
        Assert.Null(rejectError);
        Assert.Equal(PullRequestVotes.Reject, reject!.Vote);
    }

    // Records the votes and answers them, or fails with the given exception.
    private sealed class RecordingActionWriter : IPullRequestActionWriter
    {
        public List<PullRequestVoteWrite> Votes { get; } = [];

        public List<string> Tokens { get; } = [];

        public Exception? Failure { get; set; }

        // Runs after a vote, as the provider changes the readiness.
        public Action? OnVote { get; set; }

        public ScmProvider Provider => ScmProvider.Forgejo;

        public PullRequestActionCapabilities Capabilities { get; set; } = new(
            [PullRequestVotes.Approve, PullRequestVotes.RequestChanges], PullRequestActions.All);

        public Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct)
        {
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            this.Votes.Add(vote);
            this.Tokens.Add(credential.Token);
            this.OnVote?.Invoke();
            return Task.CompletedTask;
        }

        public List<PullRequestMergeWrite> Merges { get; } = [];

        public PullRequestMergeResult MergeResult { get; set; } = PullRequestMergeResult.Merged;

        // Runs after a merge, as the provider changes the readiness.
        public Action? OnMerge { get; set; }

        // Runs when the merge reaches the provider, before its outcome, as a change at the provider in the meantime.
        public Action? BeforeOutcome { get; set; }

        public Task<PullRequestMergeResult> MergeAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestMergeWrite merge,
            CancellationToken ct)
        {
            this.BeforeOutcome?.Invoke();
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            this.Merges.Add(merge);
            this.Tokens.Add(credential.Token);
            this.OnMerge?.Invoke();
            return Task.FromResult(this.MergeResult);
        }

        // The changes of the state in the order of the requests, as names of PullRequestActions.
        public List<string> StateChanges { get; } = [];

        // Runs after a change of the state, as the provider changes the readiness.
        public Action<string>? OnStateChange { get; set; }

        public Task CloseAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
            this.ChangeState(PullRequestActions.Close, credential);

        public Task ReopenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
            this.ChangeState(PullRequestActions.Reopen, credential);

        // The changes of the draft state in the order of the requests.
        public List<PullRequestDraftWrite> DraftWrites { get; } = [];

        // The title in the answer of the provider to a change of the draft state, or null for an answer without a title.
        public string? AnsweredTitle { get; set; }

        public async Task<string?> SetDraftAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestDraftWrite draft,
            CancellationToken ct)
        {
            await this.ChangeState(draft.Draft ? PullRequestActions.Draft : PullRequestActions.Ready, credential);
            this.DraftWrites.Add(draft);
            return this.AnsweredTitle;
        }

        private Task ChangeState(string action, ProviderWriteCredential credential)
        {
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            this.StateChanges.Add(action);
            this.Tokens.Add(credential.Token);
            this.OnStateChange?.Invoke(action);
            return Task.CompletedTask;
        }
    }
}
