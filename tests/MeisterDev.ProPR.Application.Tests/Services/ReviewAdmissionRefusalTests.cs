// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewAdmissionRefusalTests
{
    private readonly IReviewJobExecutionStore jobs = Substitute.For<IReviewJobExecutionStore>();
    private readonly IReviewAdmissionNotice notice = Substitute.For<IReviewAdmissionNotice>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);
    private readonly IReadOnlyList<PrCommentThread> threads = [];

    public ReviewAdmissionRefusalTests()
    {
        this.jobs.SetAdmissionRefusedAsync(default, default!, default, default).ReturnsForAnyArgs(true);
    }

    [Fact]
    public async Task AReviewWithinTheBoundsIsAdmitted()
    {
        var refused = await this.Refusal().RefuseOversizedReviewAsync(
            this.job, this.PullRequest("+a\n+b\n"), Context(), [], new ReviewAdmissionPolicy(MaxChangedFiles: 1, MaxChangedLines: 2), CancellationToken.None);

        Assert.False(refused);
        await this.jobs.DidNotReceiveWithAnyArgs().SetAdmissionRefusedAsync(default, default!, default, default);
    }

    [Fact]
    public async Task AReviewWithoutDiffBoundsIsAdmittedWithoutMeasuring()
    {
        Assert.False(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("+a\n+b\n", "+c\n"), Context(), [], new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 1), CancellationToken.None));
    }

    [Fact]
    public async Task AReviewAboveAFileBoundIsRefusedAndTheReasonPosted()
    {
        var policy = new ReviewAdmissionPolicy(MaxChangedFiles: 1);
        var pr = this.PullRequest("+a\n", "+b\n");

        string? storedReason = null;
        this.jobs.SetAdmissionRefusedAsync(this.job.Id, Arg.Do<string>(reason => storedReason = reason), policy.Fingerprint, Arg.Any<CancellationToken>())
            .Returns(true);

        Assert.True(await this.Refusal().RefuseOversizedReviewAsync(this.job, pr, Context(), [], policy, CancellationToken.None));

        Assert.False(string.IsNullOrWhiteSpace(storedReason));
        await this.notice.Received(1).PostAsync(this.job, storedReason, this.threads, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExcludedFilesDoNotCountAgainstTheBounds()
    {
        var context = new ReviewSystemContext(null, [], null) { ExclusionRules = ReviewExclusionRules.FromPatterns(["src/f2.cs"]) };

        Assert.False(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("+a\n", "+b\n+c\n+d\n"), context, [], new ReviewAdmissionPolicy(MaxChangedFiles: 1, MaxChangedLines: 1),
                CancellationToken.None));
        await this.jobs.DidNotReceiveWithAnyArgs().SetAdmissionRefusedAsync(default, default!, default, default);
    }

    [Fact]
    public async Task AReviewAboveTheLineBoundIsRefused()
    {
        Assert.True(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("+a\n+b\n+c\n"), Context(), [], new ReviewAdmissionPolicy(MaxChangedLines: 2), CancellationToken.None));
    }

    [Fact]
    public async Task CarriedForwardFilesDoNotCountAgainstTheBounds()
    {
        Assert.False(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("+a\n", "+b\n"), Context(), ["SRC/F1.CS"], new ReviewAdmissionPolicy(MaxChangedFiles: 1), CancellationToken.None));
    }

    [Fact]
    public async Task DiffBytesAreCountedInUtf8()
    {
        // Two characters that take four bytes in UTF-8.
        Assert.True(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("ää"), Context(), [], new ReviewAdmissionPolicy(MaxDiffBytes: 3), CancellationToken.None));
    }

    [Fact]
    public async Task AJobAnotherCallRefusedPostsNoSecondNotice()
    {
        this.jobs.SetAdmissionRefusedAsync(default, default!, default, default).ReturnsForAnyArgs(false);

        Assert.True(
            await this.Refusal().RefuseOversizedReviewAsync(
                this.job, this.PullRequest("+a\n", "+b\n"), Context(), [], new ReviewAdmissionPolicy(MaxChangedFiles: 1), CancellationToken.None));
        await this.Refusal().RefuseOversizedRepositoryAsync(
            this.job, new ReviewRepositorySizeBreach(900, 500), ReviewAdmissionPolicy.None, CancellationToken.None);

        await this.notice.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task AnOversizedRepositoryIsRefusedWithoutThreads()
    {
        var policy = new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 500);

        await this.Refusal().RefuseOversizedRepositoryAsync(this.job, new ReviewRepositorySizeBreach(900, 500), policy, CancellationToken.None);

        await this.jobs.Received(1).SetAdmissionRefusedAsync(
            this.job.Id, Arg.Is<string>(reason => reason.Contains("500", StringComparison.Ordinal)), policy.Fingerprint, Arg.Any<CancellationToken>());
        await this.notice.Received(1).PostAsync(this.job, Arg.Any<string>(), null, Arg.Any<CancellationToken>());
    }

    private static ReviewSystemContext Context()
    {
        return new ReviewSystemContext(null, [], null);
    }

    private PullRequest PullRequest(params string[] diffs)
    {
        var files = diffs.Select((diff, index) => new ChangedFile($"src/f{index + 1}.cs", ChangeType.Edit, "content", diff)).ToList();
        return new PullRequest(
            "https://dev.azure.com/org", "proj", "repo", "repo", 7, 3, "Title", null, "feature", "main", files, ExistingThreads: this.threads);
    }

    private ReviewAdmissionRefusal Refusal()
    {
        return new ReviewAdmissionRefusal(this.jobs, this.notice, NullLogger<ReviewAdmissionRefusal>.Instance);
    }
}
