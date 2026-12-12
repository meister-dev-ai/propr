// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Providers.Identity;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestView;

/// <summary>
///     The content service of the PR view reads a pull request live through a covering client, keeps the read in the
///     temporary copy for one minute, limits forced refreshes, stores nothing with an idle time of zero and falls back to
///     the retained threads when it cannot read live. It keeps a file list and its diffs until the pull request has a new
///     revision. The copy store is an in-memory store with the rules of the PostgreSQL store, and the reader counts its
///     reads.
/// </summary>
public sealed partial class PullRequestViewContentServiceTests
{
    private const string Host = "https://git.example.com";

    private static readonly Guid ClientId = Guid.Parse("0a0a0a0a-0000-4000-8000-000000000001");
    private static readonly Guid ConnectionId = Guid.Parse("0c0c0c0c-0000-4000-8000-000000000003");
    private static readonly Guid ScopeId = Guid.Parse("0d0d0d0d-0000-4000-8000-000000000004");
    private static readonly Guid JobId = Guid.Parse("0e0e0e0e-0000-4000-8000-000000000005");

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly IPullRequestIndexStore _index = Substitute.For<IPullRequestIndexStore>();
    private readonly IPullRequestViewReviewReader _reviews = Substitute.For<IPullRequestViewReviewReader>();
    private readonly IClientAdminService _clients = Substitute.For<IClientAdminService>();
    private readonly IClientScmConnectionRepository _connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IClientScmScopeRepository _scopes = Substitute.For<IClientScmScopeRepository>();
    private readonly ICrawlConfigurationRepository _crawl = Substitute.For<ICrawlConfigurationRepository>();
    private readonly IWebhookConfigurationRepository _webhooks = Substitute.For<IWebhookConfigurationRepository>();
    private readonly IThreadMemoryRepository _memories = Substitute.For<IThreadMemoryRepository>();
    private readonly IPostedCommentOriginStore _origins = Substitute.For<IPostedCommentOriginStore>();
    private readonly IReviewArchiveStore _archive = Substitute.For<IReviewArchiveStore>();
    private readonly IClientRegistry _registry = Substitute.For<IClientRegistry>();
    private readonly RecordingReader _reader = new();
    private readonly MemoryCopyStore _store;
    private readonly PullRequestIndexMatch _listed;

    public PullRequestViewContentServiceTests()
    {
        this._store = new MemoryCopyStore(this._clock);
        var source = new PullRequestIndexSource(
            Guid.NewGuid(), ClientId, ConnectionId, ScmProvider.Forgejo, Host, Host, "acme", "acme/shop", "acme", "acme/shop", "shop", "acme",
            "acme/shop", null, null, DateTimeOffset.MaxValue, null, ScopeIds: [ScopeId]);
        var entry = new PullRequestIndexEntry(
            source.Id,
            new PullRequestIndexItem(
                42, "42", "Title from the index", CodeReviewState.Open, new PullRequestIndexPerson("bob", "Bob"), DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, null, "feature/discount-codes", "main", "index-head", null, $"{Host}/acme/shop/pulls/42", null),
            PullRequestBuildStatus.None,
            [],
            null,
            null);
        this._clients.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns([new ClientDto(ClientId, "Alpha", true, DateTimeOffset.UnixEpoch, CommentResolutionBehavior.Silent, null, null, null, true)]);
        this._listed = new PullRequestIndexMatch(source, entry);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default).ReturnsForAnyArgs([this._listed]);
        this._index.FindSourcesAsync(ClientId, "acme/shop", Arg.Any<CancellationToken>()).Returns([source]);
        this._reviews.GetLatestJobsAsync(default!, default!, default).ReturnsForAnyArgs([]);
        this._reviews.ReadJobCoordinatesAsync(default, default!, default).ReturnsForAnyArgs([]);
        this._reviews.ReadWatermarkAsync(default, default!, default, default).ReturnsForAnyArgs((PrReviewWatermark?)null);
        this._reviews.ReadReviewActivityAsync(default, default!, default, default).ReturnsForAnyArgs(PullRequestReviewActivity.None);
        this._reviews.ReadReviewedHeadsAsync(default, default!, default).ReturnsForAnyArgs([]);
        this._crawl.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        this._webhooks.GetByClientIdsAsync(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        this._connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmConnectionDto(
                ConnectionId, ClientId, ScmProvider.Forgejo, Host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Forgejo", true,
                "verified", null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
        this._scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns(
        [
            new ClientScmScopeDto(
                ScopeId, ClientId, ConnectionId, "organization", "acme", "acme", "Acme", "verified", true, null, null, DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch),
        ]);
        this._origins.GetOriginsForProviderSourceAsync(default, default!, default, default, default!, default)
            .ReturnsForAnyArgs(new PostedCommentOriginSourceSnapshot([], []));
        this._archive.GetThreadsForPullRequestAsync(default, default!, default!, default, default).ReturnsForAnyArgs([]);
    }

    private const string ReviewedHead = "1111111111111111111111111111111111111111";

    private static PullRequestIdentity Identity { get; } = new(ScmProvider.Forgejo, Host, "acme/shop", 42);

    [Fact]
    public async Task ReadsTheProviderAgainOnlyWhenTheCopyIsOlderThanOneMinute()
    {
        var service = this.Service();

        var first = await service.GetThreadsAsync(ClientId, Identity, default);
        this._clock.Advance(TimeSpan.FromSeconds(59));
        var second = await service.GetThreadsAsync(ClientId, Identity, default);
        this._clock.Advance(TimeSpan.FromSeconds(2));
        var third = await service.GetThreadsAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, second!.Source);
        Assert.Equal("Looks good.", Assert.Single(second.Threads).Comments[0].Body);
        Assert.Equal(PullRequestViewContentSource.Live, third!.Source);
        Assert.Equal(2, this._reader.ConversationReads);
    }

