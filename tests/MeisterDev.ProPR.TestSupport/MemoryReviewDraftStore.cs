// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>The drafts of reviews in memory, for tests of the callers of the store.</summary>
/// <remarks>The store knows no conversations, so it accepts every chat message once and checks neither its owner nor its pull request.</remarks>
public sealed class MemoryReviewDraftStore : IPullRequestReviewDraftStore
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _chatMessages = [];
    private readonly List<(string Review, Guid? Claim, PullRequestReviewDraft Draft)> _rows = [];

    /// <summary>Every stored draft of every user.</summary>
    public IReadOnlyList<PullRequestReviewDraft> All => this.Read(_ => true);

    /// <inheritdoc />
    public Task<IReadOnlyList<PullRequestReviewDraft>> ListAsync(PullRequestReviewKey key, CancellationToken ct) =>
        Task.FromResult(this.Read(review => review == Review(key)));

    /// <inheritdoc />
    public Task<PullRequestReviewDraft> AddAsync(PullRequestReviewKey key, PullRequestReviewDraftContent content, CancellationToken ct)
    {
        var draft = new PullRequestReviewDraft(
            Guid.NewGuid(), PullRequestReviewDraftState.InReview, content, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        lock (this._gate)
        {
            this._rows.Add((Review(key), null, draft));
        }

        return Task.FromResult(draft);
    }

    /// <inheritdoc />
    public Task<PullRequestReviewDraft?> AddFromChatAsync(
        PullRequestReviewKey key,
        Guid chatMessageId,
        PullRequestReviewDraftContent content,
        CancellationToken ct)
    {
        var draft = new PullRequestReviewDraft(
            chatMessageId, PullRequestReviewDraftState.InReview, content, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        lock (this._gate)
        {
            if (!this._chatMessages.Add(chatMessageId))
            {
                return Task.FromResult<PullRequestReviewDraft?>(null);
            }

            this._rows.Add((Review(key), null, draft));
        }

        return Task.FromResult<PullRequestReviewDraft?>(draft);
    }

    /// <inheritdoc />
    public Task<bool> UpdateAsync(PullRequestReviewKey key, PullRequestReviewDraft read, PullRequestReviewDraftContent content, CancellationToken ct)
    {
        lock (this._gate)
        {
            var index = this.Find(key, read.Id);
            return Task.FromResult(
                index >= 0 && this._rows[index].Draft.UpdatedAt == read.UpdatedAt &&
                this.Change(index, row => (row.Review, row.Claim, row.Draft with { Content = content, UpdatedAt = row.Draft.UpdatedAt.AddTicks(1) })));
        }
    }

    /// <inheritdoc />
    public Task<int> RemoveAsync(PullRequestReviewKey key, Guid? draftId, CancellationToken ct)
    {
        lock (this._gate)
        {
            return Task.FromResult(this._rows.RemoveAll(row => row.Review == Review(key) && row.Claim is null && (draftId is null || row.Draft.Id == draftId)));
        }
    }

    /// <inheritdoc />
    public Task<PullRequestReviewDraftClaim?> ClaimAsync(PullRequestReviewKey key, Guid draftId, bool unconfirmed, CancellationToken ct)
    {
        lock (this._gate)
        {
            var index = this.Find(key, draftId);
            if (index < 0 || (!unconfirmed && this._rows[index].Draft.State != PullRequestReviewDraftState.InReview))
            {
                return Task.FromResult<PullRequestReviewDraftClaim?>(null);
            }

            var draft = this._rows[index].Draft;
            var claim = new PullRequestReviewDraftClaim(key.UserId, draftId, Guid.NewGuid(), draft.State, draft.Content);
            this.Change(index, row => (row.Review, claim.ClaimId, row.Draft with { State = PullRequestReviewDraftState.Posting }));
            return Task.FromResult<PullRequestReviewDraftClaim?>(claim);
        }
    }

    /// <inheritdoc />
    public Task CompleteAsync(PullRequestReviewDraftClaim claim, CancellationToken ct)
    {
        lock (this._gate)
        {
            this._rows.RemoveAll(row => row.Claim == claim.ClaimId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(
        PullRequestReviewDraftClaim claim,
        PullRequestReviewDraftState state,
        PullRequestReviewDraftRefusal? refusal,
        CancellationToken ct)
    {
        lock (this._gate)
        {
            this.Change(
                this._rows.FindIndex(row => row.Claim == claim.ClaimId),
                row => (row.Review, null, row.Draft with { State = state, Content = claim.Content with { Refusal = refusal ?? claim.Content.Refusal } }));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> PurgeAsync(DateTimeOffset before, CancellationToken ct) => Task.FromResult(0);

    private static string Review(PullRequestReviewKey key) => $"{key.UserId}|{key.ClientId}|{key.Identity.Key}";

    private IReadOnlyList<PullRequestReviewDraft> Read(Func<string, bool> review)
    {
        lock (this._gate)
        {
            return [.. this._rows.Where(row => review(row.Review)).Select(row => row.Draft)];
        }
    }

    private int Find(PullRequestReviewKey key, Guid draftId) =>
        this._rows.FindIndex(row => row.Review == Review(key) && row.Draft.Id == draftId && row.Claim is null);

    private bool Change(
        int index,
        Func<(string Review, Guid? Claim, PullRequestReviewDraft Draft), (string Review, Guid? Claim, PullRequestReviewDraft Draft)> change)
    {
        if (index < 0)
        {
            return false;
        }

        this._rows[index] = change(this._rows[index]);
        return true;
    }
}
