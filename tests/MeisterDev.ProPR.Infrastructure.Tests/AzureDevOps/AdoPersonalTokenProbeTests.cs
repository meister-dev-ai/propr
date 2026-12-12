// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Discovery;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

public sealed class AdoPersonalTokenProbeTests
{
    // An organization with more projects than one page holds answers with a continuation token, and the projects of
    // the later pages hold repositories the token reaches as well.
    [Fact]
    public async Task ReadAllProjectsAsync_FollowsTheContinuationTokenToTheLastPage()
    {
        var requested = new List<string?>();
        var pages = new Dictionary<string, IPagedList<TeamProjectReference>>
        {
            [""] = new PagedList<TeamProjectReference>([Project("Alpha"), Project("Beta")], "2"),
            ["2"] = new PagedList<TeamProjectReference>([Project("Gamma")], "3"),
            ["3"] = new PagedList<TeamProjectReference>([Project("Delta")], null),
        };

        var projects = await AdoPersonalTokenProbe.ReadAllProjectsAsync(
            token =>
            {
                requested.Add(token);
                return Task.FromResult(pages[token ?? string.Empty]);
            },
            CancellationToken.None);

        Assert.Equal(["Alpha", "Beta", "Gamma", "Delta"], projects.Select(project => project.Name));
        Assert.Equal([null, "2", "3"], requested);
    }

    [Fact]
    public async Task ReadAllProjectsAsync_RepeatedContinuationToken_IsRefused()
    {
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => AdoPersonalTokenProbe.ReadAllProjectsAsync(
            _ =>
            {
                calls++;
                return Task.FromResult<IPagedList<TeamProjectReference>>(new PagedList<TeamProjectReference>([Project($"P{calls}")], "same"));
            },
            CancellationToken.None));

        Assert.Equal(2, calls);
    }

    // A user who cancels the check while Azure DevOps returns projects stops the listing before the next page.
    [Fact]
    public async Task ReadAllProjectsAsync_CancelledAfterTheFirstPage_ReadsNoFurtherPage()
    {
        using var cancellation = new CancellationTokenSource();
        var requested = new List<string?>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AdoPersonalTokenProbe.ReadAllProjectsAsync(
            token =>
            {
                requested.Add(token);
                cancellation.Cancel();
                return Task.FromResult<IPagedList<TeamProjectReference>>(new PagedList<TeamProjectReference>([Project("Alpha")], "2"));
            },
            cancellation.Token));

        Assert.Equal([(string?)null], requested);
    }

    private static TeamProjectReference Project(string name) => new() { Id = Guid.NewGuid(), Name = name };
}