    [Fact]
    public async Task AcceptsOneForcedRefreshPerTenSecondsAndCopy()
    {
        var service = this.Service();
        await service.GetThreadsAsync(ClientId, Identity, default);

        this._clock.Advance(TimeSpan.FromSeconds(1));
        var accepted = await service.RefreshAsync(ClientId, Identity, default);
        this._clock.Advance(TimeSpan.FromSeconds(5));
        var refused = await service.RefreshAsync(ClientId, Identity, default);
        this._clock.Advance(TimeSpan.FromSeconds(6));
        var again = await service.RefreshAsync(ClientId, Identity, default);

        Assert.NotNull(accepted!.State);
        Assert.Equal(PullRequestViewContentSource.Live, accepted.State.Source);
        Assert.Null(refused!.State);
        Assert.Equal(PullRequestViewCopyOptions.RefreshInterval, refused.RetryAfter);
        Assert.NotNull(again!.State);
        Assert.Equal(3, this._reader.ConversationReads);
        Assert.Equal(2, this._reader.OverviewReads);
    }

    // A part above the size limits keeps its read time and summary without content, so every request for the content
    // reads the provider, while the state still comes from the copy.
    [Fact]
    public async Task ReadsContentAboveTheSizeLimitsLiveOnEveryRequest()
    {
        this._store.ForceTooLarge = true;
        var service = this.Service();

        var first = await service.GetThreadsAsync(ClientId, Identity, default);
        var second = await service.GetThreadsAsync(ClientId, Identity, default);
        var state = await service.GetStateAsync(ClientId, Identity, readProvider: true, default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Live, second!.Source);
        Assert.Equal(2, this._reader.ConversationReads);
        Assert.Equal(1, state!.Threads!.ThreadCount);
    }

    [Theory]
    [InlineData(PullRequestViewCopyParts.Threads, PullRequestViewCopyOptions.MaxCopyBytes, 0, true)]
    [InlineData(PullRequestViewCopyParts.Threads, PullRequestViewCopyOptions.MaxCopyBytes, 1, false)]
    [InlineData(PullRequestViewCopyParts.Diff, PullRequestViewCopyOptions.MaxDiffBytes, 0, true)]
    [InlineData(PullRequestViewCopyParts.Diff, PullRequestViewCopyOptions.MaxDiffBytes + 1, 0, false)]
    [InlineData(PullRequestViewCopyParts.Overview, 1024, PullRequestViewCopyOptions.MaxCopyBytes - 1024, true)]
    public void StoresAPartOnlyWithinTheLimitsOfTheCopyAndOfADiff(string kind, long size, long storedElsewhere, bool fits)
    {
        Assert.Equal(fits, PullRequestViewCopyOptions.Fits(kind, size, storedElsewhere));
    }

    [Fact]
    public async Task StoresNothingAndReadsTheProviderOnEveryRequest_WithAnIdleTimeOfZero()
    {
        var store = Substitute.For<IPullRequestViewCopyStore>();
        var service = this.Service(TimeSpan.Zero, store);

        await service.GetThreadsAsync(ClientId, Identity, default);
        await service.GetThreadsAsync(ClientId, Identity, default);
        var refresh = await service.RefreshAsync(ClientId, Identity, default);

        Assert.Equal(3, this._reader.ConversationReads);
        Assert.NotNull(refresh!.State);
        Assert.Empty(store.ReceivedCalls());
    }

    // The provider read succeeded, but the copy could not store the part. The lease is released at once, so the next
    // request reads the provider without waiting for the lease to expire. A failed release does not replace the
    // exception of the completion.
    [Fact]
    public async Task ReleasesTheLease_WhenTheCompletionFails_AndThrowsTheExceptionOfTheCompletion()
    {
        var leaseOwner = Guid.NewGuid();
        var store = Substitute.For<IPullRequestViewCopyStore>();
        store.ClaimAsync(default!, default!, default, default, default).ReturnsForAnyArgs(
            new PullRequestViewCopyClaim(PullRequestViewCopyClaimOutcome.Leased, leaseOwner, null, false, null, PullRequestViewCopySummary.Empty));
        store.CompleteAsync(default!, default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("The copy could not be stored."));
        store.ReleaseAsync(default!, default, default).ThrowsAsyncForAnyArgs(new TimeoutException("The release timed out."));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => this.Service(store: store).GetThreadsAsync(ClientId, Identity, default));

