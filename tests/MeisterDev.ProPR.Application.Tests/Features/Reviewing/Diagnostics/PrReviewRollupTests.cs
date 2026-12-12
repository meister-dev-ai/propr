// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;
using NSubstitute.Extensions;

namespace MeisterDev.ProPR.Application.Tests.Features.Reviewing.Diagnostics;

/// <summary>
///     The rollups that the PR view and the review summary for the browser extension share: the consistency of a token
///     breakdown and the memory records of a pull request. The memory repository is a substitute.
/// </summary>
public sealed class PrReviewRollupTests
{
    private const string Scope = "https://git.example.com";
    private const string Project = "acme";
    private const string Repository = "acme/shop";
    private const int PullRequest = 42;

    private static readonly Guid ClientId = Guid.Parse("0a0a0a0a-0000-4000-8000-0000000000aa");

    private readonly IThreadMemoryRepository _memories = Substitute.For<IThreadMemoryRepository>();

    public PrReviewRollupTests()
    {
        this._memories.GetDigestsForPullRequestAsync(default, default!, default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(new PagedResult<ThreadMemoryDigestDto>([], 0, 1, PrReviewRollup.OriginatedMemoryLimit));
        this._memories.FilterIdsByPullRequestAsync(default, default!, default!, default!, default, default, default!, default)
            .ReturnsForAnyArgs([]);
        this._memories.GetDigestsByIdsAsync(default, default!, default)
            .ReturnsForAnyArgs(call => call.Arg<IReadOnlyCollection<Guid>>().Select(id => Digest(id, "acme/other", 7)).ToList());
    }

    [Fact]
    public void AggregateTokens_ReportsAnInconsistentBreakdown_ForAJobWithTokensAndNoBreakdown()
    {
        var rollup = PrReviewRollup.AggregateTokens([Job(1200, 300, [])]);

        Assert.Empty(rollup.Breakdown);
        Assert.False(rollup.BreakdownConsistent);
        Assert.True(PrReviewRollup.AggregateTokens([Job(0, 0, [])]).BreakdownConsistent);
        Assert.True(
            PrReviewRollup.AggregateTokens([Job(100, 10, [new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 100, 10)])])
                .BreakdownConsistent);
    }

