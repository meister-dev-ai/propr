// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Crawling.Configuration;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Persistence;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Services;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Commands.HandleProviderWebhookDelivery;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Configuration;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Configuration.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Webhooks.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Webhooks.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Crawling;

/// <summary>
///     Extension methods for registering the Crawling module.
/// </summary>
public static class CrawlingModuleServiceCollectionExtensions
{
    /// <summary>
    ///     Registers crawling configuration and execution services.
    /// </summary>
    public static IServiceCollection AddCrawlingModule(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment? environment = null)
    {
        services.AddOptions<DiscussionSynchronizationOptions>().Configure(options =>
        {
            options.ReconciliationIntervalSeconds = configuration.GetValue("DISCUSSION_RECONCILIATION_INTERVAL_SECONDS", 300);
            options.GlobalConcurrency = configuration.GetValue("CRAWL_GLOBAL_CONCURRENCY", 8);
            options.ProviderHostConcurrency = configuration.GetValue("CRAWL_PROVIDER_HOST_CONCURRENCY", 4);
            options.ClientProviderHostConcurrency = configuration.GetValue("CRAWL_CLIENT_PROVIDER_HOST_CONCURRENCY", 1);
            options.OperationTimeoutSeconds = configuration.GetValue("CRAWL_OPERATION_TIMEOUT_SECONDS", 90);
        });
        services.TryAddSingleton<ICrawlWorkScheduler, FairCrawlWorkScheduler>();
        services.AddScmProviderLocalDeclarations();
        services.AddAzureDevOpsProviderAdapters();
        services.AddGitHubProviderAdapters();
        services.AddGitLabProviderAdapters();
        services.AddForgejoProviderAdapters();

        if (configuration.HasDatabaseConnectionString())
        {
            services.TryAddScoped<IScmProviderRegistry, ScmProviderRegistry>();
            services.AddScoped<ICrawlConfigurationRepository, CrawlConfigurationRepository>();
            if (!configuration.GetValue<bool>("ADO_STUB_PR"))
            {
                services.AddScoped<IPullRequestThreadSnapshotReader, PullRequestThreadSnapshotReader>();
                services.AddScoped<IDiscussionSynchronizationStore, DiscussionSynchronizationStore>();
                services.AddScoped<MeisterDev.ProPR.Application.AI.IAiConfigurationVersionReader, DiscussionAiConfigurationVersionReader>();
                services.AddScoped<IDiscussionSynchronizationService, DiscussionSynchronizationService>();
                services.AddScoped<ICrawlTargetRunner, ScopedCrawlTargetRunner>();
            }

            services.AddScoped<IClientPullRequestOverviewStore, ClientPullRequestOverviewStore>();
            services.AddScoped<ClientPullRequestOverviewService>();
            services.AddScoped<IClientPullRequestOverviewService>(sp => sp.GetRequiredService<ClientPullRequestOverviewService>());
            services.AddScoped<IWebhookConfigurationRepository, EfWebhookConfigurationRepository>();
            services.AddScoped<IWebhookDeliveryLogRepository, EfWebhookDeliveryLogRepository>();

            // Where a verified delivery waits between being accepted and becoming a review. Registered
            // beside the delivery log because they are the two halves of the same story: one records what
            // was decided, the other holds the work that decision created.
            services.AddScoped<IWebhookDeliveryQueue, WebhookDeliveryQueue>();
            services.AddScoped<IReviewPrScanRepository, EfReviewPrScanRepository>();

            // Callers that own only the last-seen thread status resolve the narrow port, which cannot
            // express a watermark or reply-count write.
            services.AddScoped<IReviewPrScanThreadStatusStore>(sp => sp.GetRequiredService<IReviewPrScanRepository>());

            // The file pass reaches the review watermark and nothing else; the thread pass reaches the thread
            // watermark and the per-thread counters and nothing else. Neither port can express the other's write.
            services.AddScoped<IReviewPrScanWatermarkStore>(sp => sp.GetRequiredService<IReviewPrScanRepository>());
            services.AddScoped<IReviewPrScanThreadPassStore>(sp => sp.GetRequiredService<IReviewPrScanRepository>());

            // The guard that declines an increment records which revision it declined, and reaches nothing else.
            services.AddScoped<IReviewPrScanPendingReviewWriter>(sp => sp.GetRequiredService<IReviewPrScanRepository>());

            // Read surfaces report the scan record without being able to write any part of it.
            services.AddScoped<IReviewPrScanReader>(sp => sp.GetRequiredService<IReviewPrScanRepository>());
        }

        services.AddAzureDevOpsCrawlingServices(configuration);
        if (configuration.HasDatabaseConnectionString())
        {
            services.AddScoped<IScheduledReviewAuthorityService, ScheduledReviewAuthorityService>();
            services.AddScoped<IReviewTargetAutomationService, ReviewTargetAutomationService>();
            if (!configuration.GetValue<bool>("ADO_STUB_PR"))
            {
                services.RemoveAll<IAssignedReviewDiscoveryService>();
                services.AddScoped<IAssignedReviewDiscoveryService, ScheduledReviewDiscoveryService>();
            }
        }

        services.AddScoped<IPullRequestSynchronizationService, PullRequestSynchronizationService>();
        services.AddScoped<IReviewConfigurationSelectionService,
            ReviewConfigurationSelectionService>();

        // The close observation both seal paths share. It lives here, not in the code-insight module, because
        // deciding whether a comment is ProPR's own needs the posted-comment provenance and the
        // thread-ownership resolver. Registered unconditionally: it observes nothing when the code-insight
        // harvester is absent, and the sweep and the lifecycle pass both take it as optional.
        services.AddScoped<ICodeInsightCloseObserver, PullRequestCloseObserver>();
        services.AddScoped<ICodeInsightHistoricalObserver, PullRequestCloseObserver>();
        services.AddScoped<ICodeInsightProviderFeedbackReader, CodeInsightProviderFeedbackReader>();
        services.AddScoped<HandleProviderWebhookDeliveryHandler>();

        services.AddScoped<IWebhookSecretGenerator, WebhookSecretGenerator>();
        services.AddScoped<PrCrawlService>(sp => new PrCrawlService(
            sp.GetRequiredService<ICrawlConfigurationRepository>(),
            sp.GetRequiredService<IAssignedReviewDiscoveryService>(),
            sp.GetRequiredService<IJobRepository>(),
            sp.GetRequiredService<IPrStatusFetcher>(),
            sp.GetRequiredService<ILogger<PrCrawlService>>(),
            sp.GetRequiredService<IPullRequestSynchronizationService>(),
            sp.GetService<IProviderActivationService>(),
            sp.GetService<IClientRegistry>(),
            sp.GetService<IScmProviderRegistry>(),
            configuration.GetValue<bool>("ADO_STUB_PR")
                ? null
                : sp.GetService<IScheduledReviewAuthorityService>(),
            sp.GetService<ICrawlTargetRunner>(), sp.GetService<ICrawlWorkScheduler>(),
            sp.GetService<Microsoft.Extensions.Options.IOptions<DiscussionSynchronizationOptions>>()));
        services.AddScoped<IPrCrawlService>(sp => sp.GetRequiredService<PrCrawlService>());

        return services;
    }
}
