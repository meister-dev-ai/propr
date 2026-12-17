// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Services;
using MeisterDev.ProPR.TestSupport;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using FactAttribute = Xunit.SkippableFactAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.PullRequestView;

/// <summary>
///     The store of the drafts of reviews against PostgreSQL: the encrypted content, the reservation of a draft by one
///     request, the separation of users, clients and pull requests, the cascade and the purge. Every test works with its own
///     client and users.
/// </summary>
[Collection("PostgresIntegration2")]
public sealed class PullRequestReviewDraftStorePostgresTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private const string Host = "https://git.example.com";

    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Before = Now - PullRequestReviewDrafts.Retention;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero));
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

    [Fact]
    public async Task KeepsTheDraftsOfEachReviewInTheirOrder_WithEncryptedContent()
    {
        var (clientId, _) = await this.ClientAsync();
        var (otherClient, _) = await this.ClientAsync();
        var review = new PullRequestReviewKey(await this.UserAsync(), clientId, Identity(42));
        var store = this.Store();
        var content = new PullRequestReviewDraftContent(
            PullRequestCommentAction.PostLine, "Secret remark.", Anchor: new PullRequestLineCommentRequest("rev", "src/a.ts", PullRequestDiffSide.Old, 7, 5),
            AnchoredLines: ["a", "b", "c"]);

        var first = await store.AddAsync(review, content, default);
        this._clock.Advance(TimeSpan.FromSeconds(1));
        var second = await store.AddAsync(review, General("Second."), default);

        var sameReview = review with { Identity = review.Identity with { HostBaseUrl = Host.ToUpperInvariant() + "/", RepositoryId = "Acme/Shop" } };
        var drafts = await store.ListAsync(sameReview, default);
        Assert.Equal([first.Id, second.Id], drafts.Select(draft => draft.Id));
        Assert.Equal(content.Anchor, drafts[0].Content.Anchor);
        Assert.Equal(content.AnchoredLines, drafts[0].Content.AnchoredLines);
        Assert.Equal(PullRequestReviewDraftState.InReview, drafts[0].State);
        foreach (var other in new[]
                 {
                     review with { UserId = await this.UserAsync() }, review with { ClientId = otherClient }, review with { Identity = Identity(43) },
                 })
        {
            Assert.Empty(await store.ListAsync(other, default));
            Assert.False(await store.UpdateAsync(other, first, General("Changed."), default));
            Assert.Null(await store.ClaimAsync(other, first.Id, true, default));
            Assert.Equal(0, await store.RemoveAsync(other, null, default));
        }

        await using var db = new MeisterProPRDbContext(this._dbOptions);
        var stored = await db.PullRequestReviewDrafts.Where(draft => draft.Id == first.Id).Select(draft => draft.ContentProtected).SingleAsync();
        Assert.DoesNotContain("Secret", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("src/a.ts", stored, StringComparison.Ordinal);
        Assert.Contains("Secret remark.", this._codec.Unprotect(stored, $"PullRequestReviewDraft:{review.UserId:D}"), StringComparison.Ordinal);
        Assert.Throws<CryptographicException>(() => this._codec.Unprotect(stored, $"PullRequestReviewDraft:{Guid.NewGuid():D}"));
    }

    [Fact]
    public async Task OneOfSeveralRequestsReservesADraft_AndAReservedDraftCannotBeChangedOrDeleted()
    {
        var (clientId, _) = await this.ClientAsync();
        var review = new PullRequestReviewKey(await this.UserAsync(), clientId, Identity(42));
        var store = this.Store();
        var draft = await store.AddAsync(review, General("First."), default);

        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => store.ClaimAsync(review, draft.Id, true, default)));

        var claim = Assert.Single(claims, claim => claim is not null);
        Assert.Equal(("First.", PullRequestReviewDraftState.InReview), (claim!.Content.Text, claim.State));
        Assert.Equal(PullRequestReviewDraftState.Posting, Assert.Single(await store.ListAsync(review, default)).State);
        Assert.False(await store.UpdateAsync(review, draft, General("Changed."), default));
        Assert.Equal(0, await store.RemoveAsync(review, draft.Id, default));

        await store.ReleaseAsync(
            claim, PullRequestReviewDraftState.Unconfirmed, new PullRequestReviewDraftRefusal("write_unconfirmed", "Look first."), default);

        var released = Assert.Single(await store.ListAsync(review, default));
        Assert.Equal((PullRequestReviewDraftState.Unconfirmed, "write_unconfirmed"), (released.State, released.Content.Refusal!.Code));
        Assert.Null(await store.ClaimAsync(review, draft.Id, false, default));
        var again = await store.ClaimAsync(review, draft.Id, true, default);
        Assert.Equal(PullRequestReviewDraftState.Unconfirmed, again!.State);
        await store.CompleteAsync(again, default);
        Assert.Empty(await store.ListAsync(review, default));
    }

    // The instance that posted the draft stopped. Its late answer changes nothing after another request reserved the draft.
    [Fact]
    public async Task AReservationWithoutAResultExpires_AndCountsAsUnconfirmed()
    {
        var (clientId, _) = await this.ClientAsync();
        var review = new PullRequestReviewKey(await this.UserAsync(), clientId, Identity(42));
        var store = this.Store();
        var draft = await store.AddAsync(review, General("First."), default);
        var stopped = await store.ClaimAsync(review, draft.Id, false, default);

        this._clock.Advance(PullRequestReviewDrafts.PostingTimeout + TimeSpan.FromSeconds(1));

        Assert.Equal(PullRequestReviewDraftState.Unconfirmed, Assert.Single(await store.ListAsync(review, default)).State);
        Assert.Null(await store.ClaimAsync(review, draft.Id, false, default));
        Assert.NotNull(await store.ClaimAsync(review, draft.Id, true, default));
        await store.ReleaseAsync(stopped!, PullRequestReviewDraftState.InReview, null, default);
        Assert.Equal(PullRequestReviewDraftState.Posting, Assert.Single(await store.ListAsync(review, default)).State);
    }

    // The late answer of the first request, whatever it is, must not remove the text that the user wrote since then.
    [Fact]
    public async Task AChangeAfterAnExpiredReservationStays()
    {
        var (clientId, _) = await this.ClientAsync();
        var review = new PullRequestReviewKey(await this.UserAsync(), clientId, Identity(42));
        var store = this.Store();
        var draft = await store.AddAsync(review, General("First."), default);
        var late = await store.ClaimAsync(review, draft.Id, false, default);
        this._clock.Advance(PullRequestReviewDrafts.PostingTimeout + TimeSpan.FromSeconds(1));

        Assert.True(await store.UpdateAsync(review, Assert.Single(await store.ListAsync(review, default)), General("Changed."), default));
        await store.ReleaseAsync(late!, PullRequestReviewDraftState.InReview, null, default);
        await store.CompleteAsync(late!, default);

        var changed = Assert.Single(await store.ListAsync(review, default));
        Assert.Equal((PullRequestReviewDraftState.Unconfirmed, "Changed."), (changed.State, changed.Content.Text));
    }

    [Fact]
    public async Task OfTwoChangesBasedOnTheSameRead_TheSecondIsRefused()
    {
        var (clientId, _) = await this.ClientAsync();
        var review = new PullRequestReviewKey(await this.UserAsync(), clientId, Identity(42));
        var store = this.Store();
        await store.AddAsync(review, General("First."), default);
        var read = Assert.Single(await store.ListAsync(review, default));
        this._clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await store.UpdateAsync(review, read, General("Second."), default));
        Assert.False(await store.UpdateAsync(review, read, General("Third."), default));
        Assert.Equal("Second.", Assert.Single(await store.ListAsync(review, default)).Content.Text);
    }

    [Fact]
    public async Task DeletingTheUserOrTheClientDeletesTheirDrafts()
    {
        var (clientA, _) = await this.ClientAsync();
        var (clientB, _) = await this.ClientAsync();
        var alice = await this.UserAsync();
        var bob = await this.UserAsync();
        var store = this.Store();
        var byAlice = new PullRequestReviewKey(alice, clientA, Identity(42));
        await store.AddAsync(byAlice, General("A"), default);
        await store.AddAsync(byAlice with { UserId = bob }, General("B"), default);
        await store.AddAsync(byAlice with { UserId = bob, ClientId = clientB }, General("C"), default);

        await using var db = new MeisterProPRDbContext(this._dbOptions);
        await db.AppUsers.Where(user => user.Id == alice).ExecuteDeleteAsync();
        await db.Clients.Where(client => client.Id == clientB).ExecuteDeleteAsync();

        Assert.Empty(await store.ListAsync(byAlice, default));
        Assert.Single(await store.ListAsync(byAlice with { UserId = bob }, default));
        Assert.Empty(await store.ListAsync(byAlice with { UserId = bob, ClientId = clientB }, default));
    }

    [Fact]
    public async Task PurgeDeletesTheDraftsOfPullRequestsClosedBeforeTheCutoff_AndTheOldDraftsOfUnlistedPullRequests()
    {
        var (clientId, connectionId) = await this.ClientAsync();
        var userId = await this.UserAsync();
        var source = await this.SourceAsync(clientId, connectionId, Host, "Acme/Shop");
        await this.EntryAsync(source, 1, CodeReviewState.Open, null);
        await this.EntryAsync(source, 2, CodeReviewState.Merged, Before.AddDays(-1));
        await this.EntryAsync(source, 3, CodeReviewState.Closed, Before.AddDays(1));

        // Another connection of the client, whose host ends with a slash, lists the later close of a pull request that was
        // reopened in the meantime.
        var (_, secondConnection) = await this.ConnectionAsync(clientId);
        var secondSource = await this.SourceAsync(clientId, secondConnection, Host + "/", "Acme/Shop");
        await this.EntryAsync(source, 6, CodeReviewState.Closed, Before.AddDays(-1));
        await this.EntryAsync(secondSource, 6, CodeReviewState.Closed, Before.AddDays(1));
        var store = this.Store();
        this._clock.SetUtcNow(Before.AddDays(-2));
        foreach (var number in new[] { 1, 2, 3, 4, 6, 7 })
        {
            await store.AddAsync(new PullRequestReviewKey(userId, clientId, Identity(number)), General("Old."), default);
        }

        this._clock.SetUtcNow(Now);
        await store.AddAsync(new PullRequestReviewKey(userId, clientId, Identity(5)), General("New."), default);

        // A request posts this old draft now.
        var posting = new PullRequestReviewKey(userId, clientId, Identity(7));
        Assert.NotNull(await store.ClaimAsync(posting, Assert.Single(await store.ListAsync(posting, default)).Id, false, default));

        await store.PurgeAsync(Before, default);

        await using var db = new MeisterProPRDbContext(this._dbOptions);
        Assert.Equal(
            [1, 3, 5, 6, 7], await db.PullRequestReviewDrafts.Where(draft => draft.ClientId == clientId).Select(draft => draft.Number).Order().ToListAsync());
    }

    private static PullRequestIdentity Identity(int number) => new(ScmProvider.Forgejo, Host, "acme/shop", number);

    private static PullRequestReviewDraftContent General(string text) => new(PullRequestCommentAction.Post, text);

    private PullRequestReviewDraftStore Store() =>
        new(new Contexts(this._dbOptions), this._codec, new ReviewDraftChatComments(this._codec), this._clock);

    private async Task<(Guid ClientId, Guid ConnectionId)> ClientAsync()
    {
        var clientId = Guid.NewGuid();
        await using (var db = new MeisterProPRDbContext(this._dbOptions))
        {
            db.Clients.Add(
                new ClientRecord { Id = clientId, TenantId = this._tenantId, DisplayName = "Client", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        return await this.ConnectionAsync(clientId);
    }

    private async Task<(Guid ClientId, Guid ConnectionId)> ConnectionAsync(Guid clientId)
    {
        var connectionId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.ClientScmConnections.Add(
            new ClientScmConnectionRecord
            {
                Id = connectionId,
                ClientId = clientId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = Host,
                AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                DisplayName = $"Forgejo {connectionId:N}",
                EncryptedSecretMaterial = "protected-secret",
                VerificationStatus = "verified",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return (clientId, connectionId);
    }

    private async Task<Guid> UserAsync()
    {
        var userId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.AppUsers.Add(new AppUserRecord { Id = userId, Username = $"user-{userId:N}", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task<Guid> SourceAsync(Guid clientId, Guid connectionId, string host, string repositoryId)
    {
        var sourceId = Guid.NewGuid();
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.PullRequestIndexSources.Add(
            new PullRequestIndexSourceRecord
            {
                Id = sourceId,
                ClientId = clientId,
                ConnectionId = connectionId,
                Provider = ScmProvider.Forgejo,
                HostBaseUrl = host,
                ProviderScopePath = host,
                ProviderProjectKey = "acme",
                RepositoryId = repositoryId,
                RepositoryOwner = "acme",
                RepositoryPath = "acme/shop",
                RepositoryName = "shop",
                OwnerDisplayName = "acme",
                DisplayPath = "acme/shop",
                NextRefreshAt = DateTimeOffset.UtcNow.AddMinutes(5),
            });
        await db.SaveChangesAsync();
        return sourceId;
    }

    private async Task EntryAsync(Guid sourceId, int number, CodeReviewState state, DateTimeOffset? closedAt)
    {
        await using var db = new MeisterProPRDbContext(this._dbOptions);
        db.PullRequestIndexEntries.Add(
            new PullRequestIndexEntryRecord
            {
                SourceId = sourceId,
                Number = number,
                ExternalId = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Title = $"Pull request {number}",
                State = state,
                CreatedAt = Now.AddDays(-60),
                UpdatedAt = closedAt ?? Now,
                ClosedAt = closedAt,
            });
        await db.SaveChangesAsync();
    }

    private sealed class Contexts(DbContextOptions<MeisterProPRDbContext> options) : IDbContextFactory<MeisterProPRDbContext>
    {
        public MeisterProPRDbContext CreateDbContext() => new(options);
    }
}
