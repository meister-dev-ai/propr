// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Services;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

/// <summary>
///     The store of the temporary copies of the PR view against PostgreSQL: the lease that lets one of several instances
///     read the provider, the view time, the purge, the encryption at rest, the size limit of a diff, the file lists and
///     diffs per revision and the cascade from the connection. Every test works with its own client and connection.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed partial class PullRequestViewCopyStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Host = "https://git.example.com";
    private const string ProtectedPrefix = "mpr-protected:v1:";
    private const string Reviewed = "1111111111111111111111111111111111111111";

    private static readonly PullRequestViewRevision First = new("head", "base");
    private static readonly PullRequestViewRevision Second = new("pushed-head", "base");
    private static readonly PullRequestViewCopyPart CartDiff = PullRequestViewCopyPart.Diff(First.Key, null, "src/cart.ts");

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly SecretProtectionCodec _codec = new(new EphemeralDataProtectionProvider());
    private DbContextOptions<MeisterProPRDbContext> _dbOptions = null!;
    private Guid _tenantId;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();
        this._dbOptions = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._tenantId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Tenants.Add(
            new TenantRecord
            {
                Id = this._tenantId,
                Slug = $"tenant-{this._tenantId:N}",
                DisplayName = "Tenant",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Two instances of ProPR claim the same copy at once. One of them gets the lease and reads the provider; the other
    // waits and then finds the part current, so the provider is read once.
    [Fact]
    public async Task TwoStoresOnOneDatabaseReadTheProviderOnceUnderTheLease()
    {
        var key = await this.KeyAsync();
        var reads = 0;
        var first = new PullRequestViewCopyStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var second = new PullRequestViewCopyStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);

        async Task<string> ReadAsync(IPullRequestViewCopyStore store)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var claim = await store.ClaimAsync(
                    key, PullRequestViewCopyPart.Threads, DateTimeOffset.UtcNow - PullRequestViewCopyOptions.FreshFor, withContent: true, default);
                switch (claim.Outcome)
                {
                    case PullRequestViewCopyClaimOutcome.Current:
                        return claim.Content!;
                    case PullRequestViewCopyClaimOutcome.Leased:
                        Interlocked.Increment(ref reads);
                        await Task.Delay(300);
                        Assert.True(await store.CompleteAsync(key, claim.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("conversation"), default));
                        return "conversation";
                    default:
                        await Task.Delay(50);
                        break;
                }
            }

            throw new TimeoutException("The lease was not released.");
        }

        var contents = await Task.WhenAll(ReadAsync(first), ReadAsync(second));

        Assert.Equal(1, reads);
        Assert.All(contents, content => Assert.Equal("conversation", content));
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(1, await db.PullRequestViewCopies.CountAsync(copy => copy.ClientId == key.ClientId));
    }

    [Fact]
    public async Task WritesTheViewTimeAtMostOncePerMinute()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var start = this._clock.GetUtcNow();

        await store.ClaimAsync(key, PullRequestViewCopyPart.Overview, start, withContent: false, default);
        this._clock.Advance(TimeSpan.FromSeconds(30));
        await store.ClaimAsync(key, PullRequestViewCopyPart.Overview, start, withContent: false, default);
        await store.TouchAsync(key, default);
        var afterHalfAMinute = await this.LastViewedAtAsync(key);
        this._clock.Advance(TimeSpan.FromSeconds(31));
        await store.TouchAsync(key, default);
        var afterAMinute = await this.LastViewedAtAsync(key);

        Assert.Equal(start, afterHalfAMinute);
        Assert.Equal(start.AddSeconds(61), afterAMinute);
    }

    // The purge deletes the copy that nobody viewed for the idle time and the copy of an inactive connection, each with
    // its parts, and keeps the copy viewed within the idle time.
    [Fact]
    public async Task PurgeDeletesIdleCopiesAndCopiesOfInactiveConnectionsWithTheirParts()
    {
        var idle = await this.KeyAsync();
        var viewed = await this.KeyAsync();
        var inactive = await this.KeyAsync();
        var store = this.Store();
        await this.StoreThreadsAsync(store, idle, "idle");
        this._clock.Advance(TimeSpan.FromMinutes(20));
        await this.StoreThreadsAsync(store, viewed, "viewed");
        await this.StoreThreadsAsync(store, inactive, "inactive");
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.ClientScmConnections.Where(connection => connection.Id == inactive.ConnectionId)
                .ExecuteUpdateAsync(update => update.SetProperty(connection => connection.IsActive, false));
        }

        var copyIds = await this.CopyIdsAsync(idle, viewed, inactive);

        var deleted = await store.PurgeAsync(this._clock.GetUtcNow() - TimeSpan.FromMinutes(15), default);

        Assert.True(deleted >= 2);
        Assert.Equal(0, await this.CopyCountAsync(idle));
        Assert.Equal(0, await this.CopyCountAsync(inactive));
        Assert.Equal(1, await this.CopyCountAsync(viewed));

        // The parts are counted by the identifiers of their copies, so a part left behind by a deleted copy is counted too.
        await using var check = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(3, copyIds.Count);
        Assert.Equal(1, await check.PullRequestViewCopyParts.CountAsync(part => copyIds.Contains(part.CopyId)));
    }

    // A claim loads the copy under the lock of the copy and writes the view time when it commits. The purge waits for that
    // lock and checks the idle time again, so it keeps the copy that the claim has just viewed.
    [Fact]
    public async Task PurgeWaitsForAClaimOnTheSameCopy_AndKeepsTheCopyThatTheClaimViewed()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.StoreThreadsAsync(store, key, "conversation");
        this._clock.Advance(TimeSpan.FromMinutes(20));

        await using var claim = new MeisterProPRDbContext(this._dbOptions);
        await using var transaction = await claim.Database.BeginTransactionAsync();
        await PostgresAdvisoryLocks.AcquireTransactionAsync(claim, PullRequestViewCopyStore.LockKey(key), default);
        var purge = store.PurgeAsync(this._clock.GetUtcNow() - TimeSpan.FromMinutes(15), default);
        await this.WaitUntilBlockedAsync(purge, PullRequestViewCopyStore.LockKey(key));
        var viewed = await claim.PullRequestViewCopies.Where(copy => copy.ClientId == key.ClientId)
            .ExecuteUpdateAsync(update => update.SetProperty(copy => copy.LastViewedAt, this._clock.GetUtcNow()));
        await transaction.CommitAsync();

        // The purge also deletes idle copies that other tests left in the database, so only this copy is checked.
        await purge;
        Assert.Equal(1, viewed);
        Assert.Equal(1, await this.CopyCountAsync(key));
    }

    // With an idle time of one minute the view time is written at most every 30 seconds, and the purge allows for that
    // interval, so a view that was not written does not lose its copy.
    [Fact]
    public async Task KeepsAViewedCopy_WithAnIdleTimeOfOneMinute()
    {
        var options = new PullRequestViewCopyOptions { IdleTime = TimeSpan.FromMinutes(1) };
        var store = new PullRequestViewCopyStore(new Contexts(this._dbOptions), this._codec, this._clock, Microsoft.Extensions.Options.Options.Create(options));
        var hidden = await this.KeyAsync();
        var written = await this.KeyAsync();
        var start = this._clock.GetUtcNow();
        await store.ClaimAsync(hidden, PullRequestViewCopyPart.Overview, start, withContent: false, default);
        await store.ClaimAsync(written, PullRequestViewCopyPart.Overview, start, withContent: false, default);

        this._clock.Advance(TimeSpan.FromSeconds(29));
        await store.TouchAsync(hidden, default);
        var hiddenViewedAt = await this.LastViewedAtAsync(hidden);
        this._clock.Advance(TimeSpan.FromSeconds(30));
        await store.TouchAsync(written, default);
        this._clock.Advance(TimeSpan.FromSeconds(2));
        await store.PurgeAsync(options.IdleBefore(this._clock.GetUtcNow()), default);
        var afterSixtyOneSeconds = (await this.CopyCountAsync(hidden), await this.CopyCountAsync(written));
        this._clock.Advance(TimeSpan.FromSeconds(27));
        await store.PurgeAsync(options.IdleBefore(this._clock.GetUtcNow()), default);
        var hiddenAfterEightyEightSeconds = await this.CopyCountAsync(hidden);
        this._clock.Advance(TimeSpan.FromSeconds(3));
        await store.PurgeAsync(options.IdleBefore(this._clock.GetUtcNow()), default);

        Assert.Equal(start, hiddenViewedAt);
        Assert.Equal(start.AddSeconds(59), await this.LastViewedAtAsync(written));
        Assert.Equal((1, 1), afterSixtyOneSeconds);
        Assert.Equal(1, hiddenAfterEightyEightSeconds);
        Assert.Equal(0, await this.CopyCountAsync(hidden));
    }

    // A read that began before a forced refresh does not satisfy it: the part counts as read when its lease began.
    [Fact]
    public async Task AReadThatBeganBeforeAForcedRefreshLeavesThePartStale()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var claim = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow(), withContent: false, default);
        var leaseStart = this._clock.GetUtcNow();
        this._clock.Advance(TimeSpan.FromSeconds(2));
        var forced = await store.ForceAsync(key, this._clock.GetUtcNow() - PullRequestViewCopyOptions.RefreshInterval, default);
        this._clock.Advance(TimeSpan.FromSeconds(2));

        Assert.True(await store.CompleteAsync(key, claim.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("conversation"), default));
        var after = await store.ClaimAsync(
            key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow() - PullRequestViewCopyOptions.FreshFor, withContent: true, default);

        Assert.NotNull(forced);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, after.Outcome);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(
            leaseStart, await db.PullRequestViewCopyParts.Where(part => part.Copy!.ClientId == key.ClientId).Select(part => part.ReadAt).SingleAsync());
    }

    [Fact]
    public async Task StoresTheContentAsCiphertextThatDecryptsToTheReadContent()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        const string conversation = """{"threads":[{"body":"Please round the discount down."}]}""";

        await this.StoreThreadsAsync(store, key, conversation);
        var claim = await store.ClaimAsync(
            key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow() - PullRequestViewCopyOptions.FreshFor, withContent: true, default);

        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var stored = await db.PullRequestViewCopyParts.SingleAsync(part => part.Copy!.ClientId == key.ClientId);
        Assert.True(this._codec.IsProtected(stored.Content!));
        Assert.DoesNotContain("round the discount", stored.Content!, StringComparison.Ordinal);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, claim.Outcome);
        Assert.Equal(conversation, claim.Content);
    }

    // A current part that cannot be decrypted counts as stale: the claim hands out the lease, and the next provider read
    // replaces the part. Content with a damaged protection prefix or a payload that is no valid Base64 counts as damaged,
    // as a damaged ciphertext does, and is not handed out as plaintext.
    [Theory]
    [InlineData("ciphertext")]
    [InlineData("prefix")]
    [InlineData("encoding")]
    public async Task ACurrentPartThatCannotBeDecryptedIsReadAgainUnderTheLease(string damage)
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.StoreThreadsAsync(store, key, "conversation");
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            var part = await db.PullRequestViewCopyParts.SingleAsync(candidate => candidate.Copy!.ClientId == key.ClientId);
            part.Content = damage switch
            {
                "prefix" => "x" + part.Content![1..],
                "encoding" => ProtectedPrefix + "*" + part.Content![(ProtectedPrefix.Length + 1)..],
                _ => part.Content![..^4] + (part.Content.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA"),
            };
            await db.SaveChangesAsync();
        }

        var staleBefore = this._clock.GetUtcNow() - PullRequestViewCopyOptions.FreshFor;
        var damaged = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, staleBefore, withContent: true, default);
        var stored = await store.CompleteAsync(key, damaged.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("read again"), default);
        var after = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, staleBefore, withContent: true, default);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, damaged.Outcome);
        Assert.True(stored);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, after.Outcome);
        Assert.Equal("read again", after.Content);
    }

    // A diff above its limit keeps its read time and size, so the view reads it live, and stores no content.
    [Fact]
    public async Task StoresNoContentForADiffAboveItsLimit()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var claim = await store.ClaimAsync(key, CartDiff, this._clock.GetUtcNow(), withContent: false, default);

        await store.CompleteAsync(key, claim.LeaseOwner!.Value, CartDiff, new(new string('x', (int)PullRequestViewCopyOptions.MaxDiffBytes + 1)), default);
        var after = await store.ClaimAsync(key, CartDiff, this._clock.GetUtcNow().AddSeconds(-1), withContent: true, default);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, after.Outcome);
        Assert.False(after.ContentStored);
        Assert.Null(after.Content);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var part = await db.PullRequestViewCopyParts.SingleAsync(candidate => candidate.Copy!.ClientId == key.ClientId);
        Assert.Null(part.Content);
        Assert.Equal(PullRequestViewCopyOptions.MaxDiffBytes + 1, part.SizeBytes);
    }

    // The diffs that a file listing held are stored as diff parts of the revision and the comparison of the file list. A
    // diff above its limit keeps its size without content, and a path longer than the column is left out, so the view
    // reads both live.
    [Fact]
    public async Task StoresTheDiffsOfAFileListAsPartsOfItsRevisionAndComparison()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var files = await store.ClaimAsync(key, PullRequestViewCopyPart.Files(First.Key, null), DateTimeOffset.MinValue, withContent: false, default);

        Assert.True(
            await store.CompleteAsync(
                key, files.LeaseOwner!.Value, PullRequestViewCopyPart.Files(First.Key, null),
                new(
                    "files",
                    Revision: First,
                    Diffs:
                    [
                        new("src/cart.ts", "cart diff"),
                        new("src/large.ts", new string('x', (int)PullRequestViewCopyOptions.MaxDiffBytes + 1)),
                        new(new string('a', PullRequestViewCopyOptions.MaxFilePathLength + 1), "long path diff"),
                    ]),
                default));
        var cart = await store.ClaimAsync(key, CartDiff, DateTimeOffset.MinValue, withContent: true, default);
        var large = await store.ClaimAsync(key, PullRequestViewCopyPart.Diff(First.Key, null, "src/large.ts"), DateTimeOffset.MinValue, true, default);
        var compared = await store.ClaimAsync(
            key, PullRequestViewCopyPart.Diff(First.Key, Reviewed, "src/cart.ts"), DateTimeOffset.MinValue, withContent: true, default);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, cart.Outcome);
        Assert.Equal("cart diff", cart.Content);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, large.Outcome);
        Assert.False(large.ContentStored);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, compared.Outcome);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var paths = await db.PullRequestViewCopyParts.Where(part => part.Copy!.ClientId == key.ClientId).Select(part => part.FilePath).ToListAsync();
        Assert.Equal(new[] { "", "src/cart.ts", "src/large.ts" }, paths.Order(StringComparer.Ordinal));
    }

    // A file list that finds a new revision deletes the file lists, diffs and revision list of the earlier revision and the
    // overview, which shows the earlier revision, and the summary takes the new revision.
    [Fact]
    public async Task AFileListOfANewRevisionDeletesThePartsOfTheEarlierRevisionAndTheOverview()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Overview, new("overview", Revision: First, OverviewStamp: "stamp"));
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Threads, new("threads"));
        await this.CompleteAsync(
            store, key, PullRequestViewCopyPart.Files(First.Key, null), new("files", Revision: First, Diffs: [new("src/cart.ts", "diff")]));
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Files(First.Key, Reviewed), new("compared", Revision: First));
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Revisions(First.Key), new("revisions", Revision: First));

        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Files(Second.Key, null), new("files", Revision: Second));

        var summary = await store.ReadSummaryAsync(key, default);
        Assert.Equal(Second, summary!.Revision);
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var parts = await db.PullRequestViewCopyParts.Where(part => part.Copy!.ClientId == key.ClientId)
            .Select(part => new { part.Kind, part.RevisionKey })
            .ToListAsync();
        Assert.Equal(2, parts.Count);
        Assert.Contains(parts, part => part.Kind == PullRequestViewCopyParts.Threads);
        Assert.Contains(parts, part => part.Kind == PullRequestViewCopyParts.Files && part.RevisionKey == Second.Key);
    }

    // A forced refresh makes the stored parts stale, and a second one within ten seconds is refused.
    [Fact]
    public async Task AcceptsAForcedRefreshOncePerTenSeconds_AndMakesThePartsStale()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.StoreThreadsAsync(store, key, "conversation");

        this._clock.Advance(TimeSpan.FromSeconds(1));
        var forced = await store.ForceAsync(key, this._clock.GetUtcNow() - PullRequestViewCopyOptions.RefreshInterval, default);
        var stale = await store.ClaimAsync(
            key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow() - PullRequestViewCopyOptions.FreshFor, withContent: true, default);
        this._clock.Advance(TimeSpan.FromSeconds(5));
        var tooSoon = await store.ForceAsync(key, this._clock.GetUtcNow() - PullRequestViewCopyOptions.RefreshInterval, default);

        Assert.NotNull(forced);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, stale.Outcome);
        Assert.Null(tooSoon);
    }

    // The summary of the conversation and the revision are stored next to the parts, so the state endpoint reads them
    // without decryption.
    [Fact]
    public async Task KeepsTheSummaryOfTheConversationAndTheRevision()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var overview = await store.ClaimAsync(key, PullRequestViewCopyPart.Overview, this._clock.GetUtcNow(), withContent: false, default);
        await store.CompleteAsync(
            key, overview.LeaseOwner!.Value, PullRequestViewCopyPart.Overview,
            new("overview", Revision: new PullRequestViewRevision("head", "base"), OverviewStamp: "overview-stamp"),
            default);
        var threads = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow(), withContent: false, default);
        await store.CompleteAsync(
            key, threads.LeaseOwner!.Value, PullRequestViewCopyPart.Threads,
            new("threads", Threads: new PullRequestViewThreadSummary(3, 7, this._clock.GetUtcNow().AddHours(-1), "stamp")), default);

        var summary = await store.ReadSummaryAsync(key, default);

        Assert.Equal("overview-stamp", summary!.OverviewStamp);
        Assert.Equal(new PullRequestViewRevision("head", "base"), summary.Revision);
        Assert.Equal(new PullRequestViewThreadSummary(3, 7, this._clock.GetUtcNow().AddHours(-1), "stamp"), summary.Threads);
        Assert.Equal(this._clock.GetUtcNow(), summary.ThreadsReadAt);
    }

    // A provider can give the newest activity in the time zone of the host. The copy stores the same instant in UTC.
    [Fact]
    public async Task StoresANewestActivityWithAnOffsetAsTheSameInstantInUtc()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var newest = new DateTimeOffset(2026, 12, 5, 10, 30, 0, TimeSpan.FromHours(2));
        var threads = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow(), withContent: false, default);

        Assert.True(
            await store.CompleteAsync(
                key, threads.LeaseOwner!.Value, PullRequestViewCopyPart.Threads,
                new("threads", Threads: new PullRequestViewThreadSummary(1, 2, newest, "stamp")), default));
        var summary = await store.ReadSummaryAsync(key, default);

        Assert.Equal(newest.UtcDateTime, summary!.Threads!.NewestActivityAt!.Value.UtcDateTime);
        Assert.Equal(TimeSpan.Zero, summary.Threads.NewestActivityAt.Value.Offset);
    }

    [Fact]
    public async Task DeletingTheConnectionDeletesItsCopies()
    {
        var key = await this.KeyAsync();
        await this.StoreThreadsAsync(this.Store(), key, "conversation");

        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            await db.ClientScmConnections.Where(connection => connection.Id == key.ConnectionId).ExecuteDeleteAsync();
        }

        Assert.Equal(0, await this.CopyCountAsync(key));
        await using var check = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(0, await check.PullRequestViewCopyParts.CountAsync(part => part.Copy!.ClientId == key.ClientId));
    }

    // A write of the user makes the conversation stale at once, also twice within the ten seconds that a forced refresh
    // waits, and the overview, the file list and its diffs stay current.
    [Fact]
    public async Task MarkingTheConversationStaleIgnoresTheRefreshIntervalAndKeepsTheOtherParts()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        await this.CompleteAsync(store, key, PullRequestViewCopyPart.Overview, new("overview", Revision: First, OverviewStamp: "stamp"));
        await this.StoreThreadsAsync(store, key, "conversation");
        await this.CompleteAsync(
            store, key, PullRequestViewCopyPart.Files(First.Key, null), new("files", Revision: First, Diffs: [new("src/cart.ts", "diff")]));

        this._clock.Advance(TimeSpan.FromSeconds(1));
        await store.MarkStaleAsync(key, PullRequestViewCopyPart.Threads, default);
        var first = await this.ClaimCurrentAsync(store, key, PullRequestViewCopyPart.Threads);
        Assert.True(await store.CompleteAsync(key, first.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("after the first write"), default));
        this._clock.Advance(TimeSpan.FromSeconds(1));
        await store.MarkStaleAsync(key, PullRequestViewCopyPart.Threads, default);
        var second = await this.ClaimCurrentAsync(store, key, PullRequestViewCopyPart.Threads);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, first.Outcome);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, second.Outcome);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, (await this.ClaimCurrentAsync(store, key, PullRequestViewCopyPart.Overview)).Outcome);
        Assert.Equal(
            PullRequestViewCopyClaimOutcome.Current, (await this.ClaimCurrentAsync(store, key, PullRequestViewCopyPart.Files(First.Key, null))).Outcome);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Current, (await this.ClaimCurrentAsync(store, key, CartDiff)).Outcome);
    }

    // A read that held the lease when the user wrote may have read the provider before the write. Its completion stores
    // nothing, and the next claim reads the provider again.
    [Fact]
    public async Task AReadThatHeldTheLeaseDuringAWriteStoresNothing()
    {
        var key = await this.KeyAsync();
        var store = this.Store();
        var before = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow(), withContent: false, default);

        await store.MarkStaleAsync(key, PullRequestViewCopyPart.Threads, default);
        var completed = await store.CompleteAsync(key, before.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("before the write"), default);
        var after = await this.ClaimCurrentAsync(store, key, PullRequestViewCopyPart.Threads);

        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, before.Outcome);
        Assert.False(completed);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, after.Outcome);
        Assert.NotEqual(before.LeaseOwner, after.LeaseOwner);
    }

    // After a write, two instances of ProPR poll the conversation at once. One of them reads the provider under the lease,
    // and the other one takes its read.
    [Fact]
    public async Task TwoStoresReadTheProviderOnceAfterAWrite()
    {
        var key = await this.KeyAsync();
        var first = new PullRequestViewCopyStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var second = new PullRequestViewCopyStore(new Contexts(this._dbOptions), this._codec, TimeProvider.System);
        var initial = await first.ClaimAsync(key, PullRequestViewCopyPart.Threads, DateTimeOffset.UtcNow, withContent: false, default);
        Assert.True(await first.CompleteAsync(key, initial.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("before the write"), default));
        var reads = 0;

        async Task<string> ReadAsync(IPullRequestViewCopyStore store)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var claim = await store.ClaimAsync(
                    key, PullRequestViewCopyPart.Threads, DateTimeOffset.UtcNow - PullRequestViewCopyOptions.FreshFor, withContent: true, default);
                switch (claim.Outcome)
                {
                    case PullRequestViewCopyClaimOutcome.Current:
                        return claim.Content!;
                    case PullRequestViewCopyClaimOutcome.Leased:
                        Interlocked.Increment(ref reads);
                        await Task.Delay(300);
                        Assert.True(await store.CompleteAsync(key, claim.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new("after the write"), default));
                        return "after the write";
                    default:
                        await Task.Delay(50);
                        break;
                }
            }

            throw new TimeoutException("The lease was not released.");
        }

        await first.MarkStaleAsync(key, PullRequestViewCopyPart.Threads, default);
        var contents = await Task.WhenAll(ReadAsync(first), ReadAsync(second));

        Assert.Equal(1, reads);
        Assert.All(contents, content => Assert.Equal("after the write", content));
    }

    private Task<PullRequestViewCopyClaim> ClaimCurrentAsync(IPullRequestViewCopyStore store, PullRequestViewCopyKey key, PullRequestViewCopyPart part) =>
        store.ClaimAsync(key, part, this._clock.GetUtcNow() - PullRequestViewCopyOptions.FreshFor, withContent: false, default);

    private PullRequestViewCopyStore Store() => new(new Contexts(this._dbOptions), this._codec, this._clock);

    private async Task StoreThreadsAsync(IPullRequestViewCopyStore store, PullRequestViewCopyKey key, string content)
    {
        var claim = await store.ClaimAsync(key, PullRequestViewCopyPart.Threads, this._clock.GetUtcNow(), withContent: false, default);
        Assert.Equal(PullRequestViewCopyClaimOutcome.Leased, claim.Outcome);
        Assert.True(await store.CompleteAsync(key, claim.LeaseOwner!.Value, PullRequestViewCopyPart.Threads, new(content), default));
    }

    private async Task CompleteAsync(IPullRequestViewCopyStore store, PullRequestViewCopyKey key, PullRequestViewCopyPart part, PullRequestViewCopyWrite write)
    {
        var claim = await store.ClaimAsync(key, part, this._clock.GetUtcNow(), withContent: false, default);
        Assert.True(await store.CompleteAsync(key, claim.LeaseOwner!.Value, part, write, default));
    }

    private async Task<DateTimeOffset> LastViewedAtAsync(PullRequestViewCopyKey key)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        return await db.PullRequestViewCopies.Where(copy => copy.ClientId == key.ClientId).Select(copy => copy.LastViewedAt).SingleAsync();
    }

    private async Task<List<Guid>> CopyIdsAsync(params PullRequestViewCopyKey[] keys)
    {
        var clients = keys.Select(key => key.ClientId).ToList();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        return await db.PullRequestViewCopies.Where(copy => clients.Contains(copy.ClientId)).Select(copy => copy.Id).ToListAsync();
    }

    // Waits until a session waits for the advisory lock with the given key, or until the operation ends without waiting.
    private async Task WaitUntilBlockedAsync(Task operation, string lockKey)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        for (var attempt = 0; attempt < 200 && !operation.IsCompleted; attempt++)
        {
            var waiting = await db.Database.SqlQuery<int>(
                    $"""
                     SELECT count(*)::int AS "Value" FROM pg_locks
                     WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
                       AND ((classid::bigint << 32) | objid::bigint) = hashtextextended({lockKey}, 0)
                     """)
                .SingleAsync();
            if (waiting > 0)
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    private async Task<int> CopyCountAsync(PullRequestViewCopyKey key)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        return await db.PullRequestViewCopies.CountAsync(copy => copy.ClientId == key.ClientId);
    }

    private async Task<PullRequestViewCopyKey> KeyAsync()
    {
        var clientId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.Clients.Add(
            new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = Host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = "Forgejo",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return PullRequestViewCopyKey.For(clientId, connectionId, new PullRequestIdentity(ScmProvider.Forgejo, Host, "acme/shop", 42));
    }

    private sealed class Contexts(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
