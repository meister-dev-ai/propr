// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Common;

public sealed class PullRequestViewRevisionPagerTests
{
    // A pull request with more commits than the revision list holds stops the read at the size of the list, and the list
    // reports that the pull request has more.
    [Fact]
    public async Task ReadAsync_MoreCommitsThanTheList_StopsAtTheListSize_AndReportsTruncated()
    {
        var requestedPages = new List<int>();

        var (items, truncated) = await PullRequestViewRevisionPager.ReadAsync(
            (page, pageSize, _) =>
            {
                requestedPages.Add(page);
                return Task.FromResult(new ProviderRestPager.RestPage<int>(Enumerable.Range((page - 1) * pageSize, pageSize).ToList(), null, 1000));
            },
            CancellationToken.None);

        Assert.Equal(PullRequestViewRevisions.MaxRevisions, items.Count);
        Assert.True(truncated);
        Assert.Equal([1, 2, 3], requestedPages);
    }

    // Without a total or a next-page marker, a page shorter than the requested size ends the read.
    [Fact]
    public async Task ReadAsync_ShortPageWithoutTotal_EndsTheRead()
    {
        var (items, truncated) = await PullRequestViewRevisionPager.ReadAsync(
            (page, pageSize, _) => Task.FromResult(
                new ProviderRestPager.RestPage<int>(page == 1 ? Enumerable.Range(0, pageSize).ToList() : [1, 2], null, null)),
            CancellationToken.None);

        Assert.Equal(ProviderRestPager.PageSize + 2, items.Count);
        Assert.False(truncated);
    }

    [Theory]
    [InlineData("Apply the discount\n\nThe rate is 15 percent.", "Apply the discount")]
    [InlineData("  Start  ", "Start")]
    [InlineData("\nBody only", null)]
    [InlineData(null, null)]
    public void Title_IsTheFirstLineOfTheMessage(string? message, string? title) =>
        Assert.Equal(title, PullRequestViewRevisionPager.Title(message));
}
