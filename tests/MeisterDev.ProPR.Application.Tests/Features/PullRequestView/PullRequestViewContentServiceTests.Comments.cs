// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The comment service writes with the personal token of the user that covers the pull request, checks role, live
///     read, tenant switch, token and thread in this order, takes the thread from the conversation it read, records every
///     write and refusal without the text, and reads the conversation again after a write.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string CommentText = "Please rename the variable.";

    private static readonly Guid WriterId = Guid.Parse("12121212-0000-4000-8000-000000000009");
    private static readonly Guid AllRepositoriesToken = Guid.Parse("10101010-0000-4000-8000-000000000007");
    private static readonly Guid SelectedToken = Guid.Parse("11111111-0000-4000-8000-000000000008");

    private readonly IPersonalScmCredentialStore _tokens = Substitute.For<IPersonalScmCredentialStore>();
    private readonly ISecretProtectionCodec _protection = Substitute.For<ISecretProtectionCodec>();
    private readonly IUserAccountAuditLog _audit = Substitute.For<IUserAccountAuditLog>();
    private readonly RecordingWriter _writer = new();

    private static PullRequestCommentCaller Writer { get; } = new(WriterId, true);

    [Fact]
    public async Task PostsWithTheTokenWhoseSelectionNamesTheRepository()
    {
        var service = this.CommentService(
            Token(AllRepositoriesToken, verifiedAt: DateTimeOffset.UnixEpoch.AddDays(2)),
            Token(SelectedToken, selection: PersonalScmRepositorySelection.Selected, verifiedAt: DateTimeOffset.UnixEpoch.AddDays(1)));

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal("5001", outcome.Written!.CommentId);
        Assert.Equal($"token-{SelectedToken}", Assert.Single(this._writer.Tokens));
        Assert.Equal(CommentText, Assert.Single(this._writer.Bodies));
        this._audit.Received(1).PullRequestCommentPosted(Arg.Is<PullRequestCommentAudit>(audit => audit.CredentialId == SelectedToken));
    }

    [Fact]
    public async Task SkipsRefusedTokensAndTokensOfAnotherHostOrOrganization()
    {
        var service = this.CommentService(
            Token(Guid.NewGuid(), host: "https://other.example.com", verifiedAt: DateTimeOffset.UnixEpoch.AddDays(9)),
            Token(Guid.NewGuid(), scopePath: "globex", verifiedAt: DateTimeOffset.UnixEpoch.AddDays(9)),
            Token(Guid.NewGuid(), selection: PersonalScmRepositorySelection.Selected, error: "Forgejo refused the token."),
            Token(AllRepositoriesToken, scopePath: $"{Host}/acme/"));

        var access = await service.GetAccessAsync(Writer, ClientId, Identity, default);

        Assert.True(access!.CanComment);
        Assert.Equal(AllRepositoriesToken, access.Token!.CredentialId);
    }

    [Fact]
    public async Task AGitLabGroupTokenCoversTheProjectsOfItsSubgroupsWithinItsSelection()
    {
        var identity = this.ListOnGitLab("acme/platform", "301");
        var group = Token(AllRepositoriesToken, scopePath: $"{Host}/acme", provider: ScmProvider.GitLab);
        var prefix = Token(Guid.NewGuid(), scopePath: "acme/plat", provider: ScmProvider.GitLab, verifiedAt: DateTimeOffset.UnixEpoch.AddDays(9));
        var otherProject = Token(
            SelectedToken,
            scopePath: "acme",
            selection: PersonalScmRepositorySelection.Selected,
            repository: new PersonalScmRepository("302", "acme/platform/billing", "billing"),
            provider: ScmProvider.GitLab);

        var covered = await this.CommentService(group, prefix).GetAccessAsync(Writer, ClientId, identity, default);
        var prefixOnly = await this.CommentService(prefix).GetAccessAsync(Writer, ClientId, identity, default);
        var outsideSelection = await this.CommentService(otherProject).GetAccessAsync(Writer, ClientId, identity, default);

        Assert.True(covered!.CanComment);
        Assert.Equal(AllRepositoriesToken, covered.Token!.CredentialId);
        Assert.Equal(PullRequestCommentRefusals.NoCoveringToken, prefixOnly!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.NoCoveringToken, outsideSelection!.Refusal);
        Assert.Contains("does not cover", outsideSelection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenOfTheReviewerAccount_GivesNoAccessUnlessAnotherAccountCoversThePullRequest()
    {
        var host = new ProviderHostRef(ScmProvider.Forgejo, Host);
        this._registry.GetReviewerIdentityAsync(ClientId, host, Arg.Any<CancellationToken>())
            .Returns(new ReviewerIdentity(host, "1", "ProPR-Bot", "ProPR", true));
        var ofReviewer = Token(AllRepositoriesToken) with { AccountLogin = "propr-bot" };
        var ofUser = Token(Guid.NewGuid(), verifiedAt: DateTimeOffset.UnixEpoch);

        var refused = await this.CommentService(ofReviewer).GetAccessAsync(Writer, ClientId, Identity, default);
        var written = await this.CommentService(ofReviewer).PostAsync(Writer, ClientId, Identity, CommentText, default);
        var allowed = await this.CommentService(ofReviewer, ofUser).GetAccessAsync(Writer, ClientId, Identity, default);

        Assert.False(refused!.CanComment);
        Assert.Equal(PullRequestCommentRefusals.SameAccountAsConnection, refused.Refusal);
        Assert.Contains("propr-bot", refused.Message, StringComparison.Ordinal);
        Assert.Equal(PullRequestCommentRefusals.SameAccountAsConnection, written!.Refusal);
        Assert.Empty(this._writer.Tokens);
        Assert.Equal(ofUser.Id, allowed!.Token!.CredentialId);
    }

    [Fact]
    public async Task ReportsARefusedTokenWhenNoOtherTokenCoversThePullRequest()
    {
        var service = this.CommentService(Token(SelectedToken, selection: PersonalScmRepositorySelection.Selected, error: "Refused."));

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.TokenRefused, outcome!.Refusal);
        Assert.Empty(this._writer.Tokens);
    }

    [Fact]
    public async Task ChecksTheRoleBeforeTheLiveReadTheTenantAndTheTokens()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.PostAsync(new PullRequestCommentCaller(WriterId, false), ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.CommentRole, outcome!.Refusal);
        await this._tokens.DidNotReceiveWithAnyArgs().ListTargetsAsync(default, default);
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
        this._audit.Received(1).PullRequestCommentRefused(Arg.Any<PullRequestCommentAudit>(), "post", PullRequestCommentRefusals.CommentRole);
    }

    [Fact]
    public async Task RefusesWhenTheTenantOfTheClientDoesNotPermitPersonalTokens()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));
        this._tokens.ListTargetsAsync(default, default).ReturnsForAnyArgs(new PersonalScmCredentialOptions(false, []));

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.PersonalTokensDisabled, outcome!.Refusal);
        await this._tokens.Received(1).ListTargetsAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == ClientId), Arg.Any<CancellationToken>());
        await this._tokens.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Fact]
    public async Task NamesTheTokenWhoseSelectionLacksTheRepository()
    {
        var service = this.CommentService(
            Token(SelectedToken, selection: PersonalScmRepositorySelection.Selected, repository: new PersonalScmRepository("18", "acme/billing", "billing")));

        var withSelection = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);
        this._tokens.ListAsync(WriterId, Arg.Any<CancellationToken>()).Returns([]);
        var withoutToken = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.NoCoveringToken, withSelection!.Refusal);
        Assert.Contains("Forgejo work", withSelection.Message, StringComparison.Ordinal);
        Assert.Equal(PullRequestCommentRefusals.NoCoveringToken, withoutToken!.Refusal);
        Assert.Contains("acme", withoutToken.Message, StringComparison.Ordinal);
        Assert.Empty(this._writer.Tokens);
    }

    [Fact]
    public async Task NamesTheRepositoryByItsPathWhenTheProviderIdentifiesItByNumber()
    {
        var identity = this.ListOnGitLab("acme/platform", "301");
        var token = Token(
            SelectedToken,
            selection: PersonalScmRepositorySelection.Selected,
            repository: new PersonalScmRepository("302", "acme/platform/billing", "billing"),
            provider: ScmProvider.GitLab);

        var access = await this.CommentService(token).GetAccessAsync(Writer, ClientId, identity, default);

        Assert.Equal(PullRequestCommentRefusals.NoCoveringToken, access!.Refusal);
        Assert.Equal("Your token Forgejo work does not cover acme/platform/shop. Add the repository to its selection to comment.", access.Message);
    }

    [Fact]
    public async Task RepliesToTheThreadOfTheConversationThatProPrRead()
    {
        this._reader.Threads = [FileThread("file:src/cart.ts:5:77", "77")];
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.ReplyAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", CommentText, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal("77", Assert.Single(this._writer.Threads).ProviderThreadId);
        this._audit.Received(1).PullRequestCommentReplied(Arg.Is<PullRequestCommentAudit>(audit => audit.ProviderThreadId == "file:src/cart.ts:5:77"));
    }

    [Fact]
    public async Task RefusesAThreadKeyThatTheConversationDoesNotHold()
    {
        // A request can name a thread of another pull request, for example the GraphQL node id of a GitHub review thread.
        // The key is looked up in the conversation of this pull request, so the write does not reach the provider.
        this._reader.Threads = [FileThread("PRRT_kwDOthis", "PRRT_kwDOthis")];
        var service = this.CommentService(Token(AllRepositoriesToken));

        var reply = await service.ReplyAsync(Writer, ClientId, Identity, "PRRT_kwDOother", CommentText, default);
        var status = await service.SetStatusAsync(Writer, ClientId, Identity, "PRRT_kwDOother", PullRequestThreadStatuses.Fixed, default);

        Assert.Equal(PullRequestCommentRefusals.ThreadNotFound, reply!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.ThreadNotFound, status!.Refusal);
        Assert.Empty(this._writer.Threads);
    }

    [Fact]
    public async Task RefusesRepliesToActivityEntriesAndStatusesOnThreadsWithoutOne()
    {
        this._reader.Threads =
        [
            new PullRequestViewThread(
                "activity-1", null, PullRequestViewThreadKind.Activity, null, null, null, DateTimeOffset.UnixEpoch,
                [new PullRequestViewComment("1", "bob", "Bob", null, true, DateTimeOffset.UnixEpoch, null, "bob pushed 1 commit")]),
            new PullRequestViewThread(
                "comment-1001", null, PullRequestViewThreadKind.General, null, null, null, DateTimeOffset.UnixEpoch,
                [new PullRequestViewComment("1001", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Looks good.")]),
        ];
        this._writer.Capabilities = new PullRequestCommentCapabilities(PullRequestThreadStatuses.ResolveOrReopen);
        var service = this.CommentService(Token(AllRepositoriesToken));

        var reply = await service.ReplyAsync(Writer, ClientId, Identity, "activity-1", CommentText, default);
        var status = await service.SetStatusAsync(Writer, ClientId, Identity, "comment-1001", PullRequestThreadStatuses.Fixed, default);

        Assert.Equal(PullRequestCommentRefusals.ActionUnsupported, reply!.Refusal);
        Assert.Equal(PullRequestCommentRefusals.ActionUnsupported, status!.Refusal);
        Assert.Empty(this._writer.Threads);
    }

    [Fact]
    public async Task ChangesTheStatusOfAThreadThatHasOne()
    {
        this._reader.Threads = [FileThread("file:src/cart.ts:5:77", "77")];
        this._writer.Capabilities = new PullRequestCommentCapabilities(PullRequestThreadStatuses.ResolveOrReopen);
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.SetStatusAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", PullRequestThreadStatuses.Fixed, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal(PullRequestThreadStatuses.Fixed, Assert.Single(this._writer.Statuses));
        this._audit.Received(1).PullRequestThreadStatusChanged(Arg.Any<PullRequestCommentAudit>(), PullRequestThreadStatuses.Fixed);
    }

    [Fact]
    public async Task RecordsTheRefusalOnTheStoredTokenWhenTheProviderRefusesIt()
    {
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.TokenRefused, "401", providerStatus: 401);
        var service = this.CommentService(Token(AllRepositoriesToken));

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.TokenRefused, outcome!.Refusal);
        await this._tokens.Received(1).RecordVerificationAsync(
            WriterId,
            AllRepositoriesToken,
            $"protected-{AllRepositoriesToken}",
            Arg.Is<PersonalScmVerificationResult>(result => result.Error == outcome.Message),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PassesTheAdviceOfAMissingPermissionAndTheWaitOfALimit()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));

        this._writer.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.TokenPermission, "Forgejo refused to post the comment with your token (HTTP 403). Use write:issue.",
            providerStatus: 403);
        var permission = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);
        this._writer.Failure = new PullRequestWriteException(PullRequestWriteFailure.Throttled, "429", TimeSpan.FromSeconds(40), providerStatus: 429);
        var throttled = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.TokenPermission, permission!.Refusal);
        Assert.Contains("write:issue", permission.Message, StringComparison.Ordinal);
        Assert.Equal(403, permission.ProviderStatus);
        Assert.Equal(PullRequestCommentRefusals.Throttled, throttled!.Refusal);
        Assert.Equal(TimeSpan.FromSeconds(40), throttled.RetryAfter);
        Assert.Contains("40 seconds", throttled.Message, StringComparison.Ordinal);
        await this._tokens.DidNotReceiveWithAnyArgs().RecordVerificationAsync(default, default, default!, default!, default);
    }

    [Fact]
    public async Task ReadsTheConversationAgainRightAfterAWrite()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));
        var before = await this.Service().GetStateAsync(ClientId, Identity, true, default);
        this._clock.Advance(TimeSpan.FromSeconds(1));

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        // The copy of the conversation was one second old, within the minute in which a read takes the copy, and within
        // the ten seconds in which a forced refresh is refused.
        Assert.Equal(2, this._reader.ConversationReads);
        Assert.Equal(1, this._reader.OverviewReads);
        Assert.NotNull(before);
        Assert.Equal(this._clock.GetUtcNow(), outcome!.State!.ThreadsReadAt);
    }

    [Fact]
    public async Task AnswersAConfirmedWriteAsWrittenWhenTheReadAfterwardsFails()
    {
        var service = this.CommentService(Token(AllRepositoriesToken));
        this._store.MarkStaleFailure = new InvalidOperationException("The copy store is not reachable.");

        var outcome = await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        Assert.True(outcome!.Succeeded);
        Assert.Equal("5001", outcome.Written!.CommentId);
        Assert.Null(outcome.State);
        Assert.Single(this._writer.Bodies);
        this._audit.Received(1).PullRequestCommentPosted(Arg.Any<PullRequestCommentAudit>());
    }

    [Fact]
    public async Task ReportsAThreadThatTheProviderDidNotFindWithoutCallingItDeleted()
    {
        this._reader.Threads = [FileThread("file:src/cart.ts:5:77", "77")];
        var service = this.CommentService(Token(AllRepositoriesToken));
        this._writer.Failure = new PullRequestWriteException(
            PullRequestWriteFailure.NotFound, "Forgejo did not find the target of the write.", providerStatus: 404);

        var outcome = await service.ReplyAsync(Writer, ClientId, Identity, "file:src/cart.ts:5:77", CommentText, default);

        Assert.Equal(PullRequestCommentRefusals.ThreadNotFound, outcome!.Refusal);
        Assert.Contains("did not find the thread with your token Forgejo work", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("reaches the repository", outcome.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("no longer exists", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordsNeitherTheTextNorTheToken()
    {
        var audits = new List<PullRequestCommentAudit>();
        this._audit.PullRequestCommentPosted(Arg.Do<PullRequestCommentAudit>(audits.Add));
        var service = this.CommentService(Token(AllRepositoriesToken));

        await service.PostAsync(Writer, ClientId, Identity, CommentText, default);

        var audit = Assert.Single(audits);
        Assert.DoesNotContain(CommentText, audit.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain($"token-{AllRepositoriesToken}", audit.ToString(), StringComparison.Ordinal);
        Assert.Equal("5001", audit.CommentId);
        Assert.Equal("comment-5001", audit.ProviderThreadId);
    }

    private static PersonalScmCredentialDto Token(
        Guid id,
        string host = Host,
        string scopePath = "acme",
        PersonalScmRepositorySelection selection = PersonalScmRepositorySelection.All,
        PersonalScmRepository? repository = null,
        DateTimeOffset? verifiedAt = null,
        string? error = null,
        ScmProvider provider = ScmProvider.Forgejo) =>
        new(
            id,
            provider,
            host,
            scopePath,
            "Forgejo work",
            "alice",
            selection,
            selection == PersonalScmRepositorySelection.Selected ? [repository ?? new PersonalScmRepository("17", "acme/shop", "shop")] : [],
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            verifiedAt ?? DateTimeOffset.UnixEpoch,
            error);

    private static PullRequestViewThread FileThread(string key, string providerThreadId) =>
        new(
            key,
            providerThreadId,
            PullRequestViewThreadKind.File,
            "src/cart.ts",
            5,
            "active",
            DateTimeOffset.UnixEpoch,
            [new PullRequestViewComment("77", "bob", "Bob", null, false, DateTimeOffset.UnixEpoch, null, "Rename this.")]);

    // Lists the pull request on GitLab in the project of a subgroup, as a client with an organization scope for the
    // subgroup lists it: the project coordinate is the path of the subgroup.
    private PullRequestIdentity ListOnGitLab(string subgroup, string projectId)
    {
        var source = new PullRequestIndexSource(
            Guid.NewGuid(), ClientId, ConnectionId, ScmProvider.GitLab, Host, Host, subgroup, projectId, subgroup, $"{subgroup}/shop", "shop",
            subgroup, $"{subgroup}/shop", null, null, DateTimeOffset.MaxValue, null, ScopeIds: [ScopeId]);
        var entry = this._listed.Entry! with { SourceId = source.Id };
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs([new PullRequestIndexMatch(source, entry)]);
        this._index.FindSourcesAsync(ClientId, projectId, Arg.Any<CancellationToken>()).Returns([source]);
        this._connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmConnectionDto(
                ConnectionId, ClientId, ScmProvider.GitLab, Host, ScmAuthenticationKind.PersonalAccessToken, null, null, "GitLab", true,
                "verified", null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        this._scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmScopeDto(
                ScopeId, ClientId, ConnectionId, "organization", subgroup, subgroup, "Platform", "verified", true, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        this._reader.Provider = ScmProvider.GitLab;
        this._writer.Provider = ScmProvider.GitLab;
        return new PullRequestIdentity(ScmProvider.GitLab, Host, projectId, 42);
    }

    private PullRequestCommentService CommentService(params PersonalScmCredentialDto[] tokens)
    {
        this._tokens.ListTargetsAsync(default, default).ReturnsForAnyArgs(new PersonalScmCredentialOptions(true, []));
        this._tokens.ListAsync(WriterId, Arg.Any<CancellationToken>()).Returns(tokens);
        foreach (var token in tokens)
        {
            this._tokens.GetAsync(WriterId, token.Id, Arg.Any<CancellationToken>())
                .Returns(new StoredPersonalScmCredential(WriterId, token, $"protected-{token.Id}"));
            this._protection.Unprotect($"protected-{token.Id}", PersonalScmCredentialService.ProtectionPurpose(WriterId)).Returns($"token-{token.Id}");
        }

        var content = this.Service();
        return new PullRequestCommentService(
            content,
            new PullRequestWriteAccess(content, this._tokens, this._protection, this._registry),
            [this._writer],
            this._audit,
            NullLogger<PullRequestCommentService>.Instance);
    }

    // Records the writes and answers them, or fails with the given exception.
    private sealed class RecordingWriter : IPullRequestCommentWriter
    {
        public List<string> Tokens { get; } = [];

        public List<string> Bodies { get; } = [];

        public List<PullRequestViewThread> Threads { get; } = [];

        public List<string> Statuses { get; } = [];

        public List<PullRequestLineAnchor> Anchors { get; } = [];

        // The comments of the edits with their new text, and the deleted comments, as the writer received them.
        public List<(PullRequestViewComment Comment, string Body)> Edits { get; } = [];

        public List<PullRequestViewComment> Deletions { get; } = [];

        // Runs after an edit or a deletion, so a test can change the conversation that ProPR reads afterwards.
        public Action? AfterChange { get; set; }

        // The answer to a comment on lines; GitHub and Forgejo return no thread key.
        public PullRequestCommentWritten LineWritten { get; set; } = new("6001", null);

        public PullRequestWriteException? Failure { get; set; }

        public ScmProvider Provider { get; set; } = ScmProvider.Forgejo;

        public PullRequestCommentCapabilities Capabilities { get; set; } = new([], "No status.");

        public Task<PullRequestCommentWritten> PostGeneralAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            string body,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Bodies.Add(body);
            return Task.FromResult(new PullRequestCommentWritten("5001", "comment-5001"));
        }

        public Task<PullRequestCommentWritten> PostFileThreadAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestLineAnchor anchor,
            string body,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Anchors.Add(anchor);
            this.Bodies.Add(body);
            return Task.FromResult(this.LineWritten);
        }

        public Task<PullRequestCommentWritten> ReplyAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestViewThread thread,
            string body,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Threads.Add(thread);
            this.Bodies.Add(body);
            return Task.FromResult(new PullRequestCommentWritten("5002", thread.ThreadId));
        }

        public Task SetStatusAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestViewThread thread,
            string status,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Threads.Add(thread);
            this.Statuses.Add(status);
            return Task.CompletedTask;
        }

        public Task EditAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestViewThread thread,
            PullRequestViewComment comment,
            string body,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Threads.Add(thread);
            this.Edits.Add((comment, body));
            this.AfterChange?.Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(
            PullRequestViewTarget target,
            ProviderWriteCredential credential,
            PullRequestViewThread thread,
            PullRequestViewComment comment,
            CancellationToken ct)
        {
            this.Record(credential);
            this.Threads.Add(thread);
            this.Deletions.Add(comment);
            this.AfterChange?.Invoke();
            return Task.CompletedTask;
        }

        private void Record(ProviderWriteCredential credential)
        {
            this.Tokens.Add(credential.Token);
            if (this.Failure is { } failure)
            {
                throw failure;
            }
        }
    }
}
