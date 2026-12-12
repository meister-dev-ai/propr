// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Api.Tests.Features.PullRequestIndex;

/// <summary>A pull request of the list as the answer carries it.</summary>
public sealed class PullRequestHubItemResponseTests
{
    // Alpha has an older review that still runs. Beta has an older review that waits for budget, which is active without
    // running. Gamma has no unfinished review, and the list read no activity for it. Each client carries its own flags.
    [Fact]
    public void CarriesTheActivityOfTheReviewsOfEachClient()
    {
        var alpha = Client("Alpha", new PullRequestReviewActivity(true, true));
        var beta = Client("Beta", new PullRequestReviewActivity(true, false));
        var gamma = Client("Gamma", null);
        var item = new PullRequestHubItem(
            "forgejo|https://git.example.com|acme/shop|5", ScmProvider.Forgejo, "https://git.example.com", "acme", "acme/shop", "shop",
            new PullRequestIndexItem(
                5, "5", "Change", CodeReviewState.Open, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, "feature", "main", "a1", null,
                null, null),
            PullRequestBuildStatus.None, [], PullRequestVoteSummary.None, [alpha, beta, gamma], null);

        var clients = PullRequestHubItemResponse.From(item).Clients.ToDictionary(client => client.ClientName);

        Assert.Equal((true, true), (clients["Alpha"].HasActiveReview, clients["Alpha"].HasRunningReview));
        Assert.Equal((true, false), (clients["Beta"].HasActiveReview, clients["Beta"].HasRunningReview));
        Assert.Equal((false, false), (clients["Gamma"].HasActiveReview, clients["Gamma"].HasRunningReview));
    }

    private static PullRequestHubClient Client(string name, PullRequestReviewActivity? activity) =>
        new(Guid.NewGuid(), name, ClientRole.ClientUser, "https://git.example.com", "acme", "acme/shop", ReviewActivity: activity);
}
