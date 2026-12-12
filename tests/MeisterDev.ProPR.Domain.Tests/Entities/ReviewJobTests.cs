// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Domain.Tests.Entities;

public class ReviewJobTests
{
    // The check compares the author's host against the job's provider host. Varying only the host URL (not
    // the provider) isolates the host-equality rule; changing both would let the test pass if only the
    // provider were compared. GitLab can be self-hosted at different authorities, so two GitLab instances
    // with different URLs test the host comparison without varying the provider.
    [Fact]
    public void SetPullRequestAuthor_WithAnotherHost_Throws()
    {
        var job = CreateJob(orgUrl: "https://gitlab.example.com/group/project");
        var foreignAuthor = new PullRequestAuthor(
            new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.other.com/group/project"),
            "someone");

        Assert.Throws<InvalidOperationException>(() => job.SetPullRequestAuthor(foreignAuthor));
    }

    private static ReviewJob CreateJob(
        Guid? id = null,
        Guid? clientId = null,
        string orgUrl = "https://dev.azure.com/myorg",
        string projectId = "proj-1",
        string repoId = "repo-1",
        int prId = 1,
        int iterationId = 1)
    {
        return new ReviewJob(
            id ?? Guid.NewGuid(),
            clientId ?? Guid.NewGuid(),
            orgUrl,
            projectId,
            repoId,
            prId,
            iterationId);
    }

    [Fact]
    public void Constructor_CompletedAtIsNull()
    {
        var job = CreateJob();
        Assert.Null(job.CompletedAt);
    }

    [Fact]
    public void Constructor_DefaultsStatusToPending()
    {
        var job = CreateJob();
        Assert.Equal(JobStatus.Pending, job.Status);
    }

    [Fact]
    public void Constructor_IdIsNonEmptyGuid()
    {
        var job = CreateJob();
        Assert.NotEqual(Guid.Empty, job.Id);
    }

    [Fact]
    public void Constructor_ProcessingStartedAt_IsNullByDefault()
    {
        var job = CreateJob();
        Assert.Null(job.ProcessingStartedAt);
    }

    [Fact]
    public void Constructor_SetsAllFields()
    {
        var id = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var job = new ReviewJob(id, clientId, "https://dev.azure.com/org", "proj", "repo", 42, 3);

        Assert.Equal(id, job.Id);
        Assert.Equal(clientId, job.ClientId);
        Assert.Equal("https://dev.azure.com/org", job.OrganizationUrl);
        Assert.Equal("proj", job.ProjectId);
        Assert.Equal("repo", job.RepositoryId);
        Assert.Equal(42, job.PullRequestId);
        Assert.Equal(3, job.IterationId);
    }

