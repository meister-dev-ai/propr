// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Tests.Features.PullRequestIndex;

public sealed class PullRequestFilterSetsTests
{
    private static readonly PullRequestFilterSetFilters Empty = new(null, null, null, null, null, null, null, null, null, null);

    [Fact]
    public void Normalize_TrimsTheNameAndTheTexts_AndDropsBlankTexts()
    {
        var (name, filters, error) = PullRequestFilterSets.Normalize(
            "  Payments team  ",
            Empty with { Search = "  ", Owner = " Platform ", AreaPath = @" Shop\Payments ", Team = "", States = [CodeReviewState.Open] });

        Assert.Null(error);
        Assert.Equal("Payments team", name);
        Assert.Null(filters!.Search);
        Assert.Equal("Platform", filters.Owner);
        Assert.Equal(@"Shop\Payments", filters.AreaPath);
        Assert.Null(filters.Team);
        Assert.Equal(new[] { CodeReviewState.Open }, filters.States);
    }

    [Fact]
    public void Normalize_TrimsTheRepositoriesAndAuthors_AndKeepsEachOnce()
    {
        var (_, filters, error) = PullRequestFilterSets.Normalize(
            "Set", Empty with { Repositories = [" acme/shop ", "ACME/Shop", "acme/billing", ""], Authors = [" "] });

        Assert.Null(error);
        Assert.Equal(new[] { "acme/shop", "acme/billing" }, filters!.Repositories);
        Assert.Null(filters.Authors);
        Assert.NotNull(
            PullRequestFilterSets.Normalize("Set", Empty with { Authors = ["bob", new string('a', PullRequestFilterSets.MaxFilterLength + 1)] }).Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Normalize_RefusesASetWithoutAName(string? name)
    {
        Assert.NotNull(PullRequestFilterSets.Normalize(name, Empty).Error);
    }

    [Fact]
    public void Normalize_RefusesTooLongNamesAndTexts_AndMissingFilters()
    {
        Assert.NotNull(PullRequestFilterSets.Normalize(new string('n', PullRequestFilterSets.MaxNameLength + 1), Empty).Error);
        Assert.Null(PullRequestFilterSets.Normalize(new string('n', PullRequestFilterSets.MaxNameLength), Empty).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { Team = new string('t', PullRequestFilterSets.MaxFilterLength + 1) }).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", null).Error);
    }

    [Fact]
    public void Normalize_RefusesEmptyOrRepeatedStates_AndUnknownValues()
    {
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { States = [] }).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { States = [CodeReviewState.Open, CodeReviewState.Open] }).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { States = [(CodeReviewState)99] }).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { Provider = (ScmProvider)99 }).Error);
        Assert.NotNull(PullRequestFilterSets.Normalize("Set", Empty with { Vote = (PullRequestVoteSummary)99 }).Error);
    }
}
