// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>Why the build status and the votes of an open pull request are read in a refresh.</summary>
public enum PullRequestIndexDetailReason
{
    /// <summary>The details were never read successfully for the current head and update time.</summary>
    Changed = 0,

    /// <summary>A build runs, or the head changed recently and no build is shown yet.</summary>
    BuildRunning = 1,

    /// <summary>A succeeded or failed build of a recently changed pull request, read again because CI can run it again.</summary>
    FinishedBuildRecheck = 2,
}

/// <summary>
///     Decides which open pull requests of a refresh get their build status and votes read, and in which order, within
///     <see cref="PullRequestIndexOptions.MaxDetailsPerRefresh" />.
/// </summary>
/// <remarks>
///     A pull request whose details were never read for its current head and update time comes first, so a changed pull
///     request does not wait behind builds that keep running. Within each reason the pull request whose details ProPR
///     requested least recently comes first, so a request that keeps failing does not hold back the others.
/// </remarks>
public static class PullRequestIndexDetailSchedule
{
    /// <summary>Selects the entries whose details the refresh reads, in the order of the reads.</summary>
    /// <param name="entries">The open and draft pull requests of the source, and the pull requests the refresh read.</param>
    /// <param name="now">The time of the refresh.</param>
    /// <param name="options">The limits and time windows.</param>
    public static IReadOnlyList<PullRequestIndexEntry> SelectDue(
        IEnumerable<PullRequestIndexEntry> entries,
        DateTimeOffset now,
        PullRequestIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(options);
        return entries
            .Select(entry => (Entry: entry, Reason: Reason(entry, now, options)))
            .Where(candidate => candidate.Reason is not null)
            .OrderBy(candidate => candidate.Reason)
            .ThenBy(candidate => candidate.Entry.DetailsAttemptedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(candidate => LastChange(candidate.Entry))
            .ThenByDescending(candidate => candidate.Entry.Item.Number)
            .Take(Math.Max(0, options.MaxDetailsPerRefresh))
            .Select(candidate => candidate.Entry)
            .ToList();
    }

    /// <summary>Returns why the details of the entry are due, or null when they are not due.</summary>
    public static PullRequestIndexDetailReason? Reason(PullRequestIndexEntry entry, DateTimeOffset now, PullRequestIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(options);
        if (entry.Item.State is not (CodeReviewState.Open or CodeReviewState.Draft))
        {
            return null;
        }

        if (entry.DetailsAt is null ||
            !string.Equals(entry.DetailsHeadSha, entry.Item.HeadSha, StringComparison.Ordinal) ||
            entry.DetailsUpdatedAt != entry.Item.UpdatedAt)
        {
            return PullRequestIndexDetailReason.Changed;
        }

        var requestedAt = entry.DetailsAttemptedAt ?? entry.DetailsAt.Value;

        // CI posts its first status a while after a push, and the status changes neither the head nor the update time.
        // Azure DevOps has no update time for an active pull request, so the time ProPR first listed the head counts
        // as a change as well.
        var lastChange = LastChange(entry);
        if (entry.BuildStatus == PullRequestBuildStatus.Pending ||
            (entry.BuildStatus == PullRequestBuildStatus.None && lastChange >= now - options.BuildStartWindow))
        {
            // A forced refresh comes at most once per forced refresh interval. A running build that may be read again
            // after half of that interval is read by every forced refresh and by every scheduled refresh.
            return requestedAt <= now - options.ForcedRefreshInterval / 2 ? PullRequestIndexDetailReason.BuildRunning : null;
        }

        if (entry.BuildStatus is PullRequestBuildStatus.Succeeded or PullRequestBuildStatus.Failed &&
            lastChange >= now - options.FinishedBuildRecheckWindow &&
            requestedAt <= now - options.FinishedBuildRecheckInterval)
        {
            return PullRequestIndexDetailReason.FinishedBuildRecheck;
        }

        return null;
    }

    /// <summary>
    ///     The time ProPR first listed the current head of a pull request that it already knew, or the update time of the
    ///     listed pull request.
    /// </summary>
    /// <param name="previous">The stored entry, or null when ProPR lists the pull request for the first time.</param>
    /// <param name="item">The pull request as the refresh listed it.</param>
    /// <param name="now">The time of the refresh.</param>
    /// <remarks>
    ///     A pull request that ProPR lists for the first time takes its update time, so the first refresh of a repository
    ///     does not read the build of every open pull request without a build again for the length of the start window.
    /// </remarks>
    public static DateTimeOffset HeadSeenAt(PullRequestIndexEntry? previous, PullRequestIndexItem item, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (previous is null)
        {
            return item.UpdatedAt;
        }

        return string.Equals(previous.Item.HeadSha, item.HeadSha, StringComparison.Ordinal)
            ? previous.HeadSeenAt ?? previous.Item.UpdatedAt
            : now;
    }

    private static DateTimeOffset LastChange(PullRequestIndexEntry entry) =>
        entry.HeadSeenAt is { } seen && seen > entry.Item.UpdatedAt ? seen : entry.Item.UpdatedAt;
}
