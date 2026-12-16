// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewFileDispatchTests
{
    private readonly IReviewTimeLimitReader timeLimits = Substitute.For<IReviewTimeLimitReader>();
    private readonly IFileByFileReviewOrchestrator reviews = Substitute.For<IFileByFileReviewOrchestrator>();
    private readonly IReviewRepositoryWorkspace workspace = Substitute.For<IReviewRepositoryWorkspace>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);
    private readonly PullRequest pr = new("https://dev.azure.com/org", "proj", "repo", "repo", 7, 3, "Title", null, "feature", "main", []);
    private readonly IChatClient chat = Substitute.For<IChatClient>();

    [Fact]
    public async Task RunsTheFileReviewsWithTheTimeLeftAndReleasesTheWorkspace()
    {
        var result = new ReviewResult("Summary.", []);
        var context = this.Context();
        this.timeLimits.ReadAsync(this.job.Id, Arg.Any<CancellationToken>()).Returns(new ReviewTimeLimitReading(600, TimeSpan.FromMinutes(5)));
        ReviewTimeLimit? seen = null;
        this.reviews.ReviewAsync(this.job, this.pr, context, Arg.Any<CancellationToken>(), this.chat)
            .Returns(call =>
            {
                seen = call.Arg<ReviewSystemContext>().TimeLimit;
                Assert.NotNull(call.Arg<ReviewSystemContext>().ReviewWorkspace);
                return result;
            });

        var reviewed = await new ReviewFileDispatch(this.timeLimits, this.reviews).ReviewAsync(this.job, this.pr, context, this.chat, CancellationToken.None);

        Assert.Same(result, reviewed);
        Assert.NotNull(seen);
        Assert.Same(seen, context.TimeLimit);
        Assert.Equal(600, seen.MaxReviewDurationSeconds);
        Assert.False(seen.IsReached());
        Assert.Null(context.ReviewWorkspace);
        await this.workspace.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task AReadingWithNoTimeLeftStartsAReachedTimeLimit()
    {
        var context = this.Context();
        this.timeLimits.ReadAsync(this.job.Id, Arg.Any<CancellationToken>()).Returns(new ReviewTimeLimitReading(600, TimeSpan.Zero));
        bool? reachedDuringReview = null;
        this.reviews.ReviewAsync(this.job, this.pr, context, Arg.Any<CancellationToken>(), this.chat)
            .Returns(call =>
            {
                reachedDuringReview = call.Arg<ReviewSystemContext>().TimeLimit?.IsReached();
                return new ReviewResult("Summary.", []);
            });

        await new ReviewFileDispatch(this.timeLimits, this.reviews).ReviewAsync(this.job, this.pr, context, this.chat, CancellationToken.None);

        Assert.True(reachedDuringReview);
    }

    [Fact]
    public async Task ATenantWithoutAMaximumDurationReviewsWithoutATimeLimit()
    {
        var context = this.Context();
        this.timeLimits.ReadAsync(this.job.Id, Arg.Any<CancellationToken>()).Returns((ReviewTimeLimitReading?)null);
        this.reviews.ReviewAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(new ReviewResult("Summary.", []));

        await new ReviewFileDispatch(this.timeLimits, this.reviews).ReviewAsync(this.job, this.pr, context, this.chat, CancellationToken.None);

        Assert.Null(context.TimeLimit);
    }

    [Fact]
    public async Task ReleasesTheWorkspaceWhenTheFileReviewsFail()
    {
        var context = this.Context();
        this.reviews.ReviewAsync(default!, default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReviewFileDispatch(this.timeLimits, this.reviews).ReviewAsync(this.job, this.pr, context, this.chat, CancellationToken.None));

        Assert.Null(context.ReviewWorkspace);
        await this.workspace.Received(1).DisposeAsync();
    }

    private ReviewSystemContext Context()
    {
        return new ReviewSystemContext(null, [], null) { ReviewWorkspace = this.workspace };
    }
}
