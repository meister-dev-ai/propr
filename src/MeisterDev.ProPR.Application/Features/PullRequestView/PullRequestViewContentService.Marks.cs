// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

public sealed partial class PullRequestViewContentService
{
    /// <summary>
    ///     Reads the reviewed marks of a user on the pull request in the client, with the status of each mark at the current
    ///     head.
    /// </summary>
    /// <remarks>
    ///     A mark at the current head is valid. A mark at an earlier head commit with a diff version stays valid while the
    ///     file list of the pull request gives its file the same diff version, also after a rebase or a force push, and needs
    ///     no read beyond the file list. For a mark without a diff version, ProPR lists the files that changed between its
    ///     head commit and the current head, as the Changes tab does for a comparison, and the mark stays valid when its file
    ///     is not in the list, neither under its path nor as the old path of a renamed file. ProPR compares the
    ///     <see cref="PullRequestReviewMarks.MaxComparedHeads" /> newest such head commits; the marks at older ones, and the
    ///     marks of a read that fails, count as outdated. Without marks, ProPR reads no provider.
    /// </remarks>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="readProvider">
    ///     Whether ProPR may read the provider. False for a platform administrator: the current revision then comes from the
    ///     copy as it is, and the marks at earlier head commits count as outdated.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The marks, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestReviewMarksContent?> GetReviewMarksAsync(
        Guid userId,
        Guid clientId,
        PullRequestIdentity identity,
        bool readProvider,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var store = this.MarkStore();
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var stored = await store.ReadAsync(userId, clientId, identity, ct).ConfigureAwait(false);
        if (stored.Count == 0)
        {
            return new PullRequestReviewMarksContent(PullRequestViewRevision.None, null, null, null, []);
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return Evaluate(stored, MarkChecks.None(PullRequestViewRevision.None) with { Failure = unavailable });
        }

        if (!readProvider)
        {
            var summary = this._options.KeepsCopies ? await copies.ReadSummaryAsync(context.Key!, ct).ConfigureAwait(false) : null;
            return Evaluate(stored, MarkChecks.None(summary?.Revision ?? PullRequestViewRevision.None));
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Evaluate(stored, MarkChecks.None(PullRequestViewRevision.None) with { Failure = overviewFailure, FailureMessage = overview.FailureMessage });
        }

        var checks = MarkChecks.None(CurrentRevision(overview));
        var earlier = stored.Where(mark => !checks.AtHead(mark)).ToList();
        if (earlier.Any(mark => mark.DiffVersion is not null))
        {
            checks = await this.ReadDiffVersionsAsync(context, checks, ct).ConfigureAwait(false);
        }

        foreach (var head in EarlierHeads(earlier.Where(mark => mark.DiffVersion is null)).Take(PullRequestReviewMarks.MaxComparedHeads))
        {
            var changes = await this.ReadChangesPartAsync(context, checks.Current, head, ct).ConfigureAwait(false);
            if (changes.Failure is { } comparisonFailure)
            {
                checks.ChangedSince[head] = null;
                checks = checks with { Failure = checks.Failure ?? comparisonFailure, FailureMessage = checks.FailureMessage ?? changes.FailureMessage };
                continue;
            }

            // A push between the overview read and the comparison makes the comparison end at a newer head than the
            // current one, so it does not decide the marks at the current head.
            checks.ChangedSince[head] = changes.Value!.Revision.Key == checks.Current.Key
                ? changes.Value.Files
                    .SelectMany(file => new[] { file.Path, file.OriginalPath ?? file.Path })
                    .ToHashSet(StringComparer.Ordinal)
                : null;
        }