        Assert.Equal("The copy could not be stored.", exception.Message);
        Assert.Equal(1, this._reader.ConversationReads);
        await store.Received(1).ReleaseAsync(Arg.Any<PullRequestViewCopyKey>(), leaseOwner, CancellationToken.None);
    }

    // The client also has a connection on another host, where a repository with the same identifier holds a pull request
    // with the same number. The fallback reads only what the connection on the host of the pull request retained.
    [Fact]
    public async Task FallsBackToTheRetainedThreadsOfTheSameHost_WhenTheProviderFails()
    {
        var otherHost = Guid.Parse("0c0c0c0c-0000-4000-8000-000000000009");
        this._connections.GetByClientIdAsync(ClientId, Arg.Any<CancellationToken>()).Returns(
        [
            Connection(ConnectionId, Host),
            Connection(otherHost, "https://git.other.example"),
        ]);
        this._reader.Failure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The provider failed.");
        var retainedAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        this._archive.GetThreadsForPullRequestAsync(
                ClientId, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { ConnectionId })), "acme/shop", 42,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new RetainedThreadView(
                    "7", "src/Discount.cs", 12, "Active", retainedAt,
                    [new RetainedCommentView("70", "propr-bot", true, retainedAt.AddHours(-1), "Check the rounding.", JobId)]),
            ]);

        var threads = await this.Service().GetThreadsAsync(ClientId, Identity, default);

        await this._archive.DidNotReceive().GetThreadsForPullRequestAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await this._archive.DidNotReceive().GetThreadsForPullRequestAsync(
            Arg.Any<Guid>(), Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(otherHost)), Arg.Any<string>(), Arg.Any<long>(),
            Arg.Any<CancellationToken>());

        Assert.Equal(PullRequestViewContentSource.Retained, threads!.Source);
        Assert.Equal(PullRequestViewLiveFailure.Failed, threads.LiveFailure);
        Assert.Equal(retainedAt, threads.ReadAt);
        var comment = Assert.Single(Assert.Single(threads.Threads).Comments);
        Assert.True(comment.IsAiAuthored);
        Assert.Equal(JobId, comment.OriginatingJobId);
        Assert.Equal(0, this._store.StoredParts);
    }

    [Fact]
    public async Task ReadsNoLiveDataAndServesNoCopy_ForAClientThatDoesNotCoverTheRepository()
    {
        var service = this.Service();
        await service.GetThreadsAsync(ClientId, Identity, default);
        this._scopes.GetByConnectionIdAsync(ClientId, ConnectionId, Arg.Any<CancellationToken>()).Returns([]);

        var threads = await service.GetThreadsAsync(ClientId, Identity, default);
        var overview = await service.GetOverviewAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewContentSource.Unavailable, threads!.Source);
        Assert.Equal(PullRequestViewLiveFailure.NotCovered, threads.LiveFailure);
        Assert.Empty(threads.Threads);
        Assert.Equal(PullRequestViewContentSource.Retained, overview!.Source);
        Assert.Null(overview.Live);
        Assert.Equal("Title from the index", overview.Overview.Title);
        Assert.Equal(1, this._reader.ConversationReads);
        Assert.Equal(0, this._reader.OverviewReads);
    }

    // Only the records of jobs on the provider source of the pull request count. A record whose source cannot be
    // established, such as one of a job on another host with the same repository identifier and number, is left out.
    [Fact]
    public async Task HandsTheProvenanceOfPostedCommentsOnTheSameProviderSourceToTheReader()
    {
        var source = ProviderSourceIdentity.FromReviewSource(
            ScmProvider.Forgejo, Host, MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry.GetSourceIdentityPolicy(ScmProvider.Forgejo)).Value;
        this._origins.GetOriginsForProviderSourceAsync(ClientId, "acme/shop", 42, ScmProvider.Forgejo, source, Arg.Any<CancellationToken>())
            .Returns(new PostedCommentOriginSourceSnapshot([new PostedCommentOriginRow(null, "1001", JobId)], []));
        var unverifiable = Guid.Parse("0f0f0f0f-0000-4000-8000-000000000077");
        var otherSource = ProviderSourceIdentity.FromReviewSource(
            ScmProvider.Forgejo, "https://git.other.example",
            MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry.GetSourceIdentityPolicy(ScmProvider.Forgejo)).Value;
        this._origins.GetOriginsForProviderSourceAsync(ClientId, "acme/shop", 42, ScmProvider.Forgejo, otherSource, Arg.Any<CancellationToken>())
            .Returns(new PostedCommentOriginSourceSnapshot([new PostedCommentOriginRow(null, "1001", unverifiable)], []));

        var threads = await this.Service().GetThreadsAsync(ClientId, Identity, default);

        var comment = Assert.Single(Assert.Single(threads!.Threads).Comments);
        Assert.Equal(JobId, comment.OriginatingJobId);
        await this._origins.DidNotReceiveWithAnyArgs().GetJobIdsForPullRequestAsync(default, default!, default, default);
    }

    [Fact]
    public async Task LeavesOutProvenanceWhoseSourceCannotBeEstablished()
    {
        this._origins.GetOriginsForProviderSourceAsync(default, default!, default, default, default!, default)
            .ReturnsForAnyArgs(new PostedCommentOriginSourceSnapshot([], [new PostedCommentOriginRow(null, "1001", JobId)]));

        var threads = await this.Service().GetThreadsAsync(ClientId, Identity, default);

        var comment = Assert.Single(Assert.Single(threads!.Threads).Comments);
        Assert.Null(comment.OriginatingJobId);
        Assert.False(comment.IsAiAuthored);
    }

    // A platform administrator without a grant polls the state of the copy as it is, and ProPR reads no provider.
    [Fact]
    public async Task ReturnsTheStateOfTheCopyWithoutAProviderRead_WhenTheCallerMayNotReadContent()
    {
        var service = this.Service();
        var empty = await service.GetStateAsync(ClientId, Identity, readProvider: false, default);
        await service.GetThreadsAsync(ClientId, Identity, default);
        this._clock.Advance(TimeSpan.FromMinutes(5));
        var stored = await service.GetStateAsync(ClientId, Identity, readProvider: false, default);

        Assert.Equal(PullRequestViewContentSource.Unavailable, empty!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, stored!.Source);
        Assert.Equal(1, stored.Threads!.CommentCount);
        Assert.Equal(1, this._reader.ConversationReads);
        Assert.Equal(0, this._reader.OverviewReads);
    }

    [Fact]
    public async Task ReturnsTheLiveOverviewWithDescriptionAndLinkedItems()
    {
        var overview = await this.Service().GetOverviewAsync(ClientId, Identity, default);

        Assert.Equal(PullRequestViewContentSource.Live, overview!.Source);
        Assert.Equal("Adds discount codes. Fixes #3.", overview.Live!.Description);
        Assert.Equal("open", Assert.Single(overview.Live.LinkedItems).State);
    }

    // A request whose lease another request took over during its provider read returns the part of the current holder,
    // which the copy holds, and not its own older read.
    [Fact]
    public async Task ReturnsThePartOfTheCurrentLeaseHolder_WhenTheLeaseWasLostDuringTheRead()
    {
        var service = this.Service();
        this._reader.BeforeConversation = async read =>
        {
            if (read == 1)
            {
                this._clock.Advance(PullRequestViewCopyOptions.LeaseDuration + TimeSpan.FromSeconds(1));
                await service.GetThreadsAsync(ClientId, Identity, default);
            }
        };

        var first = await service.GetThreadsAsync(ClientId, Identity, default);

        Assert.Equal(2, this._reader.ConversationReads);
        Assert.Equal(PullRequestViewContentSource.Copy, first!.Source);
        Assert.Equal("Read 2", Assert.Single(first.Threads).Comments[0].Body);
    }

    // The stamp of the state changes when only the title changes, so a polling view learns about an edit of the overview.
    [Fact]
    public async Task ChangesTheStateStamp_WhenOnlyTheOverviewChanges()
    {
        var service = this.Service();
        var before = await service.GetStateAsync(ClientId, Identity, readProvider: true, default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        this._reader.Title = "Add discount codes and vouchers";
        var after = await service.GetStateAsync(ClientId, Identity, readProvider: true, default);
        var stored = await service.GetStateAsync(ClientId, Identity, readProvider: false, default);

        Assert.Equal(before!.Threads!.Stamp, after!.Threads!.Stamp);
        Assert.Equal(before.Revision, after.Revision);
        Assert.NotEqual(before.Stamp, after.Stamp);
        Assert.Equal(after.Stamp, stored!.Stamp);
    }

    // The stamp also changes when only a value of the pull request list changes, such as the build status, so a polling
    // view learns about it. This holds for the state of the copy and for an unavailable state as well.
    [Fact]
    public async Task ChangesTheStateStamp_WhenOnlyAValueOfThePullRequestListChanges()
    {
        var service = this.Service();
        var before = await service.GetStateAsync(ClientId, Identity, readProvider: true, default);
        var storedBefore = await service.GetStateAsync(ClientId, Identity, readProvider: false, default);
        this._index.FindPullRequestAsync(default!, default, default!, default!, default, default)
            .ReturnsForAnyArgs([this._listed with { Entry = this._listed.Entry! with { BuildStatus = PullRequestBuildStatus.Pending } }]);

        var after = await service.GetStateAsync(ClientId, Identity, readProvider: true, default);
        var storedAfter = await service.GetStateAsync(ClientId, Identity, readProvider: false, default);

        Assert.Equal(1, this._reader.OverviewReads);
        Assert.Equal(before!.Threads!.Stamp, after!.Threads!.Stamp);
        Assert.Equal(before.OverviewStamp, after.OverviewStamp);
        Assert.NotEqual(before.Stamp, after.Stamp);
        Assert.NotEqual(storedBefore!.Stamp, storedAfter!.Stamp);
    }

    [Fact]
    public void WritesTheViewTimeWithinHalfTheIdleTime_AndPurgesAfterTheIdleTimeAndTheInterval()
    {
        var oneMinute = new PullRequestViewCopyOptions { IdleTime = TimeSpan.FromMinutes(1) };
        var fifteen = new PullRequestViewCopyOptions { IdleTime = TimeSpan.FromMinutes(15) };
        var now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(30), oneMinute.ViewedWriteInterval);
        Assert.Equal(now.AddSeconds(-90), oneMinute.IdleBefore(now));
        Assert.Equal(PullRequestViewCopyOptions.MaxViewedWriteInterval, fifteen.ViewedWriteInterval);
        Assert.Equal(now, new PullRequestViewCopyOptions { IdleTime = TimeSpan.Zero }.IdleBefore(now));
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(0, 0)]
    [InlineData(1440, 1440)]
    [InlineData(-1, 15)]
    [InlineData(1441, 15)]
    public void AcceptsAnIdleTimeFromZeroTo1440Minutes(int? configured, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), PullRequestViewCopyOptions.IdleTimeFor(configured));
    }

    // The file list belongs to its revision and does not become stale with time. After one minute the overview is read
    // again, finds the same revision, and the copy answers the file list.
    [Fact]
    public async Task KeepsTheFileListOfARevisionInTheCopy()
    {
        var service = this.Service();

        var first = await service.GetFilesAsync(null, ClientId, Identity, null, default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        var second = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, second!.Source);
        Assert.Equal(new PullRequestViewRevision("head", "base"), second.Revision);
        var renamed = Assert.Single(second.Files, file => file.ChangeType == ChangeType.Rename);
        Assert.Equal("src/prices.ts", renamed.OriginalPath);
        Assert.Equal(1, this._reader.ChangesReads);
        Assert.Equal(2, this._reader.OverviewReads);
    }

    // GitHub and GitLab list the diff of every file with the file list, so a diff request needs no second provider read.
    [Fact]
    public async Task AnswersADiffFromTheFileList_WhenTheListingHeldTheDiffs()
    {
        this._reader.ListsDiffs = true;
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        var diff = await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "src/cart.ts", null, default);

        Assert.Equal(PullRequestViewChangesOutcome.Answered, diff!.Outcome);
        Assert.Equal(PullRequestViewContentSource.Copy, diff.Source);
        Assert.Equal(this._reader.DiffBody, diff.Diff!.UnifiedDiff);
        Assert.Equal(1, this._reader.ChangesReads);
        Assert.Equal(0, this._reader.FileDiffReads);
    }

    // Azure DevOps and Forgejo list no diffs, so ProPR reads the diff of a file when it is requested and keeps it.
    [Fact]
    public async Task ReadsADiffOnRequestAndKeepsIt_WhenTheListingHeldNoDiffs()
    {
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        var first = await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "src/pricing.ts", null, default);
        var second = await service.GetFileDiffAsync(null, ClientId, Identity, files.Revision.Key, "src/pricing.ts", null, default);

        Assert.Equal(PullRequestViewContentSource.Live, first!.Source);
        Assert.Equal(PullRequestViewContentSource.Copy, second!.Source);
        Assert.Equal("src/prices.ts", second.Diff!.OriginalPath);
        Assert.Equal(1, this._reader.FileDiffReads);
    }

    [Fact]
    public async Task ReadsADiffAboveTwoMebibytesLiveOnEveryRequest()
    {
        this._reader.DiffBody = new string('+', (int)PullRequestViewCopyOptions.MaxDiffBytes + 1);
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "src/cart.ts", null, default);
        var second = await service.GetFileDiffAsync(null, ClientId, Identity, files.Revision.Key, "src/cart.ts", null, default);

        Assert.Equal(PullRequestViewContentSource.Live, second!.Source);
        Assert.Equal(2, this._reader.FileDiffReads);
    }

    // A push after the file list was read gives the pull request a new revision. The diff request of the earlier revision
    // receives the current revision, and the copy no longer holds the file list and the diffs of the earlier one.
    [Fact]
    public async Task AnswersRevisionChanged_AndDeletesTheEarlierRevision_WhenTheHeadChanges()
    {
        this._reader.ListsDiffs = true;
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);
        this._clock.Advance(PullRequestViewCopyOptions.FreshFor + TimeSpan.FromSeconds(1));
        this._reader.Head = "new-head";

        var diff = await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "src/cart.ts", null, default);
        var again = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        Assert.Equal(PullRequestViewChangesOutcome.RevisionChanged, diff!.Outcome);
        Assert.Equal("new-head", diff.Revision.HeadSha);
        Assert.Null(diff.Diff);
        Assert.Equal(PullRequestViewContentSource.Live, again!.Source);
        Assert.Equal("new-head", again.Revision.HeadSha);
        Assert.DoesNotContain(this._store.Parts, part => part.RevisionKey == files.Revision.Key);
    }

    // A push arrived between the overview read and the file listing. The file list is stored under its own revision and
    // deletes the stored overview of the earlier revision, so the next request reads the overview again within the
    // minute, and a diff request of the earlier revision receives the new one.
    [Fact]
    public async Task StoresTheFileListUnderItsOwnRevision_WhenItFindsANewerRevisionThanTheOverview()
    {
        this._reader.ListingHead = "pushed-head";
        var service = this.Service();

        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);
        var stored = this._store.Parts.ToList();
        this._reader.Head = "pushed-head";
        var diff = await service.GetFileDiffAsync(null, ClientId, Identity, new PullRequestViewRevision("head", "base").Key, "src/cart.ts", null, default);

        Assert.Equal("pushed-head", files!.Revision.HeadSha);
        Assert.DoesNotContain(stored, part => part.Kind == PullRequestViewCopyParts.Overview);
        Assert.Equal(PullRequestViewChangesOutcome.RevisionChanged, diff!.Outcome);
        Assert.Equal("pushed-head", diff.Revision.HeadSha);
        Assert.Equal(2, this._reader.OverviewReads);
        Assert.Equal(1, this._reader.ChangesReads);
    }

    [Fact]
    public async Task AnswersFileNotChanged_ForAPathOutsideTheFileList()
    {
        var service = this.Service();
        var files = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        var diff = await service.GetFileDiffAsync(null, ClientId, Identity, files!.Revision.Key, "README.md", null, default);

        Assert.Equal(PullRequestViewChangesOutcome.FileNotChanged, diff!.Outcome);
        Assert.Equal(0, this._reader.FileDiffReads);
    }

    // A comparison names the head commit of a completed ProPR review of the pull request in the client or a revision of the
    // pull request. A commit that is neither is refused without a read of the changes, and a known one reaches the reader
    // and is stored apart from the full file list.
    [Fact]
    public async Task ComparesOnlyWithTheHeadOfACompletedReviewOfTheClient()
    {
        this._reviews.ReadReviewedHeadsAsync(ClientId, Identity, Arg.Any<CancellationToken>())
            .Returns([ReviewedHead, "2222222222222222222222222222222222222222"]);
        var service = this.Service();

        var unknown = await service.GetFilesAsync(null, ClientId, Identity, "3333333333333333333333333333333333333333", default);
        var unknownDiff = await service.GetFileDiffAsync(
            null, ClientId, Identity, "head:base:", "src/cart.ts", "3333333333333333333333333333333333333333", default);
        var full = await service.GetFilesAsync(null, ClientId, Identity, null, default);
        var compared = await service.GetFilesAsync(null, ClientId, Identity, ReviewedHead, default);

        Assert.Equal(PullRequestViewChangesOutcome.UnknownComparison, unknown!.Outcome);
        Assert.Equal(PullRequestViewChangesOutcome.UnknownComparison, unknownDiff!.Outcome);
        Assert.Equal(ReviewedHead, full!.LastReviewedHeadSha);
        Assert.Equal(PullRequestViewContentSource.Live, compared!.Source);
        Assert.Equal(ReviewedHead, compared.CompareTo);
        Assert.Equal(ReviewedHead, this._reader.LastComparison);
        Assert.Equal(2, this._reader.ChangesReads);
    }

    // A reader writes its messages for the operator, such as that GitLab returned only part of the changes, so the
    // message is returned. The message of any other exception can hold provider text and is not returned.
    [Fact]
    public async Task ReturnsTheMessageOfAFailedReadOfTheReaderOnly()
    {
        var service = this.Service();
        this._reader.ChangesFailure = new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab returned only part of the changes.");
        var reported = await service.GetFilesAsync(null, ClientId, Identity, null, default);
        this._reader.ChangesFailure = new InvalidOperationException("Response body of the host.");
        var hidden = await service.GetFilesAsync(null, ClientId, Identity, null, default);

        Assert.Equal(PullRequestViewLiveFailure.Failed, reported!.LiveFailure);
        Assert.Equal("GitLab returned only part of the changes.", reported.LiveFailureMessage);
        Assert.Empty(reported.Files);
        Assert.Equal(PullRequestViewLiveFailure.Failed, hidden!.LiveFailure);
        Assert.Null(hidden.LiveFailureMessage);
    }

    private static ClientScmConnectionDto Connection(Guid id, string host) =>
        new(
            id, ClientId, ScmProvider.Forgejo, host, ScmAuthenticationKind.PersonalAccessToken, null, null, "Forgejo", true, "verified", null, null,
            null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private PullRequestViewContentService Service(
        TimeSpan? idleTime = null,
        IPullRequestViewCopyStore? store = null,
        IPullRequestReviewMarkStore? marks = null,
        IEnumerable<IPullRequestReadinessReader>? readinessReaders = null)
    {
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        var coverage = new PullRequestCoverageResolver(this._crawl, this._webhooks, registry, this._index, this._connections, this._scopes);
        var views = new PullRequestViewService(this._index, this._reviews, this._clients, coverage, this._memories);
        var options = Microsoft.Extensions.Options.Options.Create(new PullRequestViewCopyOptions { IdleTime = idleTime ?? TimeSpan.FromMinutes(15) });
        return new PullRequestViewContentService(
            views,
            store ?? this._store,
            [this._reader],
            this._connections,
            coverage,
            registry,
            options,
            this._clock,
            NullLogger<PullRequestViewContentService>.Instance,
            this._origins,
            this._archive,
            marks,
            readinessReaders);
    }

    private sealed partial class RecordingReader : IPullRequestViewReader
    {
        public int OverviewReads { get; private set; }

        public int ConversationReads { get; private set; }

        public int ChangesReads { get; private set; }

        public int FileDiffReads { get; private set; }

        public string? LastComparison { get; private set; }

        public int RevisionsReads { get; private set; }

        // The revisions that the revision list holds, newest first.
        public List<string> Revisions { get; } = ["head"];

        // The files of a comparison with the given commit; a comparison that is not listed here holds the files of the
        // whole pull request.
        public Dictionary<string, List<PullRequestViewChangedFile>> Comparisons { get; } = new(StringComparer.Ordinal);

        // The diff versions of the files of the whole pull request, by path; a file that is not listed here has none.
        public Dictionary<string, string> DiffVersions { get; } = new(StringComparer.Ordinal);

        // The commits of the comparisons that the reader listed, in the order of the reads.
        public List<string> ComparedWith { get; } = [];

        public PullRequestViewReadException? Failure { get; set; }

        // Thrown by the reads of the changes and of a diff only.
        public Exception? ChangesFailure { get; set; }

        public string Head { get; set; } = "head";

        // The head commit that the file listing finds, when a push arrived after the overview read.
        public string? ListingHead { get; set; }

        // Whether the file listing holds the diffs, as on GitHub and GitLab.
        public bool ListsDiffs { get; set; }

        public string DiffBody { get; set; } = "@@ -1 +1 @@\n-const rate = 0.1;\n+const rate = 0.15;\n";

        public string Title { get; set; } = "Add discount codes";

        public string Description { get; set; } = "Adds discount codes. Fixes #3.";

        // The state of the overview, as the provider reports it now.
        public CodeReviewState State { get; set; } = CodeReviewState.Open;

        // Runs at the start of the given conversation read, from 1.
        public Func<int, Task>? BeforeConversation { get; set; }

        // The threads of the conversation, in place of the one general comment of the default conversation.
        public List<PullRequestViewThread>? Threads { get; set; }

        public ScmProvider Provider { get; set; } = ScmProvider.Forgejo;

        public Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct)
        {
            this.OverviewReads++;
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            Assert.Equal(ConnectionId, target.ConnectionId);
            return Task.FromResult(
                new PullRequestViewLiveOverview(
                    this.Title,
                    this.Description,
                    this.State,
                    new PullRequestIndexPerson("bob", "Bob"),
                    "feature/discount-codes",
                    "main",
                    $"{Host}/acme/shop/pulls/42",
                    new PullRequestViewRevision(this.Head, "base"),
                    [new PullRequestViewLinkedItem("3", "Issue", "Discount codes", "open", $"{Host}/acme/shop/issues/3")]));
        }

        public async Task<PullRequestViewConversation> ReadConversationAsync(
            PullRequestViewTarget target,
            ThreadOwnershipResolver ownership,
            CancellationToken ct)
        {
            var read = ++this.ConversationReads;
            if (this.BeforeConversation is { } before)
            {
                await before(read);
            }

            if (this.Failure is { } failure)
            {
                throw failure;
            }

            if (this.Threads is { } conversation)
            {
                return PullRequestViewOwnership.Mark(conversation, ownership);
            }

            var body = this.BeforeConversation is null ? "Looks good." : $"Read {read}";

            var threads = new List<PullRequestViewThread>
            {
                new(
                    "comment-1001",
                    null,
                    PullRequestViewThreadKind.General,
                    null,
                    null,
                    null,
                    DateTimeOffset.UnixEpoch,
                    [new PullRequestViewComment("1001", "alice", "Alice", null, false, DateTimeOffset.UnixEpoch, null, body)]),
            };
            return PullRequestViewOwnership.Mark(threads, ownership);
        }

        public Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct)
        {
            this.ChangesReads++;
            this.LastComparison = compareTo;
            if (this.ChangesFailure is { } failure)
            {
                throw failure;
            }

            if (compareTo is not null)
            {
                this.ComparedWith.Add(compareTo);
            }

            var files = compareTo is not null && this.Comparisons.TryGetValue(compareTo, out var compared)
                ? compared
                : new List<PullRequestViewChangedFile>
                    {
                        new("src/cart.ts", null, ChangeType.Edit, 1, 1),
                        new("src/discounts.ts", null, ChangeType.Add, 20, 0),
                        new("src/pricing.ts", "src/prices.ts", ChangeType.Rename, 0, 0),
                    }
                    .Select(file => compareTo is null && this.DiffVersions.TryGetValue(file.Path, out var version) ? file with { DiffVersion = version } : file)
                    .ToList();
            return Task.FromResult(
                new PullRequestViewChanges(
                    new PullRequestViewRevision(this.ListingHead ?? this.Head, "base"),
                    files,
                    this.ListsDiffs ? files.Select(this.Diff).ToList() : []));
        }

        public Task<PullRequestViewFileDiff> ReadFileDiffAsync(
            PullRequestViewTarget target,
            PullRequestViewRevision revision,
            PullRequestViewChangedFile file,
            string? compareTo,
            CancellationToken ct)
        {
            this.FileDiffReads++;
            if (this.ChangesFailure is { } failure)
            {
                throw failure;
            }

            Assert.Equal(this.ListingHead ?? this.Head, revision.HeadSha);
            return Task.FromResult(this.Diff(file));
        }

        public Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct)
        {
            this.RevisionsReads++;
            if (this.Failure is { } failure)
            {
                throw failure;
            }

            return Task.FromResult(
                new PullRequestViewRevisions(
                    this.Revisions.Select(head => new PullRequestViewRevisionEntry(head, null, $"Commit {head}", "Bob", DateTimeOffset.UnixEpoch)).ToList(),
                    false));
        }

        private PullRequestViewFileDiff Diff(PullRequestViewChangedFile file) =>
            new(file.Path, file.OriginalPath, file.ChangeType, FileDiffAvailability.Available, this.DiffBody, null, 1, 1);
    }

    // Keeps copies in memory with the rules of the PostgreSQL store: a part is current when its read began after the
    // stale time and after the last forced refresh, one reader holds the lease, a completion without the lease stores
    // nothing, a part above the size limits keeps no content, and a new revision deletes the parts of the earlier one.
    private sealed class MemoryCopyStore(TimeProvider clock) : IPullRequestViewCopyStore
    {
        private readonly Dictionary<PullRequestViewCopyKey, Copy> _copies = [];

        public bool ForceTooLarge { get; set; }

        public Exception? MarkStaleFailure { get; set; }

        public int StoredParts => this._copies.Values.Sum(copy => copy.Parts.Count(part => part.Value.Content is not null));

        public IEnumerable<PullRequestViewCopyPart> Parts => this._copies.Values.SelectMany(copy => copy.Parts.Keys);

        public Task<PullRequestViewCopyClaim> ClaimAsync(
            PullRequestViewCopyKey key,
            PullRequestViewCopyPart kind,
            DateTimeOffset staleBefore,
            bool withContent,
            CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var copy = this.Get(key, now);
            var found = copy.Parts.TryGetValue(kind, out var part);
            if (found && part.ReadAt >= staleBefore && (copy.ForcedAt is null || part.ReadAt >= copy.ForcedAt))
            {
                return Task.FromResult(
                    new PullRequestViewCopyClaim(
                        PullRequestViewCopyClaimOutcome.Current, null, withContent ? part.Content : null, part.Content is not null, part.ReadAt,
                        copy.Summary));
            }

            if (copy.LeaseOwner is not null && copy.LeaseUntil > now)
            {
                return Task.FromResult(new PullRequestViewCopyClaim(PullRequestViewCopyClaimOutcome.Busy, null, null, false, null, copy.Summary));
            }

            copy.LeaseOwner = Guid.NewGuid();
            copy.LeaseUntil = now + PullRequestViewCopyOptions.LeaseDuration;
            copy.LeaseStartedAt = now;
            return Task.FromResult(new PullRequestViewCopyClaim(PullRequestViewCopyClaimOutcome.Leased, copy.LeaseOwner, null, false, null, copy.Summary));
        }

        public Task<bool> CompleteAsync(
            PullRequestViewCopyKey key,
            Guid leaseOwner,
            PullRequestViewCopyPart kind,
            PullRequestViewCopyWrite write,
            CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var copy = this.Get(key, now);
            if (copy.LeaseOwner != leaseOwner)
            {
                return Task.FromResult(false);
            }

            // A new revision deletes the file lists and diffs of other revisions, and a file list that finds it deletes the
            // overview of the earlier revision as well.
            if (write.Revision is { } revision && revision.Key != copy.Summary.Revision.Key)
            {
                var outdated = copy.Parts.Keys
                    .Where(part => (part.RevisionKey.Length > 0 && part.RevisionKey != revision.Key) ||
                                   (kind.Kind != PullRequestViewCopyParts.Overview && part.Kind == PullRequestViewCopyParts.Overview))
                    .ToList();
                outdated.ForEach(part => copy.Parts.Remove(part));
            }

            var readAt = copy.LeaseStartedAt;
            this.Store(copy, kind, write.Content, readAt);
            foreach (var diff in write.Diffs ?? [])
            {
                this.Store(
                    copy,
                    new PullRequestViewCopyPart(PullRequestViewCopyParts.DiffOf(kind.Kind), kind.RevisionKey, kind.CompareTo, diff.FilePath),
                    diff.Content,
                    readAt);
            }

            copy.Summary = copy.Summary with
            {
                Revision = write.Revision ?? copy.Summary.Revision,
                Threads = write.Threads ?? copy.Summary.Threads,
                OverviewStamp = kind.Kind == PullRequestViewCopyParts.Overview ? write.OverviewStamp : copy.Summary.OverviewStamp,
                OverviewReadAt = kind.Kind == PullRequestViewCopyParts.Overview ? readAt : copy.Summary.OverviewReadAt,
                ThreadsReadAt = write.Threads is null ? copy.Summary.ThreadsReadAt : readAt,
            };
            copy.LeaseOwner = null;
            return Task.FromResult(true);
        }

        public Task ReleaseAsync(PullRequestViewCopyKey key, Guid leaseOwner, CancellationToken ct)
        {
            if (this._copies.TryGetValue(key, out var copy) && copy.LeaseOwner == leaseOwner)
            {
                copy.LeaseOwner = null;
            }

            return Task.CompletedTask;
        }

        public Task<PullRequestViewCopySummary?> ReadSummaryAsync(PullRequestViewCopyKey key, CancellationToken ct) =>
            Task.FromResult(this._copies.TryGetValue(key, out var copy) ? copy.Summary : null);

        public Task<DateTimeOffset?> ForceAsync(PullRequestViewCopyKey key, DateTimeOffset notBefore, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var copy = this.Get(key, now);
            if (copy.ForcedAt is { } forced && forced >= notBefore)
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            copy.ForcedAt = now;
            return Task.FromResult<DateTimeOffset?>(now);
        }

        public Task MarkStaleAsync(PullRequestViewCopyKey key, PullRequestViewCopyPart part, CancellationToken ct)
        {
            if (this.MarkStaleFailure is { } failure)
            {
                throw failure;
            }

            if (this._copies.TryGetValue(key, out var copy))
            {
                copy.Parts.Remove(part);
                copy.LeaseOwner = null;
            }

            return Task.CompletedTask;
        }

        public Task TouchAsync(PullRequestViewCopyKey key, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PurgeAsync(DateTimeOffset idleBefore, CancellationToken ct) => Task.FromResult(0);

        private void Store(Copy copy, PullRequestViewCopyPart kind, string content, DateTimeOffset readAt)
        {
            var size = this.ForceTooLarge ? PullRequestViewCopyOptions.MaxCopyBytes + 1 : content.Length;
            var elsewhere = copy.Parts.Where(part => part.Key != kind && part.Value.Content is not null).Sum(part => part.Value.Size);
            copy.Parts[kind] = (PullRequestViewCopyOptions.Fits(kind.Kind, size, elsewhere) ? content : null, readAt, size);
        }

        private Copy Get(PullRequestViewCopyKey key, DateTimeOffset now)
        {
            if (!this._copies.TryGetValue(key, out var copy))
            {
                copy = new Copy { LastViewedAt = now };
                this._copies[key] = copy;
            }

            return copy;
        }

        private sealed class Copy
        {
            public Dictionary<PullRequestViewCopyPart, (string? Content, DateTimeOffset ReadAt, long Size)> Parts { get; } = [];

            public PullRequestViewCopySummary Summary { get; set; } = PullRequestViewCopySummary.Empty;

            public Guid? LeaseOwner { get; set; }

            public DateTimeOffset? LeaseUntil { get; set; }

            public DateTimeOffset LeaseStartedAt { get; set; }

            public DateTimeOffset? ForcedAt { get; set; }

            public DateTimeOffset LastViewedAt { get; set; }
        }
    }
}
