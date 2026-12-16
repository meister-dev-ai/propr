// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using Azure.Core;
using MeisterDev.Ai.Providers.Egress;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Crawling.Webhooks.Runtime;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Identity;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Webhooks;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using Microsoft.Extensions.Logging;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Discovery;


namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;

internal static class AzureDevOpsProviderServiceCollectionExtensions
{
    internal static IServiceCollection AddAzureDevOpsLocalPolicies(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ScmBrowserOriginDeclaration, AdoBrowserOriginDeclaration>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReviewSourcePolicy, AdoReviewSourcePolicy>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IWebhookIngressPolicy,
                MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Webhooks.AdoWebhookIngressPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IScmConnectionConfigurationPolicy, AdoConnectionConfigurationPolicy>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IScmIdentityPolicy, AdoIdentityPolicy>());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ICodeReviewPreparationPolicy,
                MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing.AdoReviewPreparationPolicy>());
        return services;
    }

    public static IServiceCollection AddAzureDevOpsProviderAdapters(this IServiceCollection services)
    {
        services.AddPostedCommentComposer();
        services.AddAzureDevOpsLocalPolicies();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryDiscoveryProvider, AdoRepositoryDiscoveryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewerIdentityService, AdoReviewerIdentityService>());
        services.TryAddKeyedScoped<IReviewerIdentityService, AdoReviewerIdentityService>(MeisterDev.ProPR.Domain.Enums.ScmProvider.AzureDevOps);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICodeReviewQueryService, AdoCodeReviewQueryService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ILatestRevisionReader, AdoLatestRevisionReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICodeReviewPublicationService, AdoCodeReviewPublicationService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewDiscoveryProvider, AdoReviewDiscoveryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewOverviewProvider, AdoReviewOverviewProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWebhookIngressService, AdoWebhookIngressService>());

        return services;
    }

    public static IServiceCollection AddAzureDevOpsInfrastructureServices(
        this IServiceCollection services,
        IConfiguration configuration,
        TokenCredential? credential = null)
    {
        services.AddPostedCommentComposer();

        if (configuration.GetValue<bool>("ADO_STUB_PR"))
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderPullRequestFetcher, StubPullRequestFetcher>());
            services.TryAddScoped<IPullRequestFetcher, ProviderPullRequestFetcher>();
            services.TryAddScoped<IAdoCommentPoster, NoOpAdoCommentPoster>();
            services.TryAddScoped<IAssignedReviewDiscoveryService, StubAssignedPrFetcher>();
            services.TryAddScoped<IPrStatusFetcher, StubPrStatusFetcher>();
            services.TryAddScoped<IIdentityResolver, StubIdentityResolver>();
            services.TryAddScoped<StubAdoReviewerManager>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IActivePullRequestDiscoveryProvider, StubActivePrFetcher>());
            services.TryAddScoped<IActivePrFetcher, ProviderActivePrFetcher>();
            services.TryAddScoped<StubAdoThreadReplier>();
            services.TryAddScoped<StubAdoThreadClient>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewAssignmentService, StubAdoReviewerManager>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewThreadReplyPublisher, StubAdoThreadReplier>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewThreadStatusWriter, StubAdoThreadClient>());

            return services;
        }

        ArgumentNullException.ThrowIfNull(credential);

        // Replaced instead of kept: a factory registered before this one was built without the installation's
        // egress posture and would apply the strictest default to every Azure DevOps address, including the
        // private one an operator opted in to reach.
        services.RemoveAll<VssConnectionFactory>();
        services.AddSingleton(sp => new VssConnectionFactory(credential, sp.GetRequiredService<EgressUrlPolicy>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderPullRequestFetcher, AdoPrFetcher>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ILinkedItemProvider, AdoLinkedItemProvider>());
        services.TryAddScoped<IPullRequestFetcher, ProviderPullRequestFetcher>();
        services.TryAddScoped<IAdoCommentPoster, AdoCommentPoster>();
        services.TryAddScoped<IAssignedReviewDiscoveryService, AdoAssignedPrFetcher>();
        services.TryAddScoped<IPrStatusFetcher, AdoPrStatusFetcher>();
        services.TryAddScoped<IIdentityResolver>(sp =>
            new AdoIdentityResolver(
                sp.GetRequiredService<VssConnectionFactory>(),
                sp.GetRequiredService<IClientScmConnectionRepository>()));
        services.TryAddScoped<AdoReviewerManager>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewAssignmentService, AdoReviewerManager>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IActivePullRequestDiscoveryProvider, AdoActivePrFetcher>());
        services.TryAddScoped<IActivePrFetcher, ProviderActivePrFetcher>();
        services.TryAddScoped<AdoThreadReplier>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewThreadReplyPublisher, AdoThreadReplier>());
        services.TryAddScoped<AdoThreadClient>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReviewThreadStatusWriter, AdoThreadClient>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderReviewerThreadStatusFetcher, AdoReviewerThreadStatusFetcher>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPersonalScmTokenProbe, AdoPersonalTokenProbe>());

        // The pull request index and the PR view read Azure DevOps through the connection factory, which the stub mode
        // does not register. Without these providers the index reports Azure DevOps repositories as not listable, and
        // the PR view reads no Azure DevOps pull request live.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestIndexProvider, AdoPullRequestIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestClassificationProvider, AdoPullRequestClassificationProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestViewReader, AdoPullRequestViewReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestReadinessReader, AdoPullRequestViewReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestCommentWriter, AdoPullRequestCommentWriter>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPullRequestActionWriter, AdoPullRequestActionWriter>());

        return services;
    }

    public static IServiceCollection AddAzureDevOpsOperationalServices(this IServiceCollection services, IConfiguration configuration)
    {
        var credential = configuration.GetValue<bool>("ADO_STUB_PR") ? null : AdoCredentialResolver.Resolve(configuration);
        return services.AddAzureDevOpsInfrastructureServices(configuration, credential);
    }

    public static IServiceCollection AddAzureDevOpsCrawlingServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddScoped<IWebhookReviewActivationService>(sp => new WebhookReviewActivationService(
            sp.GetRequiredService<IPullRequestIterationResolver>(),
            sp.GetRequiredService<SubmitReviewJobHandler>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(
                "MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Services.WebhookReviewActivationService")));
        services.AddScoped<IWebhookReviewLifecycleSyncService>(sp => new WebhookReviewLifecycleSyncService(
            sp.GetRequiredService<IJobRepository>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(
                "MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Services.WebhookReviewLifecycleSyncService")));
        if (configuration.HasDatabaseConnectionString())
        {
            services.TryAddScoped<IClientAdoOrganizationScopeRepository, ClientAdoOrganizationScopeRepository>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderAdminDiscoveryService, AdoDiscoveryService>());
        }

        services.TryAddScoped<IAdoWebhookBasicAuthVerifier, AdoWebhookBasicAuthVerifier>();
        services.TryAddScoped<IAdoWebhookPayloadParser, AdoWebhookPayloadParser>();

        if (configuration.GetValue<bool>("ADO_STUB_PR"))
        {
            services.TryAddScoped<IPullRequestIterationResolver, StubPullRequestIterationResolver>();
        }
        else
        {
            services.TryAddScoped<IPullRequestIterationResolver, AdoPullRequestIterationResolver>();
        }

        return services;
    }

    public static IServiceCollection AddAzureDevOpsReviewingServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("ADO_STUB_PR"))
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderReviewContextToolsFactory, StubReviewContextToolsFactory>());
            services.TryAddScoped<IReviewContextToolsFactory, ProviderReviewContextToolsFactory>();

            return services;
        }

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderReviewContextToolsFactory, AdoReviewContextToolsFactory>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderReviewWorkspaceRemoteResolver, AdoReviewWorkspaceRemoteResolver>());
        services.TryAddScoped<IReviewContextToolsFactory, ProviderReviewContextToolsFactory>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderRepositoryInstructionFetcher, AdoRepositoryInstructionFetcher>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderRepositoryExclusionFetcher, AdoRepositoryExclusionFetcher>());

        return services;
    }
}
