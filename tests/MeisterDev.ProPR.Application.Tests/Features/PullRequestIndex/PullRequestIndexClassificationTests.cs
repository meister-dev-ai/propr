// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Time.Testing;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestIndexClassificationTests
{
    private const string Acme = "https://dev.azure.com/acme";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly PullRequestIndexTeam Payments = new("t-payments", "Payments", "Shop");
    private static readonly PullRequestIndexTeam Platform = new("t-platform", "Platform", "Shop");
    private readonly PullRequestIndexOptions _options = new();

    [Fact]
    public void ATeam_OwnsItsPath_AndThePathsBelowItOnlyWhenItIncludesChildren()
    {
        var exact = new PullRequestTeamArea(Payments, @"Shop\Payments", false);
        var withChildren = exact with { IncludesChildren = true };

        Assert.True(exact.Covers(@"shop\payments"));
        Assert.False(exact.Covers(@"Shop\Payments\Refunds"));
        Assert.True(withChildren.Covers(@"Shop\Payments\Refunds"));
        Assert.False(withChildren.Covers(@"Shop\Payments-Legacy"));
        Assert.False(withChildren.Covers("Shop"));
    }

    [Fact]
    public void Classify_ListsEachAreaPathOnce_WithTheTeamsOfTheProjectOfEachWorkItem()
    {
        var other = new PullRequestIndexTeam("t-other", "Other", "Intranet");
        var teamAreas = new Dictionary<string, IReadOnlyList<PullRequestTeamArea>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Shop"] = [new(Payments, @"Shop\Payments", false), new(Platform, "Shop", true)],
            ["Intranet"] = [new(other, @"Shop\Payments", false)],
        };
        var item = Item(1, CodeReviewState.Open, Now.AddHours(-1), "head1");

        var classification = PullRequestIndexAreaPaths.Classify(
            [new(1, @"Shop\Payments", "Shop"), new(2, @"shop\payments", "shop"), new(3, @"Shop\Web", "Shop")],
            teamAreas,
            item,
            Now);

        Assert.Equal(new[] { @"Shop\Payments", @"Shop\Web" }, classification.AreaPaths);
        Assert.Equal(new[] { Payments, Platform }, classification.Teams);
        Assert.Equal(Now, classification.ReadAt);
        Assert.Equal("head1", classification.HeadSha);
        Assert.Equal(item.UpdatedAt, classification.UpdatedAt);
    }

    [Fact]
    public void WithParents_ListsEveryLevelOfThePathsOnce_InTheSpellingThatCameFirst()
    {
        Assert.Equal(
            new[] { "Intranet", "Shop", @"Shop\Payments", @"Shop\Payments\Refunds", @"Shop\Web" },
            PullRequestIndexAreaPaths.WithParents([@"Shop\Payments\Refunds", @"Shop\Web", "Intranet", @"shop\payments"]));
    }

    [Fact]
    public void ANeverClassifiedPullRequest_IsDueFirst_WhetherOpenOrMerged()
    {
        Assert.Equal(0, PullRequestIndexClassificationSchedule.Rank(Entry(1, CodeReviewState.Open), Now, this._options));
        Assert.Equal(0, PullRequestIndexClassificationSchedule.Rank(Entry(2, CodeReviewState.Merged), Now, this._options));
    }

    [Fact]
    public void AnOpenPullRequest_IsDueWhenItsHeadOrUpdateTimeChanged_OrWhenTheIntervalPassed()
    {
        var read = Entry(1, CodeReviewState.Open, readAt: Now.AddMinutes(-5));

        Assert.Null(PullRequestIndexClassificationSchedule.Rank(read, Now, this._options));
        Assert.Equal(1, PullRequestIndexClassificationSchedule.Rank(read with { Item = read.Item with { HeadSha = "head2" } }, Now, this._options));
        Assert.Equal(
            1, PullRequestIndexClassificationSchedule.Rank(read with { Item = read.Item with { UpdatedAt = Now.AddMinutes(-1) } }, Now, this._options));
        Assert.Equal(2, PullRequestIndexClassificationSchedule.Rank(read, Now.AddMinutes(5), this._options));
        Assert.Equal(2, PullRequestIndexClassificationSchedule.Rank(read, Now, new PullRequestIndexOptions { ClassificationInterval = TimeSpan.Zero }));
    }

    [Fact]
    public void AClassifiedMergedPullRequest_IsNeverDueAgain()
    {
        var merged = Entry(1, CodeReviewState.Merged, readAt: Now.AddDays(-3));

        Assert.Null(PullRequestIndexClassificationSchedule.Rank(merged, Now, this._options));
        Assert.Null(PullRequestIndexClassificationSchedule.Rank(merged with { Item = merged.Item with { HeadSha = "head2" } }, Now, this._options));
    }

    [Fact]
    public void AFailedRead_WaitsForTheInterval_AndKeepsTheReasonAfterwards()
    {
        var never = Entry(1, CodeReviewState.Open) with { ClassificationAttemptedAt = Now.AddMinutes(-5) };
        var changed = Entry(2, CodeReviewState.Open, readAt: Now.AddHours(-1)) with { ClassificationAttemptedAt = Now.AddMinutes(-5) };
        changed = changed with { Item = changed.Item with { HeadSha = "head2" } };

        Assert.Null(PullRequestIndexClassificationSchedule.Rank(never, Now, this._options));
        Assert.Null(PullRequestIndexClassificationSchedule.Rank(changed, Now, this._options));
        Assert.Equal(0, PullRequestIndexClassificationSchedule.Rank(never, Now.AddMinutes(5), this._options));
        Assert.Equal(1, PullRequestIndexClassificationSchedule.Rank(changed, Now.AddMinutes(5), this._options));
    }

    [Fact]
    public void TheSelection_TakesAtMostTheLimit_InTheOrderOfTheReasons()
    {
        var stale = Entry(1, CodeReviewState.Open, readAt: Now.AddMinutes(-30));
        var changed = Entry(2, CodeReviewState.Open, readAt: Now.AddMinutes(-1));
        changed = changed with { Item = changed.Item with { HeadSha = "head2" } };
        var newer = Entry(3, CodeReviewState.Merged, updatedAt: Now.AddMinutes(-2));
        var older = Entry(4, CodeReviewState.Open, updatedAt: Now.AddHours(-2));
        var options = new PullRequestIndexOptions { MaxClassificationsPerRefresh = 3 };

        var due = PullRequestIndexClassificationSchedule.SelectDue([stale, changed, older, newer], Now, options);

        Assert.Equal(new[] { 3, 4, 2 }, due.Select(entry => entry.Item.Number));
    }

    [Fact]
    public async Task TheTeamAreaCache_KeepsASuccessfulReadForItsDuration_AndNoFailedRead()
    {
        var clock = new FakeTimeProvider(Now);
        var cache = new PullRequestTeamAreaCache(clock);
        var connection = Guid.NewGuid();
        var reads = 0;

        Task<IReadOnlyList<PullRequestTeamArea>> Read()
        {
            reads++;
            return Task.FromResult<IReadOnlyList<PullRequestTeamArea>>([new(Payments, @"Shop\Payments", true)]);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetAsync(connection, Acme, "Shop", TimeSpan.FromHours(1), () => throw new InvalidOperationException("refused")));
        await cache.GetAsync(connection, Acme, "Shop", TimeSpan.FromHours(1), Read);
        await cache.GetAsync(connection, "https://dev.azure.com/ACME/", "SHOP", TimeSpan.FromHours(1), Read);
        await cache.GetAsync(Guid.NewGuid(), Acme, "Shop", TimeSpan.FromHours(1), Read);
        Assert.Equal(2, reads);

        clock.Advance(TimeSpan.FromHours(1));
        await cache.GetAsync(connection, Acme, "Shop", TimeSpan.FromHours(1), Read);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task TheTeamAreaCache_KeepsTheProjectsOfTwoOrganizationsOfOneConnectionApart()
    {
        var cache = new PullRequestTeamAreaCache(new FakeTimeProvider(Now));
        var connection = Guid.NewGuid();
        var other = new PullRequestIndexTeam("t-other", "Payments", "Shop");

        var ofAcme = await cache.GetAsync(
            connection, Acme, "Shop", TimeSpan.FromHours(1),
            () => Task.FromResult<IReadOnlyList<PullRequestTeamArea>>([new(Payments, @"Shop\Payments", true)]));
        var ofUmbrella = await cache.GetAsync(
            connection, "https://dev.azure.com/umbrella", "Shop", TimeSpan.FromHours(1),
            () => Task.FromResult<IReadOnlyList<PullRequestTeamArea>>([new(other, @"Shop\Payments", true)]));

        Assert.Equal(Payments, Assert.Single(ofAcme).Team);
        Assert.Equal(other, Assert.Single(ofUmbrella).Team);
        Assert.Equal(
            Payments,
            Assert.Single(await cache.GetAsync(connection, Acme, "Shop", TimeSpan.FromHours(1), () => throw new InvalidOperationException("kept"))).Team);
    }

    private static PullRequestIndexItem Item(int number, CodeReviewState state, DateTimeOffset updatedAt, string headSha) =>
        new(
            number, number.ToString(CultureInfo.InvariantCulture), $"Change {number}", state, null, updatedAt.AddDays(-1), updatedAt, null,
            "feature", "main", headSha, null, null, null);

    private static PullRequestIndexEntry Entry(int number, CodeReviewState state, DateTimeOffset? readAt = null, DateTimeOffset? updatedAt = null)
    {
        var item = Item(number, state, updatedAt ?? Now.AddHours(-1), "head1");
        var classification = readAt is { } at ? new PullRequestIndexClassification([@"Shop\Web"], [], at, item.HeadSha, item.UpdatedAt) : null;
        return new PullRequestIndexEntry(
            Guid.Empty, item, PullRequestBuildStatus.None, [], null, null, Classification: classification, ClassificationAttemptedAt: readAt);
    }
}
