// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Support;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

public sealed partial class PullRequestCommentService
{
    // The refusals that concern the token of the user. A user can collect drafts before adding a token.
    private static readonly string[] TokenRefusals =
        [PullRequestWriteRefusals.PersonalTokensDisabled, PullRequestWriteRefusals.NoCoveringToken, PullRequestWriteRefusals.TokenRefused];

    /// <summary>
    ///     Checks the target of a draft against the pull request as it is now: the role of the user, the thread of a reply or
    ///     a status change, and the lines of a comment on lines. The token of the user is checked when the draft is posted.
    /// </summary>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="draft">What the draft writes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     The draft with the text of its lines, or the refusal. Null when the client is not active or does not reach the pull
    ///     request.
    /// </returns>
    public async Task<(PullRequestReviewDraftContent Draft, PullRequestCommentOutcome? Refusal)?> CheckDraftAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestReviewDraftContent draft,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(draft);
        var scope = await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return null;
        }

        var writer = this.WriterFor(identity.Provider);
        var check = await this.CheckAsync(caller, scope, writer, ct).ConfigureAwait(false);
        if (check.Refusal is { } refused && !TokenRefusals.Contains(refused.Code))
        {
            return (draft, PullRequestCommentOutcome.Refused(refused.Code, refused.Message, null, null, null));
        }

        if (draft.ThreadKey is { } threadKey)
        {
            var thread = await this.LocateThreadAsync(scope, writer!, draft.Action, threadKey, ct).ConfigureAwait(false);
            return (draft, Outcome(thread.Refusal));
        }

        if (draft.Anchor is not { } anchor)
        {
            return (draft, null);
        }

        var lines = await this.CheckAnchorAsync(scope, anchor, null, ct).ConfigureAwait(false);
        return lines.Refusal is null
            ? (draft with { AnchoredLines = [.. LinesOf(anchor, lines.Diff!).Select(line => line.Text)] }, null)
            : (draft, Outcome(lines.Refusal));

        static PullRequestCommentOutcome? Outcome(Refusal? refusal) =>
            refusal is null
                ? null
                : PullRequestCommentOutcome.Refused(refusal.Code, refusal.Message, refusal.RetryAfter, refusal.ProviderStatus, refusal.Revision);
    }

    /// <summary>Posts a draft with the checks of every other comment of the user.</summary>
    /// <remarks>
    ///     When the pull request has another revision than the one of the draft, a comment on lines follows its lines to the
    ///     current revision. Lines with the same numbers and the same text win. ProPR refuses the comment with
    ///     <see cref="PullRequestCommentRefusals.RevisionChanged" /> when the diff of the current revision does not contain the
    ///     text at all, or only at several other places.
    /// </remarks>
    /// <param name="caller">The user and whether the role in the client allows writing.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="draft">What the draft writes.</param>
    /// <param name="readAgain">
    ///     Whether to read the conversation again after the write. A caller that posts several drafts calls
    ///     <see cref="ReadAfterDraftsAsync" /> after the last one instead.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public Task<PullRequestCommentOutcome?> PostDraftAsync(
        PullRequestCommentCaller caller,
        Guid clientId,
        PullRequestIdentity identity,
        PullRequestReviewDraftContent draft,
        bool readAgain,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return draft.Action switch
        {
            PullRequestCommentAction.Post => this.WriteAsync(
                caller, clientId, identity, draft.Action, null,
                (writer, input, token) => writer.PostGeneralAsync(input.Target, input.Credential, draft.Text!, token),
                ct, readAgain: readAgain),
            PullRequestCommentAction.PostLine => this.WriteAsync(
                caller, clientId, identity, draft.Action, null,
                (writer, input, token) =>
                    writer.PostFileThreadAsync(input.Target, input.Credential, input.Anchor!, BuildLineBody(draft.Text!, draft.Anchor!.Quote), token),
                ct, lineRequest: draft.Anchor, anchoredLines: draft.AnchoredLines, readAgain: readAgain),
            PullRequestCommentAction.Reply => this.WriteAsync(
                caller, clientId, identity, draft.Action, draft.ThreadKey,
                (writer, input, token) => writer.ReplyAsync(input.Target, input.Credential, input.Thread!, draft.Text!, token),
                ct, readAgain: readAgain),
            PullRequestCommentAction.Status => this.WriteAsync(
                caller, clientId, identity, draft.Action, draft.ThreadKey,
                async (writer, input, token) =>
                {
                    await writer.SetStatusAsync(input.Target, input.Credential, input.Thread!, draft.Status!, token).ConfigureAwait(false);
                    return new PullRequestCommentWritten(null, input.Thread!.ThreadId);
                },
                ct, draft.Status, readAgain: readAgain),
            _ => throw new ArgumentOutOfRangeException(nameof(draft), draft.Action, "A draft cannot hold this action."),
        };
    }

    /// <summary>Reads the conversation again after several drafts were posted.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state of the pull request, or null when ProPR could not read it.</returns>
    public async Task<PullRequestViewState?> ReadAfterDraftsAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        try
        {
            return await access.LocateAsync(clientId, identity, ct).ConfigureAwait(false) is { Target: not null } scope
                ? await content.AfterWriteAsync(scope, ct).ConfigureAwait(false)
                : null;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            LogReadAgainFailed(logger, exception);
            return null;
        }
    }

    // The same lines at the current revision. Lines that kept their place win over equal lines elsewhere in the diff.
    private async Task<AnchorCheck> FollowLinesAsync(
        PullRequestViewWriteScope scope,
        PullRequestLineCommentRequest request,
        IReadOnlyList<string> anchoredLines,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        var read = await content.ReadFileForWriteAsync(scope, revision.Key, request.Path, ct).ConfigureAwait(false);
        if (read.Failure is not null)
        {
            return AnchorCheck.Refused(NotLiveRefusal());
        }

        var places = PlacesOf(anchoredLines, request.Side, read.Diff?.UnifiedDiff);
        var first = request.StartLine ?? request.Line;
        var place = places.FirstOrDefault(lines => NumberOf(lines[0], request.Side) == first) ?? (places.Count == 1 ? places[0] : null);
        if (place is null)
        {
            return AnchorCheck.Refused(
                new Refusal(
                    PullRequestCommentRefusals.RevisionChanged,
                    "The lines of this comment changed since you wrote it. Post it as a general comment, or choose the lines again.",
                    Revision: read.Revision));
        }

        var last = place[^1];
        var moved = request with
        {
            RevisionKey = revision.Key,
            Line = NumberOf(last, request.Side)!.Value,
            StartLine = request.StartLine is null ? null : NumberOf(place[0], request.Side),
            OldLine = request.OldLine is null ? null : last.OldLine,
        };
        return await this.CheckAnchorAsync(scope, moved, null, ct).ConfigureAwait(false);
    }

    // Every run of consecutive lines on the side that holds the texts.
    private static List<List<UnifiedDiffLine>> PlacesOf(IReadOnlyList<string> texts, PullRequestDiffSide side, string? diff)
    {
        var lines = UnifiedDiffHunks.Lines(diff).Where(line => NumberOf(line, side) is not null).ToList();
        return
        [
            .. Enumerable.Range(0, Math.Max(0, lines.Count - texts.Count + 1))
                .Where(start => NumberOf(lines[start + texts.Count - 1], side) - NumberOf(lines[start], side) == texts.Count - 1 &&
                                Enumerable.Range(0, texts.Count).All(offset => lines[start + offset].Text == texts[offset]))
                .Select(start => lines.GetRange(start, texts.Count)),
        ];
    }

    private static IEnumerable<UnifiedDiffLine> LinesOf(PullRequestLineCommentRequest anchor, string diff) =>
        UnifiedDiffHunks.Lines(diff).Where(line =>
            NumberOf(line, anchor.Side) is { } number && number >= (anchor.StartLine ?? anchor.Line) && number <= anchor.Line);

    private static int? NumberOf(UnifiedDiffLine line, PullRequestDiffSide side) => side == PullRequestDiffSide.Old ? line.OldLine : line.NewLine;
}
