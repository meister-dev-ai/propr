// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>ADO-backed implementation of <see cref="IAssignedReviewDiscoveryService" />.</summary>
public sealed partial class AdoAssignedPrFetcher(
    VssConnectionFactory connectionFactory,
    IClientScmConnectionRepository connectionRepository,
    ILogger<AdoAssignedPrFetcher> logger,
    IClientRegistry? clientRegistry = null,
    TimeProvider? timeProvider = null) : IAssignedReviewDiscoveryService
{
    private static readonly ActivitySource ActivitySource = new("MeisterProPR.Infrastructure");
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>
    ///     Resolves a <see cref="GitHttpClient" /> for the given organization URL.
    ///     Exposed as a delegate so tests can inject a mock without requiring a real VssConnection.
    /// </summary>
    internal Func<string, CancellationToken, Task<GitHttpClient>>? GitClientResolver { get; set; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AssignedCodeReviewRef>> ListAssignedOpenReviewsAsync(
        CrawlConfigurationDto config,
        CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), this._clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var discoveryToken = linked.Token;
        discoveryToken.ThrowIfCancellationRequested();
        var configuredReviewer = await AwaitSdkAsync(this.ResolveConfiguredReviewerAsync(config, discoveryToken), discoveryToken);

        using var activity = ActivitySource.StartActivity("AdoAssignedPrFetcher.GetAssignedOpenPullRequests");
        activity?.SetTag("ado.org", config.ProviderScopePath);
        activity?.SetTag("ado.project", config.ProviderProjectKey);

        var gitClient = await AwaitSdkAsync(this.ResolveGitClientAsync(config, discoveryToken), discoveryToken);
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, config.ProviderScopePath);

        var criteria = new GitPullRequestSearchCriteria
        {
            Status = PullRequestStatus.Active,
        };

        if (configuredReviewer.ReviewerId.HasValue)
        {
            criteria.ReviewerId = configuredReviewer.ReviewerId.Value;
        }

        var discovered = await ProviderRestPager.LoadAllAsync(
            async (page, size, ct) =>
            {
                var raw = await AwaitSdkAsync(
                    gitClient.GetPullRequestsByProjectAsync(
                        config.ProviderProjectKey, criteria, skip: page == 1 ? null : (page - 1) * size,
                        top: size, userState: null, cancellationToken: ct), ct);
                if (raw.Count > size || raw.Any(pr => pr.PullRequestId <= 0))
                {
                    throw new InvalidOperationException("The provider returned invalid assigned pull request discovery.");
                }

                return new ProviderRestPager.RestPage<GitPullRequest>(raw, raw.Count == size);
            },
            pr => pr.PullRequestId.ToString(CultureInfo.InvariantCulture), "assigned pull requests",
            discoveryToken, pageSize: 200, maxPages: 100);
        var prs = discovered.ToList();

        activity?.SetTag("ado.prs_found", prs.Count);

        if (configuredReviewer.Identity is not null && !configuredReviewer.ReviewerId.HasValue)
        {
            prs = prs
                .Where(pr => ContainsReviewer(pr, configuredReviewer.Identity))
                .ToList();
            activity?.SetTag("ado.prs_after_reviewer_filter", prs.Count);
        }

        // Apply repo and branch filters when the config specifies any.
        if (config.RepoFilters.Count > 0)
        {
            prs = prs
                .Where(pr => MatchesRepoFilters(config.RepoFilters, pr))
                .ToList();
            activity?.SetTag("ado.prs_after_filter", prs.Count);
        }

        var results = new List<AssignedCodeReviewRef>(prs.Count);
        foreach (var pr in prs)
        {
            discoveryToken.ThrowIfCancellationRequested();
            try
            {
                var repositoryId = pr.Repository?.Id.ToString();
                if (string.IsNullOrWhiteSpace(repositoryId))
                {
                    continue;
                }

                var iterations = await AwaitSdkAsync(
                    gitClient.GetPullRequestIterationsAsync(
                        config.ProviderProjectKey,
                        repositoryId,
                        pr.PullRequestId,
                        false,
                        null,
                        discoveryToken), discoveryToken);

                var latestIteration = iterations.Count > 0 ? iterations.Max(i => i.Id ?? 1) : 1;
                ReviewRevision? reviewRevision = null;
                try
                {
                    reviewRevision = await CreateReviewRevisionAsync(
                        gitClient,
                        config.ProviderProjectKey,
                        repositoryId,
                        pr.PullRequestId,
                        latestIteration,
                        discoveryToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !discoveryToken.IsCancellationRequested &&
                                           !AdoReadFailures.IsThrottled(ex) && !AdoReadFailures.DeniedStatus(ex).HasValue)
                {
                    LogReviewRevisionFetchWarning(logger, pr.PullRequestId, latestIteration, ex);
                }

                var repository = new RepositoryRef(
                    host,
                    repositoryId,
                    config.ProviderProjectKey,
                    config.ProviderProjectKey,
                    pr.Repository?.Name);
                var review = new CodeReviewRef(
                    repository,
                    CodeReviewPlatformKind.PullRequest,
                    pr.PullRequestId.ToString(CultureInfo.InvariantCulture),
                    pr.PullRequestId);

                results.Add(
                    new AssignedCodeReviewRef(
                        host,
                        repository,
                        review,
                        latestIteration,
                        pr.Title,
                        pr.Repository?.Name,
                        StripRefsHeads(pr.SourceRefName ?? string.Empty),
                        StripRefsHeads(pr.TargetRefName ?? string.Empty),
                        reviewRevision));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !discoveryToken.IsCancellationRequested &&
                                       !AdoReadFailures.IsThrottled(ex) && !AdoReadFailures.DeniedStatus(ex).HasValue)
            {
                LogIterationFetchWarning(logger, pr.PullRequestId, ex);
            }
        }

        discoveryToken.ThrowIfCancellationRequested();
        return results;
    }

    private static async Task<T> AwaitSdkAsync<T>(Task<T> work, CancellationToken ct)
    {
        _ = work.ContinueWith(
            task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var result = await work.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<ConfiguredReviewer> ResolveConfiguredReviewerAsync(
        CrawlConfigurationDto config,
        CancellationToken cancellationToken)
    {
        if (clientRegistry is null)
        {
            return new ConfiguredReviewer(null, null);
        }

        var host = new ProviderHostRef(ScmProvider.AzureDevOps, config.ProviderScopePath);
        var reviewer = await clientRegistry.GetReviewerIdentityAsync(config.ClientId, host, cancellationToken);
        if (reviewer is null)
        {
            return new ConfiguredReviewer(null, null);
        }

        return new ConfiguredReviewer(
            reviewer,
            Guid.TryParse(reviewer.ExternalUserId, out var reviewerId)
                ? reviewerId
                : null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to get iterations for PR #{PrId}")]
    private static partial void LogIterationFetchWarning(ILogger logger, int prId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Failed to enrich PR #{PrId} with revision details for iteration {IterationId}; continuing without ReviewRevision snapshot")]
    private static partial void LogReviewRevisionFetchWarning(ILogger logger, int prId, int iterationId, Exception ex);

    private async Task<GitHttpClient> ResolveGitClientAsync(CrawlConfigurationDto config, CancellationToken ct)
    {
        var credentials = await AdoProviderAdapterHelpers.ResolveCredentialsAsync(
            connectionRepository,
            config.ClientId,
            config.ProviderScopePath,
            ct);

        if (this.GitClientResolver is not null)
        {
            return await this.GitClientResolver(config.ProviderScopePath, ct);
        }

        var connection = await connectionFactory.GetConnectionAsync(config.ProviderScopePath, credentials, ct);
        return await connection.GetClientAsync<GitHttpClient>(ct);
    }

    private static async Task<ReviewRevision?> CreateReviewRevisionAsync(
        GitHttpClient gitClient,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int latestIterationId,
        CancellationToken ct)
    {
        if (latestIterationId <= 0)
        {
            return null;
        }

        var latestIteration = await AwaitSdkAsync(
            gitClient.GetPullRequestIterationAsync(
                projectId,
                repositoryId,
                pullRequestId,
                latestIterationId,
                cancellationToken: ct), ct);

        var headSha = latestIteration.SourceRefCommit?.CommitId;
        var baseSha = latestIteration.CommonRefCommit?.CommitId;
        if (string.IsNullOrWhiteSpace(headSha) || string.IsNullOrWhiteSpace(baseSha))
        {
            return null;
        }

        var providerRevisionId = latestIterationId.ToString(CultureInfo.InvariantCulture);
        return new ReviewRevision(headSha, baseSha, baseSha, providerRevisionId, $"{baseSha}...{headSha}");
    }

    /// <summary>
    ///     Returns true if the PR matches at least one repo filter (and its optional branch patterns).
    /// </summary>
    private static bool MatchesRepoFilters(
        IReadOnlyList<CrawlRepoFilterDto> filters,
        GitPullRequest pr)
    {
        var repoName = pr.Repository?.Name ?? string.Empty;

        foreach (var filter in filters)
        {
            if (!string.Equals(filter.RepositoryName, repoName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Repo matched — check branch patterns (empty list = all branches accepted).
            if (filter.TargetBranchPatterns.Count == 0)
            {
                return true;
            }

            var targetBranch = StripRefsHeads(pr.TargetRefName ?? string.Empty);
            return MatchesBranchPatterns(filter.TargetBranchPatterns, targetBranch);
        }

        return false;
    }

    private static bool ContainsReviewer(GitPullRequest pullRequest, ReviewerIdentity reviewer)
    {
        return pullRequest.Reviewers?.Any(candidate =>
            string.Equals(candidate.Id, reviewer.ExternalUserId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.UniqueName, reviewer.Login, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.DisplayName, reviewer.DisplayName, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static string StripRefsHeads(string branch)
    {
        return branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch[11..] : branch;
    }

    private static bool MatchesBranchPatterns(IReadOnlyList<string> patterns, string branch)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(patterns);
        return matcher.Match(branch).HasMatches;
    }

    private sealed record ConfiguredReviewer(ReviewerIdentity? Identity, Guid? ReviewerId);
}