    [Fact]
    public void Constructor_SubmittedAtIsSet()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var job = CreateJob();
        var after = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.InRange(job.SubmittedAt, before, after);
    }

    [Fact]
    public void Constructor_ThrowsOnEmptyGuid()
    {
        Assert.Throws<ArgumentException>(() => CreateJob(Guid.Empty));
    }

    [Fact]
    public void Constructor_ThrowsOnEmptyOrganizationUrl()
    {
        Assert.Throws<ArgumentException>(() => CreateJob(orgUrl: ""));
    }

    [Fact]
    public void Constructor_ThrowsOnEmptyProjectId()
    {
        Assert.Throws<ArgumentException>(() => CreateJob(projectId: ""));
    }

    [Fact]
    public void Constructor_ThrowsOnEmptyRepositoryId()
    {
        Assert.Throws<ArgumentException>(() => CreateJob(repoId: ""));
    }

    [Fact]
    public void Constructor_ThrowsOnZeroIterationId()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateJob(iterationId: 0));
    }

    [Fact]
    public void Constructor_ThrowsOnZeroPullRequestId()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateJob(prId: 0));
    }

    [Fact]
    public void Constructor_WithClientId_SetsClientId()
    {
        var clientId = Guid.NewGuid();
        var job = CreateJob(clientId: clientId);
        Assert.Equal(clientId, job.ClientId);
    }

    [Fact]
    public void Constructor_PopulatesProviderNeutralCompatibilityFields()
    {
        var job = CreateJob(orgUrl: "https://dev.azure.com/org", projectId: "proj", repoId: "repo", prId: 42);

        Assert.Equal(ScmProvider.AzureDevOps, job.Provider);
        Assert.Equal("https://dev.azure.com", job.HostBaseUrl);
        Assert.Equal("proj", job.RepositoryOwnerOrNamespace);
        Assert.Equal("proj", job.RepositoryProjectPath);
        Assert.Equal(CodeReviewPlatformKind.PullRequest, job.CodeReviewPlatformKind);
        Assert.Equal("42", job.ExternalCodeReviewId);
        Assert.Equal("https://dev.azure.com", job.ProviderHost.HostBaseUrl);
        Assert.Equal("repo", job.RepositoryReference.ExternalRepositoryId);
        Assert.Equal(42, job.CodeReviewReference.Number);
        Assert.Null(job.ReviewRevisionReference);
    }

    [Fact]
    public void SetReviewRevision_StoresProviderNeutralRevisionFields()
    {
        var job = CreateJob();
        var revision = new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-7", "patch-7");

        job.SetReviewRevision(revision);

        Assert.Equal("head-sha", job.RevisionHeadSha);
        Assert.Equal("base-sha", job.RevisionBaseSha);
        Assert.Equal("start-sha", job.RevisionStartSha);
        Assert.Equal("revision-7", job.ProviderRevisionId);
        Assert.Equal("patch-7", job.ReviewPatchIdentity);
        Assert.Equal(revision, job.ReviewRevisionReference);
    }

    [Fact]
    public void ResultAndErrorMessage_AreNullByDefault()
    {
        var job = CreateJob();
        Assert.Null(job.Result);
        Assert.Null(job.ErrorMessage);
    }

    [Fact]
    public void Status_CanBeChanged()
    {
        var job = CreateJob();
        job.Status = JobStatus.Processing;
        Assert.Equal(JobStatus.Processing, job.Status);
    }

    /// <summary>
    ///     Backward compat invariant: TotalInputTokensAggregated must ALWAYS equal the
    ///     sum of all TotalInputTokens across all TokenBreakdownEntry items, regardless
    ///     of whether tokens are accumulated via AccumulateTokens or AccumulateTierTokens.
    /// </summary>
    [Fact]
    public void AccumulateTierTokens_MaintainsBackwardCompatInvariant()
    {
        var job = CreateJob();

        // Accumulate tokens for multiple tiers
        job.AccumulateTierTokens(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 500, 150);
        job.AccumulateTierTokens(AiConnectionModelCategory.Default, "(default)", 200, 100);

        // Verify tokenBreakdown sum equals aggregates
        var breakdownInputTotal = job.TokenBreakdown.Sum(e => e.TotalInputTokens);
        var breakdownOutputTotal = job.TokenBreakdown.Sum(e => e.TotalOutputTokens);

        Assert.Equal(job.TotalInputTokensAggregated, breakdownInputTotal);
        Assert.Equal(job.TotalOutputTokensAggregated, breakdownOutputTotal);
        Assert.Equal(100 + 500 + 200, job.TotalInputTokensAggregated);
        Assert.Equal(50 + 150 + 100, job.TotalOutputTokensAggregated);
    }

    [Fact]
    public void AccumulateTierTokens_MergesExistingEntry()
    {
        var job = CreateJob();

        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 50, 30);

        // Should have only one entry, with merged tokens
        Assert.Single(job.TokenBreakdown);
        var entry = job.TokenBreakdown[0];
        Assert.Equal(150, entry.TotalInputTokens);
        Assert.Equal(80, entry.TotalOutputTokens);
        Assert.Equal(150, job.TotalInputTokensAggregated);
        Assert.Equal(80, job.TotalOutputTokensAggregated);
    }

    [Fact]
    public void AccumulateTierTokens_AccumulatesCacheAndReasoningTokens()
    {
        var job = CreateJob();

        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 1000, 400, cachedInputTokens: 250, reasoningTokens: 120);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 500, 200, cachedInputTokens: 100, reasoningTokens: 60);

        Assert.Single(job.TokenBreakdown);
        var entry = job.TokenBreakdown[0];
        Assert.Equal(1500, entry.TotalInputTokens);
        Assert.Equal(600, entry.TotalOutputTokens);
        Assert.Equal(350, entry.TotalCachedInputTokens);
        Assert.Equal(0, entry.TotalCacheWriteTokens);
        Assert.Equal(180, entry.TotalReasoningTokens);

        // Flat aggregates mirror the breakdown sums.
        Assert.Equal(350, job.TotalCachedInputTokensAggregated);
        Assert.Equal(0, job.TotalCacheWriteTokensAggregated);
        Assert.Equal(180, job.TotalReasoningTokensAggregated);
    }

    [Fact]
    public void AccumulateTierTokens_TracksMultipleTiers()
    {
        var job = CreateJob();

        job.AccumulateTierTokens(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.MediumEffort, "gpt-4o-mini", 200, 100);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 300, 150);

        Assert.Equal(3, job.TokenBreakdown.Count);
        Assert.Equal(600, job.TotalInputTokensAggregated);
        Assert.Equal(300, job.TotalOutputTokensAggregated);
    }

    [Fact]
    public void AccumulateTierTokens_DifferentiatesByModel()
    {
        var job = CreateJob();

        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4-turbo", 200, 100);

        // Should have 2 entries (same tier, different models)
        Assert.Equal(2, job.TokenBreakdown.Count);
        Assert.Equal(300, job.TotalInputTokensAggregated);
        Assert.Equal(150, job.TotalOutputTokensAggregated);
    }

    [Fact]
    public void SetTierCost_UpdatesMatchingEntryAndJobTotal()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 1000, 500);

        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", 1.25m, false);

        var entry = Assert.Single(job.TokenBreakdown);
        Assert.Equal(1.25m, entry.EstimatedCostUsd);
        Assert.False(entry.CostIsApproximate);
        Assert.Equal(1.25m, job.TotalEstimatedCostUsd);
        Assert.False(job.CostIsApproximate);
    }

    [Fact]
    public void SetTierCost_SumsCostsAcrossPricedTiers()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 200, 100);

        job.SetTierCost(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 0.5m, false);
        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", 2.5m, false);

        Assert.Equal(3.0m, job.TotalEstimatedCostUsd);
        Assert.False(job.CostIsApproximate);
    }

    [Fact]
    public void SetTierCost_AllTiersUnpriced_TotalIsNullAndApproximate()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 200, 100);

        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", null, true);

        Assert.Null(job.TotalEstimatedCostUsd);
        Assert.True(job.CostIsApproximate);
    }

    [Fact]
    public void SetTierCost_MixedPricedAndUnpriced_SumsPricedAndFlagsApproximate()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 100, 50);
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 200, 100);

        job.SetTierCost(AiConnectionModelCategory.LowEffort, "gpt-4o-mini", 0.75m, false);
        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", null, true);

        Assert.Equal(0.75m, job.TotalEstimatedCostUsd);
        Assert.True(job.CostIsApproximate);
    }

    [Fact]
    public void SetTierCost_ApproximateEntryPropagatesToJobFlag()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 200, 100);

        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", 1.0m, true);

        Assert.Equal(1.0m, job.TotalEstimatedCostUsd);
        Assert.True(job.CostIsApproximate);
    }

    [Fact]
    public void SetTierCost_IsIdempotentWhenRecomputedFromCumulativeTotals()
    {
        var job = CreateJob();
        job.AccumulateTierTokens(AiConnectionModelCategory.HighEffort, "gpt-4o", 200, 100);

        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", 2.0m, false);
        job.SetTierCost(AiConnectionModelCategory.HighEffort, "gpt-4o", 2.0m, false);

        Assert.Single(job.TokenBreakdown);
        Assert.Equal(2.0m, job.TotalEstimatedCostUsd);
    }

    [Fact]
    public void SetTierCost_DefaultsAreNullAndNotApproximate()
    {
        var job = CreateJob();
        Assert.Null(job.TotalEstimatedCostUsd);
        Assert.False(job.CostIsApproximate);
    }
}
