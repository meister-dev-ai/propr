// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The writes of <see cref="IPullRequestActionWriter" />, with the withdrawal of an approval and of a change request as two writes.</summary>
public enum ActionWrite
{
    Approve = 0,
    ApproveWithSuggestions,
    WaitForAuthor,
    RequestChanges,
    Reject,
    ResetApproval,
    ResetChangeRequest,
    Merge,
    Close,
    Reopen,
    Publish,
    ConvertToDraft,
}

/// <summary>
///     The cases of <see cref="IPullRequestActionWriter" />: a vote, a merge and a change of the state happen under the account of
///     the user, every answer of the platform maps to the documented failure, an answer without the change is no success, and the
///     capabilities describe what the writer does.
/// </summary>
public abstract class PullRequestActionWriterConformanceTests : PullRequestWriterConformanceTests<IPullRequestActionWriter, ActionWrite>
{
    private const string VoteText = "Please add a test for \"50 %\" & <0.";
    private const string Title = "Round the prices";
    private const string UnknownVote = "unknown";

    /// <summary>Every vote name of the PR view and a name that no platform has.</summary>
    protected IEnumerable<object> VoteNames => PullRequestVotes.All.Append(UnknownVote);

    /// <summary>The changes of the draft state.</summary>
    protected IEnumerable<object> DraftChanges => [ActionWrite.Publish, ActionWrite.ConvertToDraft];

    /// <summary>The votes of the platform.</summary>
    private protected abstract IReadOnlyCollection<ActionWrite> OfferedVotes { get; }

    /// <summary>Whether the platform takes a text with a vote.</summary>
    private protected abstract bool TakesTheTextOfAVote { get; }

    /// <summary>Whether the platform takes the commit that a vote is about.</summary>
    private protected virtual bool TakesTheCommitOfAVote => true;

    /// <summary>Whether the platform merges despite blocking policies when the user asks for it.</summary>
    private protected virtual bool BypassesPolicies => false;

    /// <inheritdoc />
    private protected override IEnumerable<KeyValuePair<string, WriteOutcome>> OtherDocumentedOutcomes
    {
        get
        {
            var votes = this.Subject.Capabilities.Votes;
            return this.VoteNames.Cast<string>()
                .Select(vote => KeyValuePair.Create(
                    VoteCase(vote),
                    votes.Contains(vote) ? WriteOutcome.Done : WriteOutcome.NotSent(PullRequestWriteFailure.ActionUnsupported)));
        }
    }

    /// <summary>The PR view offers the votes and actions of the catalogues, so the writer has to carry out the same ones.</summary>
    [Fact]
    public void TheCapabilities_HoldTheVotesAndActionsThatThePullRequestViewOffers()
    {
        var provider = this.Platform.Target.Provider;
        var capabilities = this.Subject.Capabilities;

        Assert.Equal(provider, this.Subject.Provider);
        Assert.Equal(PullRequestVoteCatalog.Offers(provider).Select(offer => offer.Name).Order(), capabilities.Votes.Order());
        Assert.Equal(this.OfferedVotes.Select(VoteName).Distinct().Order(), capabilities.Votes.Order());
        Assert.Equal(PullRequestActions.All.Where(action => PullRequestActionCatalog.Label(provider, action) is not null), capabilities.Actions);
        Assert.Equal(this.BypassesPolicies, capabilities.BypassesPolicies);
    }

    /// <summary>The writer casts every vote of its capabilities and refuses every other name before it sends a write.</summary>
    [Theory]
    [SuiteData(nameof(VoteNames))]
    public async Task AVote_IsCastOnlyWhenTheCapabilitiesHoldIt(string vote)
    {
        var write = Enum.GetValues<ActionWrite>().TakeWhile(candidate => candidate < ActionWrite.Merge)
            .FirstOrDefault(candidate => VoteName(candidate) == vote);
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(write, PlatformAnswer.Done));

