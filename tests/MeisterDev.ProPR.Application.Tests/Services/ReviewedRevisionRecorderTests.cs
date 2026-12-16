// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewedRevisionRecorderTests
{
    private readonly IReviewPrScanWatermarkStore watermarks = Substitute.For<IReviewPrScanWatermarkStore>();
    private readonly ISkippedReviewJobStore skippedJobs = Substitute.For<ISkippedReviewJobStore>();
    private readonly IClientScmConnectionRepository connections = Substitute.For<IClientScmConnectionRepository>();
    private readonly IReviewArchiveIngestionService archive = Substitute.For<IReviewArchiveIngestionService>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);

    public ReviewedRevisionRecorderTests()
    {
        this.job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "3", null));
    }

    [Fact]
    public async Task SaveWatermark_StoresTheRevisionKeyOfTheJob()
    {
        await this.Recorder().SaveWatermarkAsync(this.job, CancellationToken.None);

        await this.watermarks.Received(1).SetReviewWatermarkAsync(
            this.job.ClientId, "https://dev.azure.com/org", "proj", "repo", 7, "3", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveWatermark_KeepsAFailedWriteFromTheJob()
    {
        this.watermarks.SetReviewWatermarkAsync(default, default!, default!, default!, default, default!, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("store down"));

        await this.Recorder().SaveWatermarkAsync(this.job, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteSkippedJob_DeletesTheJobWithItsRevisionKey(bool deleted)
    {
        this.skippedJobs.DeleteAndSaveReviewWatermarkAsync(this.job, "3", Arg.Any<CancellationToken>()).Returns(deleted);

        await this.Recorder().DeleteSkippedJobAsync(this.job, CancellationToken.None);

        await this.skippedJobs.Received(1).DeleteAndSaveReviewWatermarkAsync(this.job, "3", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RetainIncrementDiffs_ArchivesNothingWithoutAnOptedInConnection()
    {
        this.connections.GetByClientIdAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns([]);

        await this.Recorder().RetainIncrementDiffsAsync(this.job, PullRequest(), CancellationToken.None);

        await this.archive.DidNotReceiveWithAnyArgs().HandleReviewIncrementDiffsAsync(default!, default);
    }

    [Fact]
    public async Task RetainIncrementDiffs_KeepsAFailureFromTheJob()
    {
        this.connections.GetByClientIdAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down"));

        await this.Recorder().RetainIncrementDiffsAsync(this.job, PullRequest(), CancellationToken.None);
    }

    [Fact]
    public async Task RetainIncrementDiffs_PassesOnAFailureOfACancelledJob()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        this.connections.GetByClientIdAsync(default, default).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            this.Recorder().RetainIncrementDiffsAsync(this.job, PullRequest(), cancelled.Token));
    }

    private static PullRequest PullRequest()
    {
        return new PullRequest(
            "https://dev.azure.com/org", "proj", "repo", "repo", 7, 3, "Title", null, "feature", "main",
            [new ChangedFile("src/a.cs", ChangeType.Edit, "content", "@@ -1 +1 @@")]);
    }

    private ReviewedRevisionRecorder Recorder()
    {
        return new ReviewedRevisionRecorder(this.watermarks, this.skippedJobs, this.connections, this.archive, NullLogger<ReviewedRevisionRecorder>.Instance);
    }
}
