// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestIndexDetailScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly PullRequestIndexOptions _options = new();

    [Fact]
    public void ANeverReadPullRequest_IsDueAsChanged()
    {
        var entry = Entry(1, updatedAt: Now.AddDays(-3));

        Assert.Equal(PullRequestIndexDetailReason.Changed, PullRequestIndexDetailSchedule.Reason(entry, Now, this._options));
    }

    [Fact]
    public void ANewUpdateTimeWithTheSameHead_StaysDueUntilAReadForThatUpdateTimeSucceeded()
    {
        var read = Entry(1, updatedAt: Now.AddHours(-1), detailsAt: Now.AddHours(-2), detailsUpdatedAt: Now.AddHours(-3));
        var failed = read with { DetailsAttemptedAt = Now.AddSeconds(-10) };

        Assert.Equal(PullRequestIndexDetailReason.Changed, PullRequestIndexDetailSchedule.Reason(read, Now, this._options));
        Assert.Equal(PullRequestIndexDetailReason.Changed, PullRequestIndexDetailSchedule.Reason(failed, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(read with { DetailsUpdatedAt = read.Item.UpdatedAt }, Now, this._options));
    }

    [Fact]
    public void ANewHead_IsDueAsChanged()
    {
        var entry = Entry(1, updatedAt: Now.AddDays(-2), detailsAt: Now.AddDays(-2), detailsHeadSha: "old");

        Assert.Equal(PullRequestIndexDetailReason.Changed, PullRequestIndexDetailSchedule.Reason(entry, Now, this._options));
    }

    [Fact]
    public void MergedAndClosedPullRequests_AreNeverDue()
    {
        var merged = Entry(1, updatedAt: Now, state: CodeReviewState.Merged);
        var closed = Entry(2, updatedAt: Now, state: CodeReviewState.Closed);

        Assert.Null(PullRequestIndexDetailSchedule.Reason(merged, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(closed, Now, this._options));
    }

    [Fact]
    public void ARunningBuild_IsReadAgainByEveryForcedRefresh()
    {
        // A forced refresh comes at most every 30 seconds; a read 20 seconds ago is repeated, a read 10 seconds ago is not.
        var entry = Entry(1, updatedAt: Now.AddDays(-2), detailsAt: Now.AddSeconds(-20), build: PullRequestBuildStatus.Pending);

        Assert.Equal(PullRequestIndexDetailReason.BuildRunning, PullRequestIndexDetailSchedule.Reason(entry, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(entry with { DetailsAttemptedAt = Now.AddSeconds(-10) }, Now, this._options));
    }

    [Fact]
    public void APushWithoutBuild_IsReadAgainByEveryForcedRefresh()
    {
        var entry = Entry(1, updatedAt: Now.AddMinutes(-5), detailsAt: Now.AddSeconds(-20));

        Assert.Equal(PullRequestIndexDetailReason.BuildRunning, PullRequestIndexDetailSchedule.Reason(entry, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(entry with { DetailsAttemptedAt = Now.AddSeconds(-10) }, Now, this._options));
    }

    [Fact]
    public void AFinishedBuild_IsNotReadAgainByAForcedRefreshBeforeTheRecheckInterval()
    {
        var entry = Entry(1, updatedAt: Now.AddMinutes(-5), detailsAt: Now.AddMinutes(-3), build: PullRequestBuildStatus.Failed);

        Assert.Null(PullRequestIndexDetailSchedule.Reason(entry, Now, this._options));
    }

    [Fact]
    public void APullRequestWithoutBuild_IsDueInsideTheStartWindow_CountedFromTheLaterOfUpdateTimeAndFirstSightOfTheHead()
    {
        var old = Entry(1, updatedAt: Now.AddDays(-20), detailsAt: Now.AddMinutes(-3));
        var newHead = old with { HeadSeenAt = Now.AddMinutes(-10) };
        var headSeenLongAgo = old with { HeadSeenAt = Now.AddHours(-1) };

        Assert.Null(PullRequestIndexDetailSchedule.Reason(old, Now, this._options));
        Assert.Equal(PullRequestIndexDetailReason.BuildRunning, PullRequestIndexDetailSchedule.Reason(newHead, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(headSeenLongAgo, Now, this._options));
    }

    [Theory]
    [InlineData(PullRequestBuildStatus.Succeeded)]
    [InlineData(PullRequestBuildStatus.Failed)]
    public void AFinishedBuild_IsReadAgainAfterTheRecheckInterval_WhileTheLastChangeIsInsideTheRecheckWindow(PullRequestBuildStatus build)
    {
        var recent = Entry(1, updatedAt: Now.AddDays(-6), detailsAt: Now.AddMinutes(-31), build: build);
        var old = Entry(2, updatedAt: Now.AddDays(-8), detailsAt: Now.AddMinutes(-31), build: build);

        Assert.Equal(PullRequestIndexDetailReason.FinishedBuildRecheck, PullRequestIndexDetailSchedule.Reason(recent, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(recent with { DetailsAttemptedAt = Now.AddMinutes(-29) }, Now, this._options));
        Assert.Null(PullRequestIndexDetailSchedule.Reason(old, Now, this._options));
    }

    [Fact]
    public void SelectDue_ReadsChangedPullRequestsFirst_ThenRunningBuilds_ThenRechecks_EachLeastRecentlyRequestedFirst()
    {
        var options = new PullRequestIndexOptions { MaxDetailsPerRefresh = 5 };
        var recheck = Entry(1, updatedAt: Now.AddDays(-1), detailsAt: Now.AddHours(-2), build: PullRequestBuildStatus.Succeeded);
        var runningRecent = Entry(2, updatedAt: Now.AddDays(-1), detailsAt: Now.AddMinutes(-3), build: PullRequestBuildStatus.Pending);
        var runningOld = Entry(3, updatedAt: Now.AddDays(-2), detailsAt: Now.AddMinutes(-20), build: PullRequestBuildStatus.Pending);
        var changed = Entry(4, updatedAt: Now.AddDays(-30));
        var failedChanged = Entry(5, updatedAt: Now.AddMinutes(-1)) with { DetailsAttemptedAt = Now.AddMinutes(-3) };
        var notDue = Entry(6, updatedAt: Now.AddDays(-30), detailsAt: Now.AddDays(-29), build: PullRequestBuildStatus.Succeeded);

        var due = PullRequestIndexDetailSchedule.SelectDue([recheck, runningRecent, runningOld, changed, failedChanged, notDue], Now, options);

        Assert.Equal(new[] { 4, 5, 3, 2, 1 }, due.Select(entry => entry.Item.Number));
    }

    [Fact]
    public void SelectDue_StopsAtTheLimit_SoTheRemainingPullRequestsWaitForTheNextRefresh()
    {
        var options = new PullRequestIndexOptions { MaxDetailsPerRefresh = 2 };
        var entries = Enumerable.Range(1, 4).Select(number => Entry(number, updatedAt: Now.AddMinutes(-number))).ToList();

        var due = PullRequestIndexDetailSchedule.SelectDue(entries, Now, options);

        Assert.Equal(new[] { 1, 2 }, due.Select(entry => entry.Item.Number));
    }

    [Fact]
    public void HeadSeenAt_KeepsTheTimeOfTheFirstSight_AndMovesWithANewHead()
    {
        var stored = Entry(1, updatedAt: Now.AddDays(-5)) with { HeadSeenAt = Now.AddDays(-4) };

        Assert.Equal(Now.AddDays(-4), PullRequestIndexDetailSchedule.HeadSeenAt(stored, stored.Item, Now));
        Assert.Equal(Now, PullRequestIndexDetailSchedule.HeadSeenAt(stored, stored.Item with { HeadSha = "new" }, Now));
        Assert.Equal(Now.AddDays(-5), PullRequestIndexDetailSchedule.HeadSeenAt(null, stored.Item, Now));
    }

    // An entry whose details were read for its update time and head unless the arguments say otherwise.
    private static PullRequestIndexEntry Entry(
        int number,
        DateTimeOffset updatedAt,
        DateTimeOffset? detailsAt = null,
        PullRequestBuildStatus build = PullRequestBuildStatus.None,
        CodeReviewState state = CodeReviewState.Open,
        string detailsHeadSha = "head",
        DateTimeOffset? detailsUpdatedAt = null)
    {
        var item = new PullRequestIndexItem(
            number, number.ToString(CultureInfo.InvariantCulture), $"Change {number}", state, null, updatedAt.AddDays(-1), updatedAt, null,
            "feature", "main", "head", null, null, null);
        return new PullRequestIndexEntry(
            Guid.Empty, item, build, [], detailsAt, detailsAt is null ? null : detailsHeadSha,
            detailsAt is null ? null : detailsUpdatedAt ?? updatedAt, detailsAt, updatedAt);
    }
}
