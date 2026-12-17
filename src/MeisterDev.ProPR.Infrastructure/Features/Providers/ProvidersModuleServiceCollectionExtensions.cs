// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers;

/// <summary>Registers the Azure DevOps, GitHub, GitLab and Forgejo providers.</summary>
public static class ProvidersModuleServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the rules and the adapters of the four providers and the services that select an adapter by provider.
    /// </summary>
    /// <remarks>
    ///     A host that composes the Clients, Crawling, Reviewing, Licensing, CodeInsights or remote ProCursor module calls
    ///     this method as well. Those modules register no provider service of their own, so a host that omits this call gets
    ///     a missing-service error when it resolves one of their services that needs a provider.
    /// </remarks>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configuration">The host configuration. The provider registry needs a database connection.</param>
    /// <param name="includeAdapters">
    ///     False for a host without stored connections of clients, such as the review of recorded fixtures. Such a host gets
    ///     the provider rules and no adapter for discovery, publication or webhooks, and it registers its own provider registry.
    /// </param>
    public static IServiceCollection AddProvidersModule(
        this IServiceCollection services,
        IConfiguration configuration,
        bool includeAdapters = true)
    {
        services.AddScmProviderLocalDeclarations();
        if (includeAdapters)
        {
            services.AddAzureDevOpsProviderAdapters();
            services.AddGitHubProviderAdapters();
            services.AddGitLabProviderAdapters();
            services.AddForgejoProviderAdapters();
            services.AddAzureDevOpsCrawlingServices(configuration);
            services.AddScoped<ICodeInsightProviderFeedbackReader, CodeInsightProviderFeedbackReader>();

            // The adapters read their connections from the database, so a host without one gets no registry.
            if (configuration.HasDatabaseConnectionString())
            {
                services.TryAddScoped<IScmProviderRegistry, ScmProviderRegistry>();
                if (!configuration.GetValue<bool>("ADO_STUB_PR"))
                {
                    services.AddScoped<IPullRequestThreadSnapshotReader, PullRequestThreadSnapshotReader>();
                }
            }
        }

        // The services below choose an adapter by the provider of a connection. A host that reviews fixtures registers its
        // own implementations after them.
        services.AddAzureDevOpsReviewingServices(configuration);
        services.TryAddScoped<IRepositoryInstructionFetcher, ProviderRepositoryInstructionFetcher>();
        services.TryAddScoped<IRepositoryExclusionFetcher, ProviderRepositoryExclusionFetcher>();
        services.TryAddScoped<IReviewerThreadStatusFetcher, ProviderReviewerThreadStatusFetcher>();

        return services;
    }
}
