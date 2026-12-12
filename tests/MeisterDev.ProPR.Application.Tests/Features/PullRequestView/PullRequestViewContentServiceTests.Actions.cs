// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The action service runs the checks of the comments with the role code of the actions, reads the readiness with the
///     connection of the client through the temporary copy, and applies the vote rules of the provider to the account of
///     the token that the comments use.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string ReadinessHead = "2222222222222222222222222222222222222222";

    private readonly RecordingReadinessReader _readiness = new();

    [Fact]
    public async Task OffersTheVotesOfForgejoWithoutAReset_ToAReviewerWithACoveringToken()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Null(access!.Refusal);
        Assert.Equal(AllRepositoriesToken, access.Token!.CredentialId);
        Assert.False(access.IsAuthor);
        Assert.Null(access.CurrentVote);
        Assert.Equal([PullRequestVotes.Approve, PullRequestVotes.RequestChanges], access.Votes.Select(vote => vote.Name));
        Assert.All(access.Votes, vote => Assert.True(vote.Available));
        Assert.True(access.Votes.Single(vote => vote.Name == PullRequestVotes.RequestChanges).RequiresText);
        Assert.Equal(ReadinessHead, access.Readiness!.Revision.HeadSha);
        Assert.Equal(this._clock.GetUtcNow(), access.ReadinessReadAt);
    }

    [Fact]
    public async Task RefusesEveryVoteOfTheAuthorOnForgejo()
    {
        this._readiness.Author = "Alice";

        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.True(access!.IsAuthor);
        Assert.Equal(2, access.Votes.Count);
        Assert.All(
            access.Votes, vote =>
            {
                Assert.False(vote.Available);
                Assert.Equal(PullRequestActionRefusals.OwnPullRequest, vote.Code);
                Assert.Equal("Forgejo does not let authors approve or reject their own pull requests.", vote.Message);
            });
    }

    [Fact]
    public async Task TakesTheCurrentVoteOfTheAccountOfTheToken()
    {
        this._readiness.Reviewers =
        [
            new PullRequestReadinessReviewer("bob", "Bob", PullRequestVotes.RequestChanges),
            new PullRequestReadinessReviewer("alice", "Alice", PullRequestVotes.Approve)
        ];

        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestVotes.Approve, access!.CurrentVote);
    }

    [Fact]
    public async Task ACallerWithoutTheRoleClientUserGetsTheReadinessAndNoVote()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, false, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestActionRefusals.ActionRole, access!.Refusal!.Code);
        Assert.Equal("Your role in Alpha allows reading this pull request. Voting and changing it need the role Client user.", access.Refusal.Message);
        Assert.Equal(2, access.Votes.Count);
        Assert.All(access.Votes, vote => Assert.Equal(PullRequestActionRefusals.ActionRole, vote.Code));
        Assert.NotNull(access.Readiness);
        Assert.Null(access.Token);
    }

    [Fact]
    public async Task NamesTheMissingAccountForTheActions_WhenNoTokenCoversThePullRequest()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken, scopePath: "globex"))
            .GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(PullRequestActionRefusals.NoCoveringToken, access!.Refusal!.Code);
        Assert.Equal("To vote on and change pull requests, add a source control account for acme on git.example.com in your settings.", access.Refusal.Message);
        Assert.Equal(2, access.Votes.Count);
        Assert.All(access.Votes, vote => Assert.False(vote.Available));
    }

    [Fact]
    public async Task KeepsTheReadinessForOneMinute_AndReadsItAgainAfterTenSecondsForAFreshRequest()
    {
        var service = this.ActionService(Token(AllRepositoriesToken));

        await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);
        this._clock.Advance(TimeSpan.FromSeconds(30));
        await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);
        var reads = this._readiness.Reads;
        this._clock.Advance(TimeSpan.FromSeconds(5));
        await service.GetAccessAsync(WriterId, true, ClientId, Identity, true, true, default);
        var afterFresh = this._readiness.Reads;
        this._clock.Advance(TimeSpan.FromSeconds(1));
        var fresh = await service.GetAccessAsync(WriterId, true, ClientId, Identity, true, true, default);
        var freshReads = this._readiness.Reads;

        // The fresh read happened 36 seconds after the start. A normal request 59 seconds after it takes the copy, and one
        // 61 seconds after it reads the provider again.
        this._clock.Advance(TimeSpan.FromSeconds(58));
        await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);
        var withinMinute = this._readiness.Reads;
        this._clock.Advance(TimeSpan.FromSeconds(2));
        var afterMinute = await service.GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Equal(1, reads);
        Assert.Equal(2, afterFresh);
        Assert.Equal(2, freshReads);
        Assert.Equal(this._clock.GetUtcNow().AddSeconds(-61), fresh!.ReadinessReadAt);
        Assert.Equal(2, withinMinute);
        Assert.Equal(3, this._readiness.Reads);
        Assert.Equal(this._clock.GetUtcNow(), afterMinute!.ReadinessReadAt);
    }

    [Fact]
    public async Task RefusesEveryVote_WhenTheProviderDoesNotAnswerTheReadinessRead()
    {
        this._readiness.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "Forgejo limited the rate of requests.");

        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, true, default);

        Assert.Null(access!.Readiness);
        Assert.Equal(PullRequestViewLiveFailure.Throttled, access.ReadinessFailure);
        Assert.Equal(PullRequestActionRefusals.NotLive, access.Refusal!.Code);
        Assert.Equal(2, access.Votes.Count);
        Assert.All(access.Votes, vote => Assert.Equal(PullRequestActionRefusals.NotLive, vote.Code));
    }

    [Fact]
    public async Task ReadsNothingFromTheProvider_WhenTheCallerMayNotReadIt()
    {
        var access = await this.ActionService(Token(AllRepositoriesToken)).GetAccessAsync(WriterId, true, ClientId, Identity, false, false, default);

        Assert.Null(access!.Readiness);
        Assert.Equal(0, this._readiness.Reads);
        Assert.Equal(2, access.Votes.Count);
        Assert.All(access.Votes, vote => Assert.False(vote.Available));
    }

    private PullRequestActionService ActionService(params PersonalScmCredentialDto[] tokens)
    {
        this._tokens.ListTargetsAsync(default, default).ReturnsForAnyArgs(new PersonalScmCredentialOptions(true, []));
        this._tokens.ListAsync(WriterId, Arg.Any<CancellationToken>()).Returns(tokens);
        foreach (var token in tokens)
        {
            this._tokens.GetAsync(WriterId, token.Id, Arg.Any<CancellationToken>())
                .Returns(new StoredPersonalScmCredential(WriterId, token, $"protected-{token.Id}"));
            this._protection.Unprotect($"protected-{token.Id}", PersonalScmCredentialService.ProtectionPurpose(WriterId)).Returns($"token-{token.Id}");
        }

        var content = this.Service(readinessReaders: [this._readiness]);
        return new PullRequestActionService(
            new PullRequestWriteAccess(content, this._tokens, this._protection, this._registry),
            content,
            [this._actionWriter],
            this._index,
            this._audit,
            this._bypassAudit,
            this._clock,
            NullLogger<PullRequestActionService>.Instance);
    }

    // Answers the readiness of the Forgejo pull request and counts its reads.
    private sealed class RecordingReadinessReader : IPullRequestReadinessReader
    {
        public int Reads { get; private set; }

        public string? Author { get; set; } = "bob";

        public IReadOnlyList<PullRequestReadinessReviewer> Reviewers { get; set; } = [];

        public Exception? Failure { get; set; }

        public CodeReviewState State { get; set; } = CodeReviewState.Open;

        public PullRequestMergeability Mergeability { get; set; } = PullRequestMergeability.Mergeable;

        public IReadOnlyList<PullRequestReadinessBlocker> Blockers { get; set; } = [];

        public bool CompletionQueued { get; set; }

        public string? NodeId { get; set; } = "PR_kwDOAbCdEf4AAAAA";

        public PullRequestMergeOptions MergeOptions { get; set; } = new(
            [new PullRequestMergeStrategy("merge", "Create merge commit")],
            "merge",
            null,
            new PullRequestBranchDeletion(true, false, false),
            TakesMessage: true,
            TransitionWorkItems: false);

        public ScmProvider Provider => ScmProvider.Forgejo;

        public Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct)
        {
            this.Reads++;
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            Assert.Equal(ConnectionId, target.ConnectionId);
            return Task.FromResult(
                new PullRequestReadiness(
                    this.State,
                    new PullRequestViewRevision(ReadinessHead, "3333333333333333333333333333333333333333"),
                    this.Author,
                    this.Reviewers,
                    this.Mergeability,
                    this.Blockers,
                    this.MergeOptions) { CompletionQueued = this.CompletionQueued, NodeId = this.NodeId });
        }
    }
}
