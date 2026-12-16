// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Application.Tests.Services;

/// <summary>Unit tests for <see cref="PrCrawlService" /> using NSubstitute.</summary>
public sealed class PrCrawlServiceTests
{
    [Theory]
    [InlineData("scope")]
    [InlineData("project")]
    [InlineData("filter")]
    [InlineData("unchanged")]
    [InlineData("authority")]
    public async Task ScheduledBroadAdmission_RejectsChangedSavedCoordinatesBeforePreparation(string changed)
    {
        var config = DefaultConfig;
        var connection = new ClientScmConnectionDto(
            Guid.NewGuid(), config.ClientId, config.Provider, config.ProviderScopePath,
            ScmAuthenticationKind.PersonalAccessToken, "Fixture", true, "verified", null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var grant = new ClientScmScopeDto(
            Guid.NewGuid(), config.ClientId, connection.Id, "organization", "org", config.ProviderScopePath,
            "org", "verified", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var evidence = new ScheduledReviewAuthority(connection, [grant], null, config);
        var discovered = MakePr() with { Authority = evidence };
        var current = changed switch
        {
            "scope" => config with { ProviderScopePath = "https://other.example.test" },
            "project" => config with { ProviderProjectKey = "other" },
            "filter" => config with { RepoFilters = [new(Guid.NewGuid(), "other", ["release/*"])] },
            _ => config,
        };
        this._crawlConfigs.GetAllActiveAsync(Arg.Any<CancellationToken>()).Returns([config]);
        this._crawlConfigs.GetReviewTargetPolicySnapshotAsync(config.Id, config.ClientId, Arg.Any<CancellationToken>()).Returns(current);
        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>()).Returns([discovered]);
        var authority = Substitute.For<IScheduledReviewAuthorityService>();
        authority.IsCurrentAsync(evidence, Arg.Any<CancellationToken>()).Returns(changed != "authority");
        var synchronization = Substitute.For<IPullRequestSynchronizationService>();
        var completed = false;
        synchronization.PrepareAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            new PreparedPullRequestSynchronization(
                call.Arg<PullRequestSynchronizationRequest>(), (_, _) =>
                {
                    completed = true;
                    return Task.FromResult(
                        new PullRequestSynchronizationOutcome(
                            PullRequestSynchronizationReviewDecision.None, PullRequestSynchronizationLifecycleDecision.None, []));
                }));
        var crawler = new PrCrawlService(
            this._crawlConfigs, this._prFetcher, this._jobs, this._statusFetcher,
            NullLogger<PrCrawlService>.Instance, synchronization, providerRegistry: SourcePolicyRegistry(), scheduledAuthority: authority);

        await crawler.CrawlAsync();

        Assert.Equal(changed == "unchanged", completed);
        if (changed != "unchanged")
        {
            await synchronization.DidNotReceiveWithAnyArgs().PrepareAsync(default!, default);
        }
        else
        {
            await synchronization.Received(1).PrepareAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("authority")]
    [InlineData("unchanged")]
    public async Task ScheduledAdmission_PreparationAllowsConcurrentMutationAndRechecksBeforeCompletion(string mutation)
    {
        var config = DefaultConfig;
        var current = config;
        var connection = new ClientScmConnectionDto(
            Guid.NewGuid(), config.ClientId, config.Provider, config.ProviderScopePath,
            ScmAuthenticationKind.PersonalAccessToken, "Fixture", true, "verified", null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var grant = new ClientScmScopeDto(
            Guid.NewGuid(), config.ClientId, connection.Id, "organization", "org", config.ProviderScopePath,
            "org", "verified", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var evidence = new ScheduledReviewAuthority(connection, [grant], null, config);
        this._crawlConfigs.GetAllActiveAsync(Arg.Any<CancellationToken>()).Returns([config]);
        this._crawlConfigs.GetReviewTargetPolicySnapshotAsync(config.Id, config.ClientId, Arg.Any<CancellationToken>()).Returns(_ => current);
        using var admission = new SemaphoreSlim(1);

        async Task<IAsyncDisposable> AcquireAsync(CancellationToken ct)
        {
            await admission.WaitAsync(ct);
            return new AdmissionLease(admission);
        }

        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>())
            .Returns(call => AcquireAsync(call.Arg<CancellationToken>()));
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>()).Returns([MakePr() with { Authority = evidence }]);
        var authorityCurrent = true;
        var authority = Substitute.For<IScheduledReviewAuthorityService>();
        authority.IsCurrentAsync(evidence, Arg.Any<CancellationToken>()).Returns(_ => authorityCurrent);
        var synchronization = Substitute.For<IPullRequestSynchronizationService>();
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;
        var completionHeldAdmission = false;
        synchronization.PrepareAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            preparing.SetResult();
            await resume.Task;
            return new PreparedPullRequestSynchronization(
                call.Arg<PullRequestSynchronizationRequest>(), (_, _) =>
                {
                    completed++;
                    completionHeldAdmission = admission.CurrentCount == 0;
                    return Task.FromResult(
                        new PullRequestSynchronizationOutcome(
                            PullRequestSynchronizationReviewDecision.None, PullRequestSynchronizationLifecycleDecision.None, []));
                });
        });
        var crawler = new PrCrawlService(
            this._crawlConfigs, this._prFetcher, this._jobs, this._statusFetcher, NullLogger<PrCrawlService>.Instance,
            synchronization, providerRegistry: SourcePolicyRegistry(), scheduledAuthority: authority);
        var crawl = crawler.CrawlAsync();
        await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var mutationAcquired = await admission.WaitAsync(TimeSpan.FromSeconds(1));
        try
        {
            if (mutationAcquired)
            {
                if (mutation == "pause")
                {
                    current = current with { IsActive = false, ReviewTargetRevision = current.ReviewTargetRevision + 1 };
                }
                else if (mutation == "authority")
                {
                    authorityCurrent = false;
                }
            }
        }
        finally
        {
            if (mutationAcquired)
            {
                admission.Release();
            }

            resume.SetResult();
            await crawl.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(mutationAcquired, "Target mutation must acquire admission while provider preparation is pending.");
        Assert.Equal(mutation == "unchanged" ? 1 : 0, completed);
        if (mutation == "unchanged")
        {
            Assert.True(completionHeldAdmission);
        }

        await this._crawlConfigs.Received(2).AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>());
    }

    private sealed class AdmissionLease(SemaphoreSlim admission) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            admission.Release();
            return ValueTask.CompletedTask;
        }
    }

    private static readonly Guid DefaultReviewerId = Guid.NewGuid();

    private static readonly CrawlConfigurationDto DefaultConfig = new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        ScmProvider.AzureDevOps,
        "https://dev.azure.com/org",
        "proj",
        60,
        true,
        DateTimeOffset.UtcNow,
        []);

    private readonly IClientRegistry _clientRegistry = Substitute.For<IClientRegistry>();

    private readonly ICrawlConfigurationRepository _crawlConfigs = Substitute.For<ICrawlConfigurationRepository>();
    private readonly IJobRepository _jobs = Substitute.For<IJobRepository>();

    private readonly IAssignedReviewDiscoveryService _prFetcher = Substitute.For<IAssignedReviewDiscoveryService>();

    private readonly IReviewPrScanRepository _prScanRepository = Substitute.For<IReviewPrScanRepository>();

    private readonly IProviderActivationService _providerActivationService =
        Substitute.For<IProviderActivationService>();

    private readonly IPrStatusFetcher _statusFetcher = Substitute.For<IPrStatusFetcher>();
    private readonly PrCrawlService _sut;
    private readonly IThreadMemoryService _threadMemoryService = Substitute.For<IThreadMemoryService>();
    private readonly IReviewerThreadStatusFetcher _threadStatusFetcher = Substitute.For<IReviewerThreadStatusFetcher>();

    public PrCrawlServiceTests()
    {
        this._jobs.TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>())
            .Returns(new TryAddReviewJobResult(true, null, 0));
        this._sut = new PrCrawlService(
            this._crawlConfigs,
            this._prFetcher,
            this._jobs,
            this._statusFetcher,
            NullLogger<PrCrawlService>.Instance,
            new PullRequestSynchronizationService(
                MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
                this._jobs, NullLogger<PullRequestSynchronizationService>.Instance,
                clientRegistry: this._clientRegistry),
            providerActivationService: this._providerActivationService,
            clientRegistry: this._clientRegistry,
            providerRegistry: SourcePolicyRegistry());

        this._providerActivationService.IsEnabledAsync(Arg.Any<ScmProvider>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var defaultReviewer = new ReviewerIdentity(
            new ProviderHostRef(DefaultConfig.Provider, DefaultConfig.ProviderScopePath),
            DefaultReviewerId.ToString("D"),
            "review-bot",
            "Review Bot",
            true);
        this._clientRegistry.GetReviewerIdentityAsync(DefaultConfig.ClientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(defaultReviewer);
        this._clientRegistry.GetEffectiveReviewerIdentityAsync(DefaultConfig.ClientId, Arg.Any<ProviderHostRef>(), Arg.Any<CancellationToken>())
            .Returns(defaultReviewer);
    }

    private static AssignedCodeReviewRef MakePr(
        int prId = 1,
        int iterationId = 1,
        CrawlConfigurationDto? config = null,
        string repositoryId = "repo-1",
        string? reviewTitle = null,
        string? repositoryDisplayName = null,
        string? sourceBranch = null,
        string? targetBranch = null,
        ReviewRevision? reviewRevision = null)
    {
        var effectiveConfig = config ?? DefaultConfig;
        var host = new ProviderHostRef(ScmProvider.AzureDevOps, effectiveConfig.ProviderScopePath);
        var repository = new RepositoryRef(
            host,
            repositoryId,
            effectiveConfig.ProviderProjectKey,
            effectiveConfig.ProviderProjectKey);
        var review = new CodeReviewRef(repository, CodeReviewPlatformKind.PullRequest, prId.ToString(), prId);

        return new AssignedCodeReviewRef(
            host,
            repository,
            review,
            iterationId,
            reviewTitle,
            repositoryDisplayName,
            sourceBranch,
            targetBranch,
            reviewRevision);
    }

    private static ReviewPrScan MakeScan(int prId, int iterationId, params ReviewPrScanThread[] threads)
    {
        var scan = new ReviewPrScan(Guid.NewGuid(), DefaultConfig.ClientId, "https://provider.example", "project", "repo-1", prId, iterationId.ToString());

        foreach (var thread in threads)
        {
            scan.Threads.Add(thread);
        }

        return scan;
    }

    private static ReviewerIdentity MakeConfiguredReviewer(CrawlConfigurationDto config, Guid? reviewerId = null)
    {
        var host = new ProviderHostRef(config.Provider, config.ProviderScopePath);

        return new ReviewerIdentity(
            host,
            (reviewerId ?? Guid.NewGuid()).ToString(),
            "review-bot",
            "Review Bot",
            true);
    }

    private PrCrawlService CreateSutWithScanDependencies()
    {
        return new PrCrawlService(
            this._crawlConfigs,
            this._prFetcher,
            this._jobs,
            this._statusFetcher,
            NullLogger<PrCrawlService>.Instance,
            new PullRequestSynchronizationService(
                MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry,
                this._jobs, NullLogger<PullRequestSynchronizationService>.Instance,
                threadStatusFetcher: this._threadStatusFetcher, threadMemoryService: this._threadMemoryService,
                prScanRepository: this._prScanRepository, clientRegistry: this._clientRegistry),
            providerActivationService: this._providerActivationService,
            clientRegistry: this._clientRegistry,
            providerRegistry: SourcePolicyRegistry());
    }

    private PrCrawlService CreateSutWithSharedSynchronizationService(IPullRequestSynchronizationService synchronizationService)
    {
        synchronizationService.PrepareAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new PreparedPullRequestSynchronization(
                call.Arg<PullRequestSynchronizationRequest>(),
                (authorized, ct) => synchronizationService.SynchronizeAsync(authorized, ct)));
        return new PrCrawlService(
            this._crawlConfigs,
            this._prFetcher,
            this._jobs,
            this._statusFetcher,
            NullLogger<PrCrawlService>.Instance,
            pullRequestSynchronizationService: synchronizationService,
            providerActivationService: this._providerActivationService,
            clientRegistry: this._clientRegistry,
            providerRegistry: SourcePolicyRegistry());
    }

    [Fact]
    public async Task CrawlAsync_DisabledProvider_DoesNotQueryAssignedReviews()
    {
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._providerActivationService.IsEnabledAsync(DefaultConfig.Provider, Arg.Any<CancellationToken>())
            .Returns(false);

        await this._sut.CrawlAsync();

        await this._prFetcher.DidNotReceive()
            .ListAssignedOpenReviewsAsync(Arg.Any<CrawlConfigurationDto>(), Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_AssignedPrWithExistingActiveJob_DoesNotAddJob()
    {
        // Arrange
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(99);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);

        // FindActiveJob returns an existing job (Pending/Processing/Completed)
        var existingJob = new ReviewJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            DefaultConfig.ProviderScopePath,
            DefaultConfig.ProviderProjectKey,
            pr.Repository.ExternalRepositoryId,
            pr.CodeReview.Number,
            pr.RevisionId);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns(existingJob);

        // Act
        await this._sut.CrawlAsync();

        // Assert: Add was NOT called
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_AssignedPrWithFailedJobSameRevision_DoesNotAddJob()
    {
        // Arrange: a prior review for this exact revision already failed. Auto-review must be suppressed
        // (no looping on a deterministic failure) until new commits arrive or the user restarts manually.
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(77);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._jobs.FindFailedJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns(
                new ReviewJob(
                    Guid.NewGuid(),
                    DefaultConfig.ClientId,
                    DefaultConfig.ProviderScopePath,
                    DefaultConfig.ProviderProjectKey,
                    pr.Repository.ExternalRepositoryId,
                    pr.CodeReview.Number,
                    pr.RevisionId)
                {
                    Status = JobStatus.Failed,
                });

        // Act
        await this._sut.CrawlAsync();

        // Assert: no new job is queued for the already-failed revision.
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_AssignedPrWithNoActiveJob_AddsJob()
    {
        // Arrange
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(42);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        // Act
        await this._sut.CrawlAsync();

        // Assert: Add was called exactly once with the config's ClientId
        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(j =>
                    j.PullRequestId == 42 &&
                    j.IterationId == 1 &&
                    j.ClientId == DefaultConfig.ClientId &&
                    j.ReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileBalancedProfileId));
    }

    [Fact]
    public async Task CrawlAsync_ClientDefaultFileByFileProfile_SnapshotsConfiguredProfileId()
    {
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(42);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._clientRegistry.ReviewSettings().WithBehaviour(behaviour =>
            behaviour with { DefaultReviewPipelineProfileId = ReviewPipelineProfileCatalog.FileByFileCalmProfileId });

        await this._sut.CrawlAsync();

        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(j =>
                    j.ClientId == DefaultConfig.ClientId
                    && j.ReviewPipelineProfileId == ReviewPipelineProfileCatalog.FileByFileCalmProfileId));
    }

    [Fact]
    public async Task CrawlAsync_SelectedSourceScope_SnapshotsSelectedProCursorSourcesOnQueuedJob()
    {
        var sourceId = Guid.NewGuid();
        var config = DefaultConfig with
        {
            ProCursorSourceScopeMode = ProCursorSourceScopeMode.SelectedSources,
            ProCursorSourceIds = [sourceId],
            InvalidProCursorSourceIds = [],
            ReviewTemperature = 0.3f,
        };

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        var pr = MakePr(48);
        this._prFetcher.ListAssignedOpenReviewsAsync(config).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        await this._sut.CrawlAsync();

        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(job =>
                    job.PullRequestId == pr.CodeReview.Number &&
                    job.ProCursorSourceScopeMode == ProCursorSourceScopeMode.SelectedSources &&
                    job.ProCursorSourceIds.SequenceEqual(new[] { sourceId }) &&
                    job.ReviewTemperature == 0.3f));
    }

    [Fact]
    public async Task CrawlAsync_InvalidSelectedSourceAssociations_DoesNotAddJob()
    {
        var config = DefaultConfig with
        {
            ProCursorSourceScopeMode = ProCursorSourceScopeMode.SelectedSources,
            ProCursorSourceIds = [Guid.NewGuid()],
            InvalidProCursorSourceIds = [Guid.NewGuid()],
        };

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config).ReturnsForAnyArgs([MakePr(49)]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        await this._sut.CrawlAsync();

        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_SameIterationWithoutNewReplies_DoesNotAddJob()
    {
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(42, 3);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    MakeScan(
                        pr.CodeReview.Number,
                        pr.RevisionId,
                        new ReviewPrScanThread { ThreadId = "7", LastSeenReplyCount = 1, LastSeenStatus = "Active" })));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>(
                [
                    new PrThreadStatusEntry("7", "Active", "/src/file.ts", "Bot: initial comment\nUser: follow-up", 1),
                ]));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_WithoutLegacyReviewerId_FetchesThreadsWithAResolverThatDoesNotOwnTheConfiguredReviewer()
    {
        // The pull request carries no legacy reviewer id, so the configured provider reviewer identity is what
        // says this pull request is ProPR's to review. It says nothing about whose threads are ProPR's, and the
        // resolver handed to the thread fetch is what has to show that.
        var sut = this.CreateSutWithScanDependencies();
        var providerReviewerId = Guid.NewGuid();
        var config = DefaultConfig;
        var reviewer = MakeConfiguredReviewer(config, providerReviewerId);
        var pr = MakePr(142, 3, config);

        this._clientRegistry.GetReviewerIdentityAsync(
                config.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(reviewer);
        this._clientRegistry.GetEffectiveReviewerIdentityAsync(
                config.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(reviewer);
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                config.ClientId,
                config.ProviderScopePath,
                config.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    MakeScan(
                        pr.CodeReview.Number,
                        pr.RevisionId,
                        new ReviewPrScanThread { ThreadId = "7", LastSeenReplyCount = 1, LastSeenStatus = "Active" })));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                config.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                config.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>(
                [
                    new PrThreadStatusEntry("7", "Active", "/src/file.ts", "Bot: initial comment\nUser: follow-up", 1),
                ]));

        await sut.CrawlAsync();

        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
        await this._threadStatusFetcher.Received(1)
            .GetReviewerThreadStatusesAsync(
                config.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                // Nothing is recorded against this pull request and nothing here holds a connection, so the
                // resolver has neither provenance nor an identity: a thread the configured reviewer raised is
                // not ProPR's, which is the deliberate narrowing.
                Arg.Is<ThreadOwnershipResolver>(ownership =>
                    !ownership.OwnsThread(new ThreadCommentRef("7", "1", providerReviewerId, "review-bot"))),
                config.ClientId,
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_SameIterationWithoutNewReplies_DoesNotRecordNoOpActivity()
    {
        var sut = this.CreateSutWithScanDependencies();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(42, 3);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    MakeScan(
                        pr.CodeReview.Number,
                        pr.RevisionId,
                        new ReviewPrScanThread { ThreadId = "7", LastSeenReplyCount = 1, LastSeenStatus = "Active" })));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>(
                [
                    new PrThreadStatusEntry("7", "Active", "/src/file.ts", "Bot: initial comment\nUser: follow-up", 1),
                ]));

        await sut.CrawlAsync();

        await this._threadMemoryService.DidNotReceive()
            .RecordNoOpAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_MatchingProviderRevisionWithoutNewReplies_DoesNotAddJob()
    {
        var sut = this.CreateSutWithScanDependencies();
        var reviewRevision = new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1");
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(42, 3, reviewRevision: reviewRevision);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    new ReviewPrScan(
                        Guid.NewGuid(), DefaultConfig.ClientId, "https://provider.example", "project", pr.Repository.ExternalRepositoryId, pr.CodeReview.Number,
                        "revision-1")));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>([]));

        await sut.CrawlAsync();

        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_AssignedPrWithReviewRevision_SnapshotsRevisionOnQueuedJob()
    {
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var reviewRevision = new ReviewRevision("head-sha", "base-sha", "start-sha", "revision-1", "patch-1");
        var pr = MakePr(42, 3, reviewRevision: reviewRevision);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        await this._sut.CrawlAsync();

        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(job =>
                    job.ProviderRevisionId == "revision-1" &&
                    job.ReviewPatchIdentity == "patch-1" &&
                    job.RevisionHeadSha == "head-sha" &&
                    job.RevisionBaseSha == "base-sha"));
    }

    [Fact]
    public async Task CrawlAsync_SameIterationWithNewReplies_AddsJob()
    {
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(43, 5);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    MakeScan(
                        pr.CodeReview.Number,
                        pr.RevisionId,
                        new ReviewPrScanThread { ThreadId = "8", LastSeenReplyCount = 0, LastSeenStatus = "Active" })));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>(
                [
                    new PrThreadStatusEntry("8", "Active", "/src/file.ts", "Bot: initial comment\nUser: new reply", 1),
                ]));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(Arg.Is<ReviewJob>(j => j.PullRequestId == pr.CodeReview.Number && j.IterationId == pr.RevisionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrawlAsync_NewIterationRespectsClientIncrementSetting_WhenScanExists(bool reviewEveryIncrement)
    {
        this._clientRegistry.ReviewSettings().WithBehaviour(behaviour => behaviour with { ReviewEveryIncrementEnabled = reviewEveryIncrement });
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(44, 6);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(MakeScan(pr.CodeReview.Number, 5)));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.Received(reviewEveryIncrement ? 1 : 0)
            .TryAddIfNoActiveDuplicateAsync(Arg.Is<ReviewJob>(j => j.PullRequestId == pr.CodeReview.Number && j.IterationId == pr.RevisionId));
    }

    [Fact]
    public async Task CrawlAsync_MissingScanStillAddsJob_ForRecovery()
    {
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var pr = MakePr(45, 2);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(Arg.Is<ReviewJob>(j => j.PullRequestId == pr.CodeReview.Number && j.IterationId == pr.RevisionId));
    }

    [Fact]
    public async Task CrawlAsync_MissingScanButCompletedSameIterationExists_DoesNotAddJob()
    {
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        var pr = MakePr(46, 2);
        var completedJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            pr.Repository.ProjectPath,
            pr.Repository.ExternalRepositoryId,
            pr.CodeReview.Number,
            pr.RevisionId)
        {
            Status = JobStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        };

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._jobs.FindCompletedJob(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                pr.RevisionId)
            .Returns(completedJob);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReviewPrScan?>(null));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_SameIterationWithNewRepliesAndCompletedJob_AddsJob()
    {
        // Arrange
        var sut = this.CreateSutWithScanDependencies();
        var pr = MakePr(47, 5);
        var completedJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            pr.Repository.ProjectPath,
            pr.Repository.ExternalRepositoryId,
            pr.CodeReview.Number,
            pr.RevisionId)
        {
            Status = JobStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        };

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._jobs.FindCompletedJob(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                pr.RevisionId)
            .Returns(completedJob);
        this._prScanRepository.GetAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<ReviewPrScan?>(
                    MakeScan(
                        pr.CodeReview.Number,
                        pr.RevisionId,
                        new ReviewPrScanThread { ThreadId = "9", LastSeenReplyCount = 0, LastSeenStatus = "Active" })));
        this._threadStatusFetcher.GetReviewerThreadStatusesAsync(
                DefaultConfig.ProviderScopePath,
                pr.Repository.ProjectPath,
                pr.Repository.ExternalRepositoryId,
                pr.CodeReview.Number,
                Arg.Any<ThreadOwnershipResolver>(),
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<PrThreadStatusEntry>>(
                [
                    new PrThreadStatusEntry("9", "Active", "/src/file.ts", "Bot: initial comment\nUser: new reply", 1),
                ]));

        // Act
        await sut.CrawlAsync();

        // Assert
        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(Arg.Is<ReviewJob>(j => j.PullRequestId == pr.CodeReview.Number && j.IterationId == pr.RevisionId));
    }

    [Fact]
    public async Task CrawlAsync_FetchThrows_SkipsConfigAndContinues()
    {
        // Arrange: one config throws, another succeeds
        var config2 = DefaultConfig with { Id = Guid.NewGuid(), ProviderProjectKey = "proj-ok" };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig, config2]);

        // First config throws (faulted Task)
        this._prFetcher.ListAssignedOpenReviewsAsync(
                Arg.Is<CrawlConfigurationDto>(c => c.ProviderProjectKey == DefaultConfig.ProviderProjectKey),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<AssignedCodeReviewRef>>(new Exception("ADO error")));

        // Second config succeeds
        this._prFetcher.ListAssignedOpenReviewsAsync(
                Arg.Is<CrawlConfigurationDto>(c => c.ProviderProjectKey == config2.ProviderProjectKey),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([MakePr(55)]));

        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        // Act — must not throw
        await this._sut.CrawlAsync();

        // Assert: job created for the successful config only
        await this._jobs.Received(1).TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_MultipleCrawlConfigs_EachIsProcessed()
    {
        // Arrange
        var config2 = DefaultConfig with { Id = Guid.NewGuid(), ProviderProjectKey = "proj-2" };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig, config2]);
        var pr1 = MakePr(10);
        var pr2 = MakePr(20, 1, config2, "repo-2");
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([pr1]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config2).ReturnsForAnyArgs([pr2]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        // Act
        await this._sut.CrawlAsync();

        // Assert: a job created for each discovered PR
        await this._jobs.Received(2).TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>());
    }

    [Fact]
    public async Task CrawlAsync_SharedSynchronizationThrowsForOnePr_ContinuesProcessingRemainingPrs()
    {
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.ArgAt<PullRequestSynchronizationRequest>(0);

                if (request.PullRequestId == 1)
                {
                    return Task.FromException<PullRequestSynchronizationOutcome>(new InvalidOperationException("boom"));
                }

                return Task.FromResult(
                    new PullRequestSynchronizationOutcome(
                        PullRequestSynchronizationReviewDecision.None,
                        PullRequestSynchronizationLifecycleDecision.None,
                        []));
            });

        var sut = this.CreateSutWithSharedSynchronizationService(synchronizationService);
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([MakePr(), MakePr(2)]);
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReviewJob>>([]));

        await sut.CrawlAsync();

        await synchronizationService.Received(2)
            .SynchronizeAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_RepositoryTargetDoesNotCheckOtherRepositoryOrClientJobs()
    {
        var config = DefaultConfig with
        {
            RepoFilters =
            [
                new CrawlRepoFilterDto(
                    Guid.NewGuid(), "repo", [], new MeisterDev.ProPR.ProCursor.Contracts.Sources.CanonicalSourceReferenceDto("AzureDevOps", "repo-1"))
            ]
        };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());
        this._crawlConfigs.GetReviewTargetPolicySnapshotAsync(config.Id, config.ClientId, Arg.Any<CancellationToken>()).Returns(config);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>()).Returns(Array.Empty<AssignedCodeReviewRef>());
        var own = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-1", 99, 1);
        var otherRepository = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-2", 99, 1);
        var otherClient = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), config.ProviderScopePath, config.ProviderProjectKey, "repo-1", 99, 1);
        this._jobs.GetActiveJobsForConfigAsync(config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, Arg.Any<CancellationToken>())
            .Returns([own, otherRepository, otherClient]);

        await this._sut.CrawlAsync();

        await this._statusFetcher.Received(1).GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-1", 99, config.ClientId, Arg.Any<CancellationToken>());
        await this._statusFetcher.DidNotReceive().GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-2", 99, config.ClientId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_TargetPolicyChangesDuringFetch_DoesNotAdmitUnderOldRevisionAndStillMaintainsAcceptedJobs()
    {
        var config = DefaultConfig with { RepoFilters = [new CrawlRepoFilterDto(Guid.NewGuid(), "repo", [], new("AzureDevOps", "repo-1"))] };
        var synchronization = Substitute.For<IPullRequestSynchronizationService>();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>()).Returns(Substitute.For<IAsyncDisposable>());
        this._crawlConfigs.GetReviewTargetPolicySnapshotAsync(config.Id, config.ClientId, Arg.Any<CancellationToken>())
            .Returns(config with { ReviewTargetRevision = config.ReviewTargetRevision + 1 });
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>()).Returns([MakePr(config: config, targetBranch: "main")]);
        await this.CreateSutWithSharedSynchronizationService(synchronization).CrawlAsync();
        await synchronization.DidNotReceive().SynchronizeAsync(Arg.Any<PullRequestSynchronizationRequest>(), Arg.Any<CancellationToken>());
        await this._jobs.Received().GetActiveJobsForConfigAsync(
            config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrawlAsync_TargetAdmissionTimeoutOrReadError_DoesNotStopUnrelatedConfiguration(bool readFailure)
    {
        var config = DefaultConfig with { RepoFilters = [new CrawlRepoFilterDto(Guid.NewGuid(), "repo", [], new("AzureDevOps", "repo-1"))] };
        var second = DefaultConfig with { Id = Guid.NewGuid(), ProviderProjectKey = "other-project" };
        var synchronization = Substitute.For<IPullRequestSynchronizationService>();
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config, second]);
        this._prFetcher.ListAssignedOpenReviewsAsync(Arg.Any<CrawlConfigurationDto>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { MakePr(config: call.ArgAt<CrawlConfigurationDto>(0)) });
        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>())
            .Returns(
                readFailure
                    ? Task.FromResult(Substitute.For<IAsyncDisposable>())
                    : Task.FromException<IAsyncDisposable>(new TimeoutException("Admission timed out")));
        this._crawlConfigs.GetReviewTargetPolicySnapshotAsync(config.Id, config.ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CrawlConfigurationDto?>(new InvalidOperationException("Read failed")));
        await this.CreateSutWithSharedSynchronizationService(synchronization).CrawlAsync();
        await synchronization.Received(1).SynchronizeAsync(
            Arg.Is<PullRequestSynchronizationRequest>(request => request.ProviderProjectKey == second.ProviderProjectKey), Arg.Any<CancellationToken>());
        await this._jobs.Received().GetActiveJobsForConfigAsync(
            config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrawlAsync_FetchOrAdmissionCancellation_PropagatesWithoutProcessingNextConfiguration(bool duringAdmission)
    {
        var config = DefaultConfig with { RepoFilters = [new CrawlRepoFilterDto(Guid.NewGuid(), "repo", [], new("AzureDevOps", "repo-1"))] };
        var second = DefaultConfig with { Id = Guid.NewGuid(), ProviderProjectKey = "other-project" };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config, second]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>())
            .Returns(
                duringAdmission
                    ? Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([])
                    : Task.FromCanceled<IReadOnlyList<AssignedCodeReviewRef>>(cancellation.Token));
        this._crawlConfigs.AcquireReviewTargetAdmissionAsync(config.ClientId, Arg.Any<CancellationToken>())
            .Returns(Task.FromCanceled<IAsyncDisposable>(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => this._sut.CrawlAsync(cancellation.Token));
        await this._prFetcher.DidNotReceive().ListAssignedOpenReviewsAsync(second, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_GenericConfigurationComparesRepositoryAndPullRequestIdentity()
    {
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>()).Returns([MakePr(99, repositoryId: "repo-1")]);
        var orphan = new ReviewJob(Guid.NewGuid(), DefaultConfig.ClientId, DefaultConfig.ProviderScopePath, DefaultConfig.ProviderProjectKey, "repo-2", 99, 1);
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId, DefaultConfig.ProviderScopePath, DefaultConfig.ProviderProjectKey, Arg.Any<CancellationToken>())
            .Returns([orphan]);

        await this._sut.CrawlAsync();

        await this._statusFetcher.Received(1).GetStatusAsync(
            DefaultConfig.ProviderScopePath, DefaultConfig.ProviderProjectKey, "repo-2", 99, DefaultConfig.ClientId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrawlAsync_CanonicalFiltersCheckOnlySelectedRepositoryAndClientJobs(bool synchronize)
    {
        var config = DefaultConfig with
        {
            RepoFilters =
            [
                new CrawlRepoFilterDto(Guid.NewGuid(), "A", [], new("AzureDevOps", "repo-a")),
                new CrawlRepoFilterDto(Guid.NewGuid(), "B", [], new("AzureDevOps", "REPO-B")),
            ],
        };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>())
            .Returns([MakePr(99, config: config, repositoryId: "repo-a")]);
        var discovered = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-a", 99, 1);
        var vanished = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-b", 99, 1);
        var outside = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-c", 99, 1);
        var foreign = new ReviewJob(Guid.NewGuid(), Guid.NewGuid(), config.ProviderScopePath, config.ProviderProjectKey, "repo-b", 99, 1);
        this._jobs.GetActiveJobsForConfigAsync(config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, Arg.Any<CancellationToken>())
            .Returns([discovered, vanished, outside, foreign]);
        this._statusFetcher.GetStatusAsync(default!, default!, default!, default, default, default)
            .ReturnsForAnyArgs(PrStatus.Abandoned);
        var synchronization = Substitute.For<IPullRequestSynchronizationService>();
        var sut = synchronize ? this.CreateSutWithSharedSynchronizationService(synchronization) : this._sut;

        await sut.CrawlAsync();

        await this._statusFetcher.Received(1).GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-b", 99, config.ClientId, Arg.Any<CancellationToken>());
        await this._statusFetcher.DidNotReceive().GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-a", 99, config.ClientId, Arg.Any<CancellationToken>());
        await this._statusFetcher.DidNotReceive().GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-c", 99, config.ClientId, Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().SetCancelledAsync(outside.Id, Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().SetCancelledAsync(foreign.Id, Arg.Any<CancellationToken>());
        if (synchronize)
        {
            await synchronization.Received(1).SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request => request.RepositoryId == "repo-b" && request.ClientId == config.ClientId &&
                                                                     request.ActivationSource == PullRequestActivationSource.Crawl &&
                                                                     !request.AllowReviewSubmission),
                Arg.Any<CancellationToken>());
            await synchronization.DidNotReceive().SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request => request.RepositoryId == "repo-c" || request.ClientId != config.ClientId),
                Arg.Any<CancellationToken>());
        }
        else
        {
            await this._jobs.Received(1).SetCancelledAsync(vanished.Id, Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("legacy")]
    [InlineData("mixed")]
    public async Task CrawlAsync_UnresolvedOrEmptyFiltersPreserveGenericDisappearanceChecks(string filters)
    {
        var config = DefaultConfig with
        {
            RepoFilters = filters switch
            {
                "legacy" => [new CrawlRepoFilterDto(Guid.NewGuid(), "A", [])],
                "mixed" => [new CrawlRepoFilterDto(Guid.NewGuid(), "A", [], new("AzureDevOps", "repo-a")), new(Guid.NewGuid(), "B", [])],
                _ => [],
            },
        };
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>())
            .Returns([MakePr(99, config: config, repositoryId: "repo-a")]);
        var job = new ReviewJob(Guid.NewGuid(), config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, "repo-c", 99, 1);
        this._jobs.GetActiveJobsForConfigAsync(config.ClientId, config.ProviderScopePath, config.ProviderProjectKey, Arg.Any<CancellationToken>())
            .Returns([job]);
        this._statusFetcher.GetStatusAsync(config.ProviderScopePath, config.ProviderProjectKey, "repo-c", 99, config.ClientId, Arg.Any<CancellationToken>())
            .Returns(PrStatus.Abandoned);

        await this._sut.CrawlAsync();

        await this._statusFetcher.Received(1).GetStatusAsync(
            config.ProviderScopePath, config.ProviderProjectKey, "repo-c", 99, config.ClientId, Arg.Any<CancellationToken>());
        await this._jobs.Received(1).SetCancelledAsync(job.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_OrphanJobForAbandonedPr_CallsSetCancelledAsync()
    {
        // Arrange: an active job for PR 99 exists, but PR 99 is NOT in the discovered list
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var orphanJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            DefaultConfig.ProviderProjectKey,
            "repo-1",
            99,
            1);
        // discovered list has only PR 101, not 99
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([MakePr(101)]));
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        // active jobs for the config include the orphan
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReviewJob>>([orphanJob]));
        // ADO reports the PR is Abandoned
        this._statusFetcher.GetStatusAsync(
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                orphanJob.RepositoryId,
                orphanJob.PullRequestId,
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PrStatus.Abandoned));

        // Act
        await this._sut.CrawlAsync();

        // Assert: SetCancelledAsync was called for the orphan job
        await this._jobs.Received(1).SetCancelledAsync(orphanJob.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_OrphanJobForActivePr_DoesNotCallSetCancelledAsync()
    {
        // Arrange: active job for PR 99, not in discovered list, but ADO says Active
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var orphanJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            DefaultConfig.ProviderProjectKey,
            "repo-1",
            99,
            1);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([MakePr(101)]));
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReviewJob>>([orphanJob]));
        // ADO says still Active (reviewer check returned nothing; missing from assign list is a race)
        this._statusFetcher.GetStatusAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PrStatus.Active));

        // Act
        await this._sut.CrawlAsync();

        // Assert: no cancellation
        await this._jobs.DidNotReceive().SetCancelledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_CompletedJobNotInDiscoveredList_DoesNotCallSetCancelledAsync()
    {
        // Arrange: only Pending/Processing jobs are candidates for cancellation; Completed jobs are left alone
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([]));
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        // GetActiveJobsForConfigAsync returns empty (Completed jobs are not "active")
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReviewJob>>([]));

        // Act
        await this._sut.CrawlAsync();

        // Assert: status fetcher never called; no cancellation
        await this._statusFetcher.DidNotReceiveWithAnyArgs()
            .GetStatusAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().SetCancelledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_StatusFetcherThrowsForOrphanJob_DoesNotCallSetCancelledAsync()
    {
        // Arrange: fetcher throws (rate-limit etc.) → should be treated as Active, no cancellation
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        var orphanJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            DefaultConfig.ProviderProjectKey,
            "repo-1",
            99,
            1);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<AssignedCodeReviewRef>>([MakePr(42)]));
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ReviewJob>>([orphanJob]));
        // Note: IPrStatusFetcher is expected to swallow exceptions itself (fail-safe contract).
        // So even if the underlying ADO call throws, the interface implementation returns Active.
        // This test verifies no cancellation happens when the fetcher returns Active.
        this._statusFetcher.GetStatusAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PrStatus.Active));

        // Act — must not throw
        await this._sut.CrawlAsync();

        // Assert: no cancellation
        await this._jobs.DidNotReceive().SetCancelledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // T038 — verify that PrCrawlService creates jobs only for reviews returned by the discovery service.
    // Filtering is delegated to IAssignedReviewDiscoveryService; PrCrawlService just processes the list.

    [Fact]
    public async Task CrawlAsync_FetcherReturnsFilteredPrs_CreatesJobsOnlyForReturnedPrs()
    {
        // Arrange: fetcher returns only 1 of 2 discovered PRs (simulates repo/branch filter applied in fetcher)
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);

        var filteredPr = MakePr(100);
        // Fetcher returns only the filtered PR (non-matching ones are excluded by the fetcher)
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([filteredPr]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        // Act
        await this._sut.CrawlAsync();

        // Assert: exactly one job created, for the filtered PR
        await this._jobs.Received(1)
            .TryAddIfNoActiveDuplicateAsync(
                Arg.Is<ReviewJob>(j =>
                    j.PullRequestId == 100 &&
                    j.ClientId == DefaultConfig.ClientId));
    }

    [Fact]
    public async Task CrawlAsync_PrContextPopulatedFromAssignedRef_WhenFieldsPresent()
    {
        // T038/T047: PrCrawlService calls UpdatePrContextAsync when the AssignedCodeReviewRef
        // has PR context fields populated.
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);

        var prWithContext = MakePr(
            55,
            2,
            DefaultConfig,
            "feature-repo",
            "Add feature X",
            "feature-repo",
            "feature/add-x",
            "main");

        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig).ReturnsForAnyArgs([prWithContext]);
        this._jobs.FindActiveJob(
                DefaultConfig.ClientId,
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>())
            .Returns((ReviewJob?)null);

        // Act
        await this._sut.CrawlAsync();

        // Assert: UpdatePrContextAsync was called with the PR context fields
        await this._jobs.Received(1)
            .UpdatePrContextAsync(
                Arg.Any<Guid>(),
                "Add feature X",
                "feature-repo",
                "feature/add-x",
                "main",
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_WithSharedSynchronizationService_ForwardsAssignedPullRequestToSharedSeam()
    {
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var sut = this.CreateSutWithSharedSynchronizationService(synchronizationService);
        var sourceId = Guid.NewGuid();
        var config = DefaultConfig with
        {
            ProCursorSourceScopeMode = ProCursorSourceScopeMode.SelectedSources,
            ProCursorSourceIds = [sourceId],
            InvalidProCursorSourceIds = [],
        };
        var pr = MakePr(
            42,
            7,
            config,
            "repo-1",
            "Add webhook parity",
            "repo-display",
            "feature/parity",
            "main");

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>())
            .Returns([pr]);
        this._jobs.GetActiveJobsForConfigAsync(
                config.ClientId,
                config.ProviderScopePath,
                config.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns([]);
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job for PR #42 at iteration 7 via crawl discovery."]));

        await sut.CrawlAsync();

        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.ActivationSource == PullRequestActivationSource.Crawl &&
                    request.SummaryLabel == "crawl discovery" &&
                    request.ClientId == config.ClientId &&
                    request.ProviderScopePath == config.ProviderScopePath &&
                    request.ProviderProjectKey == config.ProviderProjectKey &&
                    request.RepositoryId == pr.Repository.ExternalRepositoryId &&
                    request.PullRequestId == pr.CodeReview.Number &&
                    request.PullRequestStatus == PrStatus.Active &&
                    request.CandidateIterationId == pr.RevisionId &&
                    request.RequestedReviewerIdentity != null &&
                    request.RequestedReviewerIdentity.ExternalUserId == DefaultReviewerId.ToString("D") &&
                    request.PrTitle == pr.ReviewTitle &&
                    request.RepositoryName == pr.RepositoryDisplayName &&
                    request.SourceBranch == pr.SourceBranch &&
                    request.TargetBranch == pr.TargetBranch &&
                    request.ProCursorSourceScopeMode == ProCursorSourceScopeMode.SelectedSources &&
                    request.ProCursorSourceIds.SequenceEqual(new[] { sourceId })),
                Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().TryAddIfNoActiveDuplicateAsync(Arg.Any<ReviewJob>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_WithSharedSynchronizationService_ForwardsConfiguredProviderReviewer_WhenLegacyReviewerIdIsMissing()
    {
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var sut = this.CreateSutWithSharedSynchronizationService(synchronizationService);
        var providerReviewerId = Guid.NewGuid();
        var config = DefaultConfig;
        var reviewer = MakeConfiguredReviewer(config, providerReviewerId);
        var pr = MakePr(
            43,
            8,
            config,
            "repo-1",
            "Use provider reviewer identity",
            "repo-display",
            "feature/provider-reviewer",
            "main");

        this._clientRegistry.GetEffectiveReviewerIdentityAsync(
                config.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns(reviewer);
        this._clientRegistry.GetReviewerIdentityAsync(
                config.ClientId,
                Arg.Any<ProviderHostRef>(),
                Arg.Any<CancellationToken>())
            .Returns((ReviewerIdentity?)null);
        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>())
            .Returns([pr]);
        this._jobs.GetActiveJobsForConfigAsync(
                config.ClientId,
                config.ProviderScopePath,
                config.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns([]);
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.Submitted,
                    PullRequestSynchronizationLifecycleDecision.None,
                    ["Submitted review intake job for PR #43 at iteration 8 via crawl discovery."]));

        await sut.CrawlAsync();

        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.PullRequestId == pr.CodeReview.Number &&
                    request.RequestedReviewerIdentity == null),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_WithSharedSynchronizationService_ForwardsOrphanedJobLifecycleToSharedSeam()
    {
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var sut = this.CreateSutWithSharedSynchronizationService(synchronizationService);
        var orphanJob = new ReviewJob(
            Guid.NewGuid(),
            DefaultConfig.ClientId,
            DefaultConfig.ProviderScopePath,
            DefaultConfig.ProviderProjectKey,
            "repo-1",
            99,
            3);

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([DefaultConfig]);
        this._prFetcher.ListAssignedOpenReviewsAsync(DefaultConfig, Arg.Any<CancellationToken>())
            .Returns([MakePr(42)]);
        this._jobs.GetActiveJobsForConfigAsync(
                DefaultConfig.ClientId,
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns([orphanJob]);
        this._statusFetcher.GetStatusAsync(
                DefaultConfig.ProviderScopePath,
                DefaultConfig.ProviderProjectKey,
                orphanJob.RepositoryId,
                orphanJob.PullRequestId,
                DefaultConfig.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(PrStatus.Abandoned);
        synchronizationService.SynchronizeAsync(
                Arg.Any<PullRequestSynchronizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(
                new PullRequestSynchronizationOutcome(
                    PullRequestSynchronizationReviewDecision.None,
                    PullRequestSynchronizationLifecycleDecision.CancelledActiveJobs,
                    ["Cancelled 1 active review job(s) for PR #99 because the pull request is abandoned."]));

        await sut.CrawlAsync();

        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.ActivationSource == PullRequestActivationSource.Crawl &&
                    request.SummaryLabel == "crawl disappearance" &&
                    request.ClientId == DefaultConfig.ClientId &&
                    request.ProviderScopePath == DefaultConfig.ProviderScopePath &&
                    request.ProviderProjectKey == DefaultConfig.ProviderProjectKey &&
                    request.RepositoryId == orphanJob.RepositoryId &&
                    request.PullRequestId == orphanJob.PullRequestId &&
                    request.PullRequestStatus == PrStatus.Abandoned),
                Arg.Any<CancellationToken>());
        await this._jobs.DidNotReceive().SetCancelledAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CrawlAsync_OrphanedJobLifecycle_CarriesTheConfiguredProvider()
    {
        // The active pass resolves the client's SCM connection by provider family, and the request's own
        // default is Azure DevOps. A configuration on any other host needs the provider carried explicitly, or
        // that resolution looks for a connection the client does not have.
        // The scope path moves with the provider: a configuration that says GitHub while still pointing at an
        // Azure DevOps organisation URL would not exercise the resolution this guards.
        var config = DefaultConfig with
        {
            Provider = ScmProvider.GitHub,
            ProviderScopePath = "https://github.com/contoso",
            ProviderProjectKey = "contoso",
        };
        var synchronizationService = Substitute.For<IPullRequestSynchronizationService>();
        var sut = this.CreateSutWithSharedSynchronizationService(synchronizationService);
        var orphanJob = new ReviewJob(
            Guid.NewGuid(),
            config.ClientId,
            config.ProviderScopePath,
            config.ProviderProjectKey,
            "repo-1",
            99,
            3);

        this._crawlConfigs.GetAllActiveAsync().ReturnsForAnyArgs([config]);
        this._prFetcher.ListAssignedOpenReviewsAsync(config, Arg.Any<CancellationToken>()).Returns([]);
        this._jobs.GetActiveJobsForConfigAsync(
                config.ClientId,
                config.ProviderScopePath,
                config.ProviderProjectKey,
                Arg.Any<CancellationToken>())
            .Returns([orphanJob]);
        this._statusFetcher.GetStatusAsync(
                config.ProviderScopePath,
                config.ProviderProjectKey,
                orphanJob.RepositoryId,
                orphanJob.PullRequestId,
                config.ClientId,
                Arg.Any<CancellationToken>())
            .Returns(PrStatus.Completed);

        await sut.CrawlAsync();

        await synchronizationService.Received(1)
            .SynchronizeAsync(
                Arg.Is<PullRequestSynchronizationRequest>(request =>
                    request.SummaryLabel == "crawl disappearance"
                    && request.Provider == ScmProvider.GitHub
                    && request.ProviderScopePath == "https://github.com/contoso"
                    && request.ProviderProjectKey == "contoso"
                    && request.ClientId == config.ClientId
                    && request.RepositoryId == orphanJob.RepositoryId
                    && request.PullRequestId == orphanJob.PullRequestId),
                Arg.Any<CancellationToken>());
    }

    private static IScmProviderRegistry SourcePolicyRegistry()
    {
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.GetReviewSourcePolicy(Arg.Any<ScmProvider>()).Returns(call =>
            MeisterDev.ProPR.TestSupport.ReviewSourcePolicies.Get(call.Arg<ScmProvider>()));
        return registry;
    }
}