        return Evaluate(stored, checks);
    }

    /// <summary>
    ///     Marks files of the pull request in the client as reviewed by the user at a head commit, and removes the marks of
    ///     other files.
    /// </summary>
    /// <remarks>
    ///     The head commit is the one of the file list that the user saw. It has to be the current head or a revision in the
    ///     revision list of the pull request, so a mark compares only commits of the pull request. When it is the current
    ///     head, ProPR takes the diff version of each file from the file list of the current revision, from the copy or with
    ///     a live read; the request carries no diff version. A mark at an earlier head commit, and a mark set while ProPR
    ///     cannot read the file list, has no diff version and is checked with a comparison of the two commits. A change that
    ///     only removes marks needs no head commit check.
    /// </remarks>
    /// <param name="userId">The user.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="headSha">The head commit of the file list, in lower case.</param>
    /// <param name="marked">The paths of the files to mark.</param>
    /// <param name="unmarked">The paths of the files whose marks to remove.</param>
    /// <param name="readProvider">
    ///     Whether ProPR may read the provider. False for a platform administrator: ProPR then accepts only the head commit
    ///     of the temporary copy, and the marks have no diff version.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestReviewMarksUpdate> SetReviewMarksAsync(
        Guid userId,
        Guid clientId,
        PullRequestIdentity identity,
        string headSha,
        IReadOnlyCollection<string> marked,
        IReadOnlyCollection<string> unmarked,
        bool readProvider,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(headSha);
        ArgumentNullException.ThrowIfNull(marked);
        var store = this.MarkStore();
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return PullRequestReviewMarksUpdate.NotReached;
        }

        Dictionary<string, string?>? versions = null;
        if (marked.Count > 0)
        {
            var check = readProvider
                ? await this.CheckMarkedHeadAsync(location, identity, headSha, ct).ConfigureAwait(false)
                : await this.CheckMarkedHeadInCopyAsync(location, identity, headSha, ct).ConfigureAwait(false);
            if (check.Outcome is { } refused)
            {
                return refused;
            }

            versions = check.DiffVersions;
        }

        var changes = marked.Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, path => versions?.GetValueOrDefault(path), StringComparer.Ordinal);
        return await store.SetAsync(userId, clientId, identity, headSha, changes, unmarked, clock.GetUtcNow(), ct).ConfigureAwait(false)
            ? PullRequestReviewMarksUpdate.Stored
            : PullRequestReviewMarksUpdate.TooManyMarks;
    }

    // The head commits of the marks, the head of the newest mark first.
    private static IEnumerable<string> EarlierHeads(IEnumerable<PullRequestReviewMark> marks) =>
        marks
            .GroupBy(mark => mark.HeadSha, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Max(mark => mark.MarkedAt))
            .Select(group => group.Key);

    // The diff versions of the files of the whole pull request, by path, or null when the read failed or found a newer
    // revision than the current one.
    private static Dictionary<string, string?>? DiffVersions(PartRead<PullRequestViewChanges> files, PullRequestViewRevision current) =>
        files.Failure is null && files.Value!.Revision.Key == current.Key
            ? files.Value.Files
                .GroupBy(file => file.Path, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => PullRequestReviewMarks.DiffVersionOf(group.First()), StringComparer.Ordinal)
            : null;

    // A mark is valid at the current head. At an earlier head commit, a mark with a diff version is valid when the file
    // list gives its file the same diff version, and a mark without one when the comparison with its head commit succeeded
    // and does not list its file. The comparison "Since my last review" uses the newest mark that is not at the current
    // head, so it keeps showing the files of the last push after the user marks one of them at the new head.
    private static PullRequestReviewMarksContent Evaluate(IReadOnlyList<PullRequestReviewMark> stored, MarkChecks checks)
    {
        bool Valid(PullRequestReviewMark mark)
        {
            if (checks.AtHead(mark))
            {
                return true;
            }

            if (mark.DiffVersion is not null)
            {
                return checks.DiffVersions?.GetValueOrDefault(mark.FilePath) is { } current &&
                       string.Equals(current, mark.DiffVersion, StringComparison.Ordinal);
            }

            return checks.ChangedSince.TryGetValue(mark.HeadSha, out var changed) && changed is not null && !changed.Contains(mark.FilePath);
        }

        var states = stored
            .OrderBy(mark => mark.FilePath, StringComparer.Ordinal)
            .Select(mark => new PullRequestReviewMarkState(
                mark.FilePath,
                mark.HeadSha,
                mark.MarkedAt,
                Valid(mark) ? PullRequestReviewMarkStatus.Valid : PullRequestReviewMarkStatus.Outdated))
            .ToList();
        var lastMarked = stored
            .Where(mark => !checks.AtHead(mark))
            .OrderByDescending(mark => mark.MarkedAt)
            .Select(mark => mark.HeadSha)
            .FirstOrDefault();
        return new PullRequestReviewMarksContent(checks.Current, lastMarked, checks.Failure, checks.FailureMessage, states);
    }

    // Reads the file list of the current revision for the marks with a diff version. A failed read leaves those marks
    // outdated and reports the failure.
    private async Task<MarkChecks> ReadDiffVersionsAsync(LiveContext context, MarkChecks checks, CancellationToken ct)
    {
        var files = await this.ReadChangesPartAsync(context, checks.Current, null, ct).ConfigureAwait(false);
        return checks with
        {
            DiffVersions = DiffVersions(files, checks.Current),
            Failure = files.Failure,
            FailureMessage = files.FailureMessage,
        };
    }

    // Checks that the head commit of a change of the marks is the current head or a revision of the pull request. At the
    // current head, the check returns the diff versions of the file list, or none when ProPR cannot read the file list.
    private async Task<MarkedHeadCheck> CheckMarkedHeadAsync(
        PullRequestViewLocation location,
        PullRequestIdentity identity,
        string headSha,
        CancellationToken ct)
    {
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is not null)
        {
            return new MarkedHeadCheck(PullRequestReviewMarksUpdate.RevisionUnreadable, null);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is not null)
        {
            return new MarkedHeadCheck(PullRequestReviewMarksUpdate.RevisionUnreadable, null);
        }

        var current = CurrentRevision(overview);
        if (string.Equals(current.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
        {
            var files = await this.ReadChangesPartAsync(context, current, null, ct).ConfigureAwait(false);
            return new MarkedHeadCheck(null, DiffVersions(files, current));
        }

        var revisions = await this.ReadRevisionsPartAsync(context, current, ct).ConfigureAwait(false);
        if (revisions.Failure is not null)
        {
            return new MarkedHeadCheck(PullRequestReviewMarksUpdate.RevisionUnreadable, null);
        }

        return revisions.Value!.Contains(headSha)
            ? new MarkedHeadCheck(null, null)
            : new MarkedHeadCheck(PullRequestReviewMarksUpdate.UnknownRevision, null);
    }

    // A platform administrator reads no provider for the marks, so ProPR accepts only the head commit of the revision that
    // the temporary copy holds, which a read with access to the content stored.
    private async Task<MarkedHeadCheck> CheckMarkedHeadInCopyAsync(
        PullRequestViewLocation location,
        PullRequestIdentity identity,
        string headSha,
        CancellationToken ct)
    {
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        var summary = context.Failure is null && this._options.KeepsCopies
            ? await copies.ReadSummaryAsync(context.Key!, ct).ConfigureAwait(false)
            : null;
        return string.Equals(summary?.Revision.HeadSha, headSha, StringComparison.OrdinalIgnoreCase)
            ? new MarkedHeadCheck(null, null)
            : new MarkedHeadCheck(PullRequestReviewMarksUpdate.UnknownRevision, null);
    }

    private IPullRequestReviewMarkStore MarkStore() =>
        marks ?? throw new InvalidOperationException("The reviewed marks of the PR view need the database of ProPR.");

    // The outcome of the check of a marked head commit: null when the head is accepted, and the diff versions of the
    // files at an accepted current head.
    private sealed record MarkedHeadCheck(PullRequestReviewMarksUpdate? Outcome, Dictionary<string, string?>? DiffVersions);

    // What decides the status of the marks: the current revision, the diff versions of its file list, the files that
    // changed since each compared head commit (null for a comparison that failed), and the first failure.
    private sealed record MarkChecks(
        PullRequestViewRevision Current,
        IReadOnlyDictionary<string, string?>? DiffVersions,
        Dictionary<string, HashSet<string>?> ChangedSince,
        PullRequestViewLiveFailure? Failure,
        string? FailureMessage)
    {
        public static MarkChecks None(PullRequestViewRevision current) =>
            new(current, null, new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase), null, null);

        public bool AtHead(PullRequestReviewMark mark) =>
            this.Current.HeadSha is not null && string.Equals(mark.HeadSha, this.Current.HeadSha, StringComparison.OrdinalIgnoreCase);
    }
}