        this.AssertOutcome(VoteCase(vote), await this.ObserveAsync(() => this.VoteAsync(vote, PullRequestVotes.Approve, false)));
    }

    /// <summary>The platform receives the text of a vote unchanged when it takes one, and no text otherwise.</summary>
    [Fact]
    public async Task TheTextOfAVote_IsSentUnchangedToAPlatformThatTakesIt()
    {
        await this.RunAsync(ActionWrite.Approve, PlatformAnswer.Done);

        Assert.Equal(this.TakesTheTextOfAVote, Assert.Single(this.Platform.Writes).Texts.Contains(VoteText));
    }

    /// <summary>A platform that takes the commit of a vote receives the head commit that the user saw.</summary>
    [Fact]
    public async Task AVote_HoldsTheHeadCommitThatTheUserSaw()
    {
        await this.RunAsync(ActionWrite.Approve, PlatformAnswer.Done);

        Assert.Equal(this.TakesTheCommitOfAVote, Assert.Single(this.Platform.Writes).Texts.Contains(ScriptedPlatform.Head));
    }

    /// <summary>Every platform takes the head commit of a merge, so it refuses a merge of commits that the user did not see.</summary>
    [Fact]
    public async Task AMerge_HoldsTheHeadCommitThatTheUserSaw()
    {
        await this.RunAsync(ActionWrite.Merge, PlatformAnswer.Done);

        Assert.Contains(ScriptedPlatform.Head, Assert.Single(this.Platform.Writes).Texts);
    }

    /// <summary>The PR view shows the title of the answer, because some platforms mark a draft in the title.</summary>
    [Theory]
    [SuiteData(nameof(DraftChanges))]
    public async Task AChangeOfTheDraftState_ReturnsTheTitleOfTheAnswer(ActionWrite write)
    {
        this.Platform.Script(PlatformAnswer.Done, () => this.AnswerTo(write, PlatformAnswer.Done));

        Assert.Equal(ScriptedPlatform.AnsweredTitle, await this.SetDraftAsync(write));
    }

    /// <summary>The name of the case of a vote.</summary>
    private protected static string VoteCase(string vote) => $"Vote {vote}";

    /// <inheritdoc />
    private protected override bool Offers(ActionWrite write) => write >= ActionWrite.Merge || this.OfferedVotes.Contains(write);

    /// <inheritdoc />
    private protected override WriteOutcome? DocumentedOutcome(ActionWrite write, PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.NoConfirmation => WriteOutcome.Failed(PullRequestWriteFailure.Unconfirmed),
        PlatformAnswer.RefusedRequest when write is not (ActionWrite.Merge or ActionWrite.Close or ActionWrite.Reopen) =>
            WriteOutcome.Failed(PullRequestWriteFailure.Rejected),
        PlatformAnswer.ChangedState when write >= ActionWrite.Merge => WriteOutcome.Failed(PullRequestWriteFailure.StateChanged),
        PlatformAnswer.ChangedRevision when write == ActionWrite.Merge => WriteOutcome.Failed(PullRequestWriteFailure.RevisionChanged),
        PlatformAnswer.BlockedByPolicy when write == ActionWrite.Merge => WriteOutcome.Failed(PullRequestWriteFailure.MergeBlocked),
        PlatformAnswer.Conflict when write == ActionWrite.Merge => WriteOutcome.Failed(PullRequestWriteFailure.MergeConflict),
        PlatformAnswer.OwnPullRequest when write is ActionWrite.Approve or ActionWrite.RequestChanges =>
            WriteOutcome.Failed(PullRequestWriteFailure.OwnPullRequest),
        _ => base.DocumentedOutcome(write, answer),
    };

    /// <inheritdoc />
    private protected override async Task<bool> CallAsync(ActionWrite write, PlatformAnswer answer)
    {
        switch (write)
        {
            case ActionWrite.Merge:
                var strategy = PullRequestMergeCatalog.Strategies(this.Platform.Target.Provider)[0];
                var merge = new PullRequestMergeWrite(ScriptedPlatform.Head, strategy, false, false, false, null, false, null);
                return (await this.Subject.MergeAsync(this.Platform.Target, Credential(), merge, CancellationToken.None)).Queued;
            case ActionWrite.Close:
                await this.Subject.CloseAsync(this.Platform.Target, Credential(), CancellationToken.None);
                return false;
            case ActionWrite.Reopen:
                await this.Subject.ReopenAsync(this.Platform.Target, Credential(), CancellationToken.None);
                return false;
            case ActionWrite.Publish or ActionWrite.ConvertToDraft:
                await this.SetDraftAsync(write);
                return false;
            default:
                var current = write == ActionWrite.ResetChangeRequest ? PullRequestVotes.RequestChanges : PullRequestVotes.Approve;
                return await this.VoteAsync(VoteName(write), current, answer == PlatformAnswer.OwnPullRequest);
        }
    }

    private static string VoteName(ActionWrite write) => write switch
    {
        ActionWrite.Approve => PullRequestVotes.Approve,
        ActionWrite.ApproveWithSuggestions => PullRequestVotes.ApproveWithSuggestions,
        ActionWrite.WaitForAuthor => PullRequestVotes.WaitForAuthor,
        ActionWrite.RequestChanges => PullRequestVotes.RequestChanges,
        ActionWrite.Reject => PullRequestVotes.Reject,
        _ => PullRequestVotes.Reset,
    };

    private static ProviderWriteCredential Credential() => new(ScriptedPlatform.PersonalToken);

    private async Task<bool> VoteAsync(string vote, string currentVote, bool isAuthor)
    {
        var head = vote == PullRequestVotes.Reset ? null : ScriptedPlatform.Head;
        await this.Subject.VoteAsync(
            this.Platform.Target, Credential(), new PullRequestVoteWrite(vote, head, VoteText, currentVote, isAuthor), CancellationToken.None);
        return false;
    }

    private Task<string?> SetDraftAsync(ActionWrite write)
    {
        var change = write == ActionWrite.ConvertToDraft
            ? new PullRequestDraftWrite(true, Title, "PR_kwDOabc")
            : new PullRequestDraftWrite(false, "WIP: " + Title, "PR_kwDOabc");
        return this.Subject.SetDraftAsync(this.Platform.Target, Credential(), change, CancellationToken.None);
    }
}
