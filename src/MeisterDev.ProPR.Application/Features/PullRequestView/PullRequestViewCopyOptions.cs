// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The rules of the temporary copy that ProPR keeps of a pull request the PR view read live.</summary>
/// <remarks>
///     Only the idle time is a setting. The freshness, the refresh interval and the size limits are constants, because
///     they protect the provider and the database and an installation has no reason to change them.
/// </remarks>
public sealed class PullRequestViewCopyOptions
{
    /// <summary>The setting that sets the idle time in minutes.</summary>
    public const string IdleMinutesSetting = "PULL_REQUEST_VIEW_COPY_IDLE_MINUTES";

    /// <summary>The idle time in minutes when the setting is absent.</summary>
    public const int DefaultIdleMinutes = 15;

    /// <summary>The largest idle time in minutes that the setting accepts.</summary>
    public const int MaxIdleMinutes = 1440;

    /// <summary>The most content that ProPR stores for one copy, in bytes.</summary>
    public const long MaxCopyBytes = 32L * 1024 * 1024;

    /// <summary>The largest diff of one file that ProPR stores in a copy, in bytes.</summary>
    public const long MaxDiffBytes = 2L * 1024 * 1024;

    /// <summary>
    ///     The longest file path of a diff part, in characters, as the column of the part allows it. ProPR reads the diff of
    ///     a file with a longer path live on every request.
    /// </summary>
    public const int MaxFilePathLength = 1024;

    /// <summary>How long a stored part counts as current before an endpoint reads the provider again.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);

    /// <summary>The shortest time between two forced refreshes of one copy.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    /// <summary>The longest age of the stored view time from which a further view writes it again.</summary>
    public static readonly TimeSpan MaxViewedWriteInterval = TimeSpan.FromSeconds(60);

    /// <summary>How long one instance holds the provider read of a copy before another instance may take it over.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>The interval of the worker that deletes idle copies and the copies of inactive connections.</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     The time after the last view at which ProPR deletes a copy. <see cref="TimeSpan.Zero" /> keeps no copy, and
    ///     every request reads the provider.
    /// </summary>
    public TimeSpan IdleTime { get; set; } = TimeSpan.FromMinutes(DefaultIdleMinutes);

    /// <summary>Whether ProPR stores copies at all.</summary>
    public bool KeepsCopies => this.IdleTime > TimeSpan.Zero;

    /// <summary>
    ///     The age of the stored view time from which a further view writes it again: one minute, and half the idle time
    ///     when the idle time is shorter than two minutes. With an idle time of zero the interval is zero, so the purge
    ///     deletes every copy.
    /// </summary>
    /// <remarks>
    ///     A busy page reads a copy several times a minute, so not every view is written. A view within this interval after
    ///     the stored view time is not recorded, and the purge therefore waits for the idle time plus this interval; see
    ///     <see cref="IdleBefore" />.
    /// </remarks>
    public TimeSpan ViewedWriteInterval => this.IdleTime / 2 < MaxViewedWriteInterval ? this.IdleTime / 2 : MaxViewedWriteInterval;

    /// <summary>
    ///     Returns the time before which the stored view time of a copy makes the copy idle. The purge allows for the views
    ///     that the write interval did not record, so it deletes a copy at the earliest after the idle time since its last
    ///     view.
    /// </summary>
    /// <param name="now">The time of the purge.</param>
    public DateTimeOffset IdleBefore(DateTimeOffset now) => now - this.IdleTime - this.ViewedWriteInterval;

    /// <summary>Whether a part of the given size may be stored in a copy that already holds the given amount of content.</summary>
    /// <param name="kind">The part, one of <see cref="PullRequestViewCopyParts" />.</param>
    /// <param name="size">The size of the part in plain text, in bytes.</param>
    /// <param name="storedElsewhere">The size of the content the other parts of the copy hold, in bytes.</param>
    public static bool Fits(string kind, long size, long storedElsewhere) =>
        storedElsewhere + size <= MaxCopyBytes && (!PullRequestViewCopyParts.IsDiff(kind) || size <= MaxDiffBytes);

    /// <summary>
    ///     Returns the idle time for a configured number of minutes: the value itself from 0 to
    ///     <see cref="MaxIdleMinutes" />, and the default for an absent or negative value or one above the maximum.
    /// </summary>
    /// <param name="minutes">The configured number of minutes, or null when the setting is absent or unreadable.</param>
    public static TimeSpan IdleTimeFor(int? minutes) =>
        minutes is >= 0 and <= MaxIdleMinutes and var accepted
            ? TimeSpan.FromMinutes(accepted)
            : TimeSpan.FromMinutes(DefaultIdleMinutes);
}