    // The breakdown of the first job covers half of its tokens and the breakdown of the second job covers twice its
    // tokens, so the sums over both jobs are equal. The breakdown is inconsistent because the check runs per job, the
    // same check that marks the cost of the first job as incomplete.
    [Fact]
    public void AggregateTokens_ReportsAnInconsistentBreakdown_WhenTheDifferencesOfTwoJobsCancelOut()
    {
        var rollup = PrReviewRollup.AggregateTokens(
        [
            Job(100, 10, [new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 50, 5)]),
            Job(50, 5, [new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 100, 10)]),
        ]);

        Assert.Equal(150, rollup.TotalInput);
        Assert.Equal(150, rollup.Breakdown.Sum(entry => entry.TotalInputTokens));
        Assert.Equal(15, rollup.TotalOutput);
        Assert.Equal(15, rollup.Breakdown.Sum(entry => entry.TotalOutputTokens));
        Assert.False(rollup.BreakdownConsistent);
        Assert.True(rollup.UsageMissingFromBreakdown);
    }

    // The second job recorded tokens without a breakdown, so its spend is missing from the priced breakdown of the first
    // job. The cost of the two jobs is approximate. A job without tokens and without a breakdown leaves the cost exact.
    [Fact]
    public void AggregateCost_IsApproximate_WhenAJobRecordedTokensWithoutABreakdown()
    {
        var priced = Job(100, 10, [new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 100, 10, EstimatedCostUsd: 0.5m)]);

        var tokens = PrReviewRollup.AggregateTokens([priced, Job(70, 7, [])]);
        var cost = PrReviewRollup.AggregateCost(tokens.Breakdown, tokens.UsageMissingFromBreakdown);

        Assert.True(tokens.UsageMissingFromBreakdown);
        Assert.Equal(new PrCostRollup(0.5m, true), cost);
        var exact = PrReviewRollup.AggregateTokens([priced, Job(0, 0, [])]);
        Assert.False(exact.UsageMissingFromBreakdown);
        Assert.Equal(new PrCostRollup(0.5m, false), PrReviewRollup.AggregateCost(exact.Breakdown, exact.UsageMissingFromBreakdown));
    }

    // The cost of a job is complete only when the tokens of its breakdown entries add up to the tokens it recorded. The
    // second job recorded 150 input and 15 output tokens, and an entry of 50 and 5 tokens was rejected, so its breakdown
    // covers 100 and 10. The third job recorded 1,000 input tokens, and its breakdown covers 100. Both leave out spend,
    // so the cost is approximate. A job that recorded no tokens leaves nothing out, whatever its breakdown holds.
    [Theory]
    [InlineData(150, 15, 100, 10, true)]
    [InlineData(1000, 10, 100, 10, true)]
    [InlineData(100, 10, 100, 10, false)]
    [InlineData(0, 0, 5, 1, false)]
    public void AggregateCost_IsApproximate_WhenTheBreakdownOfAJobCoversPartOfItsTokens(
        long recordedInput, long recordedOutput, long coveredInput, long coveredOutput, bool approximate)
    {
        var priced = Job(100, 10, [new TokenBreakdownEntry(AiConnectionModelCategory.HighEffort, "model", 100, 10, EstimatedCostUsd: 0.5m)]);
        var partial = Job(
            recordedInput, recordedOutput,
            [new TokenBreakdownEntry(AiConnectionModelCategory.LowEffort, "mini", coveredInput, coveredOutput, EstimatedCostUsd: 0.1m)]);

        var tokens = PrReviewRollup.AggregateTokens([priced, partial]);

        Assert.Equal(approximate, tokens.UsageMissingFromBreakdown);
        Assert.Equal(new PrCostRollup(0.6m, approximate), PrReviewRollup.AggregateCost(tokens.Breakdown, tokens.UsageMissingFromBreakdown));
    }

    // Two logical models on the same model, and the same model used directly, stay three entries. Entries of the same
    // logical model merge.
    [Fact]
    public void AggregateTokens_KeepsEveryLogicalModelAndDirectUsageApart()
    {
        var rollup = PrReviewRollup.AggregateTokens(
        [
            Job(150, 15, [Entry(100, 10, "reviewer"), Entry(50, 5, "verifier")]),
            Job(50, 5, [Entry(20, 2, null), Entry(30, 3, "reviewer")]),
        ]);

        // The merge keeps no order, so the entries are compared by their logical model.
        Assert.Equal(
            new[] { ((string?)null, 20L, 2L), ("reviewer", 130L, 13L), ("verifier", 50L, 5L) },
            rollup.Breakdown
                .Select(entry => (entry.LogicalModelName, entry.TotalInputTokens, entry.TotalOutputTokens))
                .OrderBy(entry => entry.LogicalModelName, StringComparer.Ordinal));
        Assert.True(rollup.BreakdownConsistent);
    }

    // The listed originated records are the newest 50. A contribution sample that names an older record of the same
    // pull request does not make that record external, and the count of external records covers more than the 50
    // records resolved for display.
    [Fact]
    public async Task ReadMemories_ChecksTheOriginOfEveryContributingRecord_AndCountsEveryExternalOne()
    {
        var older = Guid.NewGuid();
        var external = Enumerable.Range(0, 55).Select(_ => Guid.NewGuid()).ToList();
        this._memories.FilterIdsByPullRequestAsync(
                ClientId, Scope, Project, Repository, PullRequest, MemorySource.ThreadResolved, Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().Where(id => id == older).ToList());
        var sample = JsonSerializer.Serialize(new { contributingMemoryIds = external.Prepend(older) });

        var rollup = await PrReviewRollup.ReadMemoriesAsync(this._memories, ClientId, Scope, Project, Repository, PullRequest, [sample], default);

        Assert.Equal(55, rollup.ContributedMemoryCount);
        Assert.Equal(PrReviewRollup.ContributingMemoryDetailLimit, rollup.ContributedMemories.Count);
        Assert.DoesNotContain(rollup.ContributedMemories, memory => memory.MemoryRecordId == older);
        await this._memories.Received(1).GetDigestsByIdsAsync(
            ClientId,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == PrReviewRollup.ContributingMemoryDetailLimit && !ids.Contains(older)),
            Arg.Any<CancellationToken>());
    }

    // The records of the first 50 contributing ids were deleted, and a later id still has its record. The lookup goes on
    // past the deleted records, so the existing record is listed, and the count still covers every id.
    [Fact]
    public async Task ReadMemories_ListsExistingRecordsBeyondDeletedOnes()
    {
        var ids = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToList();
        var sample = JsonSerializer.Serialize(new { contributingMemoryIds = ids });
        var requested = new List<Guid>();
        Guid? existing = null;
        // Configure() replaces the lookup of the constructor without running it with the empty arguments of this call.
        this._memories.Configure().GetDigestsByIdsAsync(default, default!, default).ReturnsForAnyArgs(call =>
        {
            var batch = call.Arg<IReadOnlyCollection<Guid>>().ToList();
            existing ??= requested.Count == PrReviewRollup.ContributingMemoryDetailLimit ? batch[^1] : null;
            requested.AddRange(batch);
            return batch.Where(id => id == existing).Select(id => Digest(id, "acme/other", 7)).ToList();
        });

        var rollup = await PrReviewRollup.ReadMemoriesAsync(this._memories, ClientId, Scope, Project, Repository, PullRequest, [sample], default);

        Assert.Equal(60, rollup.ContributedMemoryCount);
        Assert.Equal(new[] { existing!.Value }, rollup.ContributedMemories.Select(memory => memory.MemoryRecordId));
        Assert.Equal(60, requested.Distinct().Count());
    }

    // The index and the review jobs of a client can spell the coordinates of one pull request differently, and the
    // memory store compares them exactly, so the records under every spelling count.
    [Fact]
    public async Task ReadMemories_ReadsTheOriginatedRecordsUnderEveryCoordinate()
    {
        var underIndex = Digest(Guid.NewGuid(), Repository, PullRequest, DateTimeOffset.UnixEpoch.AddDays(1));
        var underJob = Digest(Guid.NewGuid(), Repository, PullRequest, DateTimeOffset.UnixEpoch.AddDays(2));
        this._memories.GetDigestsForPullRequestAsync(
                ClientId, Scope, Project, Repository, PullRequest, MemorySource.ThreadResolved, PrReviewRollup.OriginatedMemoryLimit,
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryDigestDto>([underIndex], 1, 1, PrReviewRollup.OriginatedMemoryLimit));
        this._memories.GetDigestsForPullRequestAsync(
                ClientId, Scope + "/", "Acme", Repository, PullRequest, MemorySource.ThreadResolved, PrReviewRollup.OriginatedMemoryLimit,
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ThreadMemoryDigestDto>([underJob], 3, 1, PrReviewRollup.OriginatedMemoryLimit));

        var rollup = await PrReviewRollup.ReadMemoriesAsync(
            this._memories,
            ClientId,
            [new PrCoordinates(Scope, Project, Repository), new PrCoordinates(Scope + "/", "Acme", Repository), new PrCoordinates(Scope, Project, Repository)],
            PullRequest,
            [],
            default);

        Assert.Equal(4, rollup.OriginatedMemoryCount);
        Assert.Equal(new[] { underJob.Id, underIndex.Id }, rollup.OriginatedMemories.Select(memory => memory.MemoryRecordId));
        await this._memories.Received(2).GetDigestsForPullRequestAsync(
            ClientId, Arg.Any<string>(), Arg.Any<string>(), Repository, PullRequest, MemorySource.ThreadResolved, PrReviewRollup.OriginatedMemoryLimit,
            Arg.Any<CancellationToken>());
    }

    // A contribution sample is a diagnostic copy of an event body. Valid JSON of another shape is skipped, so it does not
    // fail the response.
    [Theory]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"contributingMemoryIds\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("{\"contributingMemoryIds\": {\"id\": 1}}")]
    [InlineData("{\"contributingMemoryIds\": [1, \"not-a-guid\"]}")]
    public async Task ReadMemories_SkipsContributionSamplesOfAnotherShape(string sample)
    {
        var rollup = await PrReviewRollup.ReadMemoriesAsync(this._memories, ClientId, Scope, Project, Repository, PullRequest, [sample], default);

        Assert.Equal(0, rollup.ContributedMemoryCount);
        Assert.Empty(rollup.ContributedMemories);
    }

    private static PrJobSummaryDto Job(long input, long output, IReadOnlyList<TokenBreakdownEntry> breakdown) =>
        new(Guid.NewGuid(), JobStatus.Completed, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, input, output, breakdown);

    private static TokenBreakdownEntry Entry(long input, long output, string? logicalModel) =>
        new(AiConnectionModelCategory.HighEffort, "model", input, output, LogicalModelName: logicalModel);

    private static ThreadMemoryDigestDto Digest(Guid id, string repository, int pullRequest, DateTimeOffset? updatedAt = null) =>
        new(id, "thread", MemorySource.ThreadResolved, repository, pullRequest, "src/File.cs", "summary", updatedAt ?? DateTimeOffset.UnixEpoch, null, null);
}
