// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using MeisterDev.ProPR.Infrastructure.Features.Providers;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Azure.Core;
using MeisterDev.Ai.Providers.Declaration;
using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Api.Features.ProCursor;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.UsageStatistics.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Chat;
using MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Clients;
using MeisterDev.ProPR.Infrastructure.Features.Crawling;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.Licensing;
using MeisterDev.ProPR.Infrastructure.Features.Licensing.Services;
using MeisterDev.ProPR.Infrastructure.Features.Mentions;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using MeisterDev.ProPR.Infrastructure.Features.PromptCustomization;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.CommentRelevance;
using MeisterDev.ProPR.Infrastructure.Features.UsageReporting;
using MeisterDev.ProPR.Infrastructure.Features.UsageStatistics;
using MeisterDev.ProPR.ProCursor.Infrastructure.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Startup;

public sealed class ModuleRegistrationTests
{
    [Fact]
    public void ClientsModule_ResolvesConnectionConfigurationCoordinator()
    {
        var services = new ServiceCollection();
        var registry = Substitute.For<IScmProviderRegistry>();
        var policy = Substitute.For<IScmConnectionConfigurationPolicy>();
        var configuration = new MeisterDev.ProPR.Application.Features.Clients.Models.ScmAuthenticationConfiguration(
            ScmProvider.GitHub, "https://github.com", ScmAuthenticationKind.PersonalAccessToken, null, null, null);
        policy.Validate(configuration).Returns(new[] { ("HostBaseUrl", "native validation") });
        registry.GetConnectionConfigurationPolicy(configuration.ProviderFamily).Returns(policy);
        services.AddSingleton(registry);
        services.AddSingleton(Substitute.For<IClientScmScopeRepository>());
        services.AddProvidersModule(CreateConfiguration(false));
        services.AddClientsModule(CreateConfiguration(false));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var coordinator = scope.ServiceProvider.GetRequiredService<IProviderConnectionConfigurationService>();

        Assert.Equal(new[] { ("HostBaseUrl", "native validation") }, coordinator.Validate(configuration));
        policy.Received(1).Validate(configuration);
    }

    [Fact]
    public void InfrastructureSupport_RegistersOnlySharedSupportServices()
    {
        var services = new ServiceCollection();

        services.AddInfrastructureSupport(CreateConfiguration(false));

        Assert.DoesNotContain(
            services,
            descriptor => string.Equals(descriptor.ServiceType.Name, "IAdoTokenValidator", StringComparison.Ordinal));
        Assert.NotNull(FindService<IAiRuntimeFactory>(services));
        Assert.Null(FindService<IJobRepository>(services));
        Assert.Null(FindService<ICrawlConfigurationRepository>(services));
        Assert.Null(FindService<IWebhookConfigurationRepository>(services));
        Assert.Null(FindService<IWebhookDeliveryLogRepository>(services));
        Assert.Null(FindService<IClientRegistry>(services));
        Assert.Null(FindService<IUserRepository>(services));
        Assert.Null(FindService<IMentionScanRepository>(services));
        Assert.Null(FindService<IPromptOverrideRepository>(services));
        Assert.Null(FindService<IClientTokenUsageRepository>(services));
        Assert.Null(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.Null(FindService<IWebhookSecretGenerator>(services));
    }

    [Fact]
    public void ComposedModules_RegisterFeatureOwnedServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_DB_CONNECTION_STRING"] = "Host=localhost;Database=procursor;Username=test;Password=test",
            });

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);
        services.AddCrawlingModule(configuration);
        services.AddClientsModule(configuration);
        services.AddIdentityAndAccessModule(configuration);
        services.AddMentionsModule(configuration);
        services.AddPromptCustomizationModule(configuration);
        services.AddUsageReportingModule(configuration);
        services.AddProCursorModule(configuration);

        Assert.NotNull(FindService<IJobRepository>(services));
        Assert.NotNull(FindService<ICrawlConfigurationRepository>(services));
        Assert.NotNull(FindService<IWebhookConfigurationRepository>(services));
        Assert.NotNull(FindService<IWebhookDeliveryLogRepository>(services));
        Assert.NotNull(FindService<IWebhookSecretGenerator>(services));
        Assert.NotNull(FindService<IClientRegistry>(services));
        Assert.NotNull(FindService<IUserRepository>(services));
        Assert.NotNull(FindService<IMentionScanRepository>(services));
        Assert.NotNull(FindService<IPromptOverrideRepository>(services));
        Assert.NotNull(FindService<IClientTokenUsageRepository>(services));
        Assert.NotNull(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.NotNull(FindService<ProCursorOperationalDbContext>(services));
        Assert.NotNull(FindService<IMentionAnswerService>(services));
        Assert.NotNull(FindService<IMentionReplyProvenanceReconciler>(services));
        Assert.NotNull(FindService<IPrCrawlService>(services));
        Assert.NotNull(FindService<IFileByFileReviewOrchestrator>(services));
        Assert.NotNull(FindService<IScmProviderRegistry>(services));
        Assert.NotNull(FindService<IRepositoryDiscoveryProvider>(services));
        Assert.NotNull(FindService<ICodeReviewQueryService>(services));
        Assert.NotNull(FindService<ICodeReviewPublicationService>(services));
        Assert.NotNull(FindService<IReviewDiscoveryProvider>(services));
        Assert.NotNull(FindService<IReviewerIdentityService>(services));
        Assert.NotNull(FindService<IWebhookIngressService>(services));
    }

    [Fact]
    public void ReviewingModule_WithoutDatabaseConnectionString_RegistersOfflineHarnessExecutionServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(false);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);

        Assert.NotNull(FindService<IJobRepository>(services));
        Assert.NotNull(FindService<IProtocolRecorder>(services));
        Assert.NotNull(FindService<IReviewWorkflowRunner>(services));
        Assert.NotNull(FindService<IEvaluationArtifactWriter>(services));
    }

    [Fact]
    public void ReviewingModule_RegistersReviewingOwnedStrategyPorts()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);

        Assert.NotNull(FindService<IFileByFileReviewOrchestrator>(services));
        Assert.NotNull(FindService<IPrWideAgenticReviewOrchestrator>(services));
    }

    [Fact]
    public void ReviewingModule_WithDatabaseConnectionString_DoesNotRegisterOfflineWorkflowRunner()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);

        Assert.Null(FindService<IReviewWorkflowRunner>(services));
    }

    [Fact]
    public void ComposedModules_RegisterAzureDevOpsAsCompleteProviderInRegistry()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddDataProtection();
        services.AddSingleton(new VssConnectionFactory(Substitute.For<TokenCredential>()));
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);
        services.AddCrawlingModule(configuration);
        services.AddClientsModule(configuration);
        services.AddIdentityAndAccessModule(configuration);
        services.AddMentionsModule(configuration);
        services.AddPromptCustomizationModule(configuration);
        services.AddUsageReportingModule(configuration);
        services.AddProCursorModule(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IScmProviderRegistry>();

        Assert.True(registry.IsRegistered(ScmProvider.AzureDevOps));
    }

    [Fact]
    public void PullRequestIndex_InTheStubMode_ResolvesTheRefresherWithoutTheAzureDevOpsIndexProvider()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddDataProtection();
        services.AddLogging();
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);
        services.AddCrawlingModule(configuration);
        services.AddClientsModule(configuration);
        services.AddIdentityAndAccessModule(configuration);
        services.AddPullRequestIndexModule(configuration);

        // The registry itself reads Azure DevOps through the connection factory, which the stub mode does not register.
        services.AddScoped(_ => Substitute.For<IScmProviderRegistry>());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PullRequestIndexRefresher>());
        var providers = scope.ServiceProvider.GetServices<IPullRequestIndexProvider>().Select(candidate => candidate.Provider).ToList();
        Assert.DoesNotContain(ScmProvider.AzureDevOps, providers);
        Assert.Contains(ScmProvider.GitHub, providers);
    }

    [Fact]
    public void ComposedModules_TestingEnvironment_WithDatabaseConnectionString_StillRegistersDbServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_DB_CONNECTION_STRING"] = "Host=localhost;Database=procursor;Username=test;Password=test",
            });
        var environment = new TestHostEnvironment("Testing");

        services.AddInfrastructureSupport(configuration, environment);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration, environment);
        services.AddCrawlingModule(configuration, environment);
        services.AddClientsModule(configuration, environment);
        services.AddIdentityAndAccessModule(configuration, environment);
        services.AddMentionsModule(configuration, environment);
        services.AddPromptCustomizationModule(configuration, environment);
        services.AddUsageReportingModule(configuration, environment);
        services.AddProCursorModule(configuration, environment);

        Assert.NotNull(FindService<IJobRepository>(services));
        Assert.NotNull(FindService<ICrawlConfigurationRepository>(services));
        Assert.NotNull(FindService<IWebhookConfigurationRepository>(services));
        Assert.NotNull(FindService<IWebhookDeliveryLogRepository>(services));
        Assert.NotNull(FindService<IWebhookSecretGenerator>(services));
        Assert.NotNull(FindService<IClientRegistry>(services));
        Assert.NotNull(FindService<IUserRepository>(services));
        Assert.NotNull(FindService<IMentionScanRepository>(services));
        Assert.NotNull(FindService<IPromptOverrideRepository>(services));
        Assert.NotNull(FindService<IClientTokenUsageRepository>(services));
        Assert.NotNull(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.NotNull(FindService<ProCursorOperationalDbContext>(services));
        Assert.NotNull(FindService<IProCursorKnowledgeSourceRepository>(services));
        Assert.NotNull(FindService<IMentionAnswerService>(services));
        Assert.NotNull(FindService<IPrCrawlService>(services));
        Assert.NotNull(FindService<IFileByFileReviewOrchestrator>(services));
        Assert.NotNull(FindService<IProCursorGateway>(services));
        Assert.NotNull(FindService<IScmProviderRegistry>(services));
        Assert.NotNull(FindService<IRepositoryDiscoveryProvider>(services));
        Assert.NotNull(FindService<ICodeReviewQueryService>(services));
        Assert.NotNull(FindService<ICodeReviewPublicationService>(services));
        Assert.NotNull(FindService<IReviewDiscoveryProvider>(services));
        Assert.NotNull(FindService<IReviewerIdentityService>(services));
        Assert.NotNull(FindService<IWebhookIngressService>(services));
    }

    [Fact]
    public void ComposedModules_GiveTheMentionPathEverythingItsMeteringAndCapsNeed()
    {
        // These arrive through optional constructor parameters, so a missing registration is filled with null
        // and the mention path silently goes back to spending money nothing meters and no cap observes. The
        // failure has no symptom at startup, which is why it is asserted here.
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddDataProtection();
        services.AddSingleton(new VssConnectionFactory(Substitute.For<TokenCredential>()));
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);
        services.AddCrawlingModule(configuration);
        services.AddClientsModule(configuration);
        services.AddIdentityAndAccessModule(configuration);
        services.AddMentionsModule(configuration);
        services.AddPromptCustomizationModule(configuration);
        services.AddUsageReportingModule(configuration);
        services.AddProCursorModule(configuration);

        Assert.NotNull(FindService<IMentionReplyService>(services));
        Assert.NotNull(FindService<IProtocolRecorder>(services));
        Assert.NotNull(FindService<IPullRequestIterationResolver>(services));
        Assert.NotNull(FindService<IBudgetCapsProvider>(services));
        Assert.NotNull(FindService<IReviewSpendAccumulator>(services));
        Assert.NotNull(FindService<IBudgetScopeAccessor>(services));
        Assert.NotNull(FindService<IBudgetEventPublisher>(services));
    }

    [Fact]
    public void ReviewingModule_WithoutSelectedCommentRelevanceFilter_RegistersBaselineSelection()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);

        using var provider = services.BuildServiceProvider();
        var selection = provider.GetRequiredService<CommentRelevanceFilterSelection>();
        var registry = provider.GetRequiredService<CommentRelevanceFilterRegistry>();
        var evaluator = provider.GetRequiredService<ICommentRelevanceAmbiguityEvaluator>();

        Assert.False(selection.HasSelection);
        Assert.Null(selection.SelectedImplementationId);
        Assert.False(registry.HasSelection);
        Assert.Equal("AiCommentRelevanceAmbiguityEvaluator", evaluator.GetType().Name);
    }

    [Theory]
    [InlineData("pass-through-v1")]
    [InlineData("heuristic-v1")]
    public void ReviewingModule_WithSelectedCommentRelevanceFilter_ResolvesNamedImplementation(string selectedFilterId)
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration, selectedCommentRelevanceFilterId: selectedFilterId);

        using var provider = services.BuildServiceProvider();
        var selection = provider.GetRequiredService<CommentRelevanceFilterSelection>();
        var registry = provider.GetRequiredService<CommentRelevanceFilterRegistry>();

        Assert.True(selection.HasSelection);
        Assert.Equal(selectedFilterId, selection.SelectedImplementationId);
        Assert.True(registry.TryResolveSelected(out var filter));
        Assert.NotNull(filter);
        Assert.Equal(selectedFilterId, filter!.ImplementationId);
    }

    [Fact]
    public void Program_SelectedCommentRelevanceFilter_UsesHybridByDefault()
    {
        var selectedFilterId = InvokeSelectedCommentRelevanceFilterId();

        Assert.Equal("hybrid-v1", selectedFilterId);
    }

    [Fact]
    public void Program_WithoutRemoteProCursorConfiguration_DefaultsToDisabledMode()
    {
        var mode = InvokeEffectiveProCursorMode(CreateConfiguration(false));

        Assert.Equal("disabled", mode);
    }

    [Fact]
    public void Program_WithRemoteProCursorConfiguration_UsesManagedRemoteMode()
    {
        var mode = InvokeEffectiveProCursorMode(
            CreateConfiguration(
                false,
                new Dictionary<string, string?>
                {
                    ["PROCURSOR_REMOTE_MODE"] = "proprManagedRemote",
                    ["PROCURSOR_SERVICE_BASE_URL"] = "http://procursor.internal:8080",
                    ["PROCURSOR_SHARED_KEY"] = "shared-test-key",
                }));

        Assert.Equal("proprManagedRemote", mode);
    }

    [Fact]
    public void UsageReportingModule_WithoutExplicitOperationalConnection_DoesNotRegisterProCursorOperationalServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddUsageReportingModule(configuration);

        Assert.Null(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.Null(FindService<ProCursorOperationalDbContext>(services));
    }

    [Fact]
    public void UsageReportingModule_WithExplicitOperationalConnection_RegistersProCursorOperationalServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_DB_CONNECTION_STRING"] = "Host=localhost;Database=procursor;Username=test;Password=test",
            });

        services.AddUsageReportingModule(configuration);

        Assert.NotNull(FindService<IClientTokenUsageRepository>(services));
        Assert.Null(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.Null(FindService<ProCursorOperationalDbContext>(services));
    }

    [Fact]
    public void ProCursorModule_WithExplicitOperationalConnection_RegistersProCursorOperationalServices()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_DB_CONNECTION_STRING"] = "Host=localhost;Database=procursor;Username=test;Password=test",
            });

        services.AddOptions();
        services.AddLogging();
        services.AddProCursorModule(configuration);

        Assert.NotNull(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.NotNull(FindService<ProCursorOperationalDbContext>(services));
    }

    [Fact]
    public void UsageReportingModule_InManagedRemoteMode_RegistersRemoteClientsWithoutOperationalDb()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_REMOTE_MODE"] = "proprManagedRemote",
                ["PROCURSOR_SERVICE_BASE_URL"] = "http://procursor.internal:8080",
                ["PROCURSOR_SHARED_KEY"] = "shared-test-key",
            });

        services.AddOptions();
        services.AddLogging();
        services.AddProCursorRemoteMode(configuration);
        services.AddUsageReportingModule(configuration);

        Assert.NotNull(FindService<IProCursorTokenUsageReadRepository>(services));
        Assert.NotNull(FindService<IProCursorTokenUsageRebuildService>(services));
        Assert.Null(FindService<IProCursorTokenUsageRecorder>(services));
        Assert.Null(FindService<ProCursorOperationalDbContext>(services));
        Assert.Null(services.FirstOrDefault(descriptor => descriptor.ImplementationType == typeof(ProCursorTokenUsageReadRepository)));
        Assert.Null(services.FirstOrDefault(descriptor => descriptor.ImplementationType == typeof(ProCursorTokenUsageRebuildService)));
    }

    [Fact]
    public void AddProCursorRemoteMode_InManagedRemoteMode_RegistersManagedRemoteGatewayWithoutOperationalRepositories()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            true,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_REMOTE_MODE"] = "proprManagedRemote",
                ["PROCURSOR_SERVICE_BASE_URL"] = "http://procursor.internal:8080",
                ["PROCURSOR_SHARED_KEY"] = "shared-test-key",
            });

        services.AddOptions();
        services.AddLogging();
        services.AddDataProtection();
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration, includeAdapters: false);
        services.AddProCursorRemoteMode(configuration);
        services.AddSingleton(Substitute.For<IAiConnectionRepository>());
        services.AddSingleton(Substitute.For<ITenantProviderPolicyProvider>());
        services.AddSingleton(Substitute.For<IProCursorKnowledgeSourceRepository>());
        services.AddScoped<ManagedRemoteProCursorGateway>();
        services.AddScoped<IProCursorGateway>(sp => sp.GetRequiredService<ManagedRemoteProCursorGateway>());

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });
        using var scope = provider.CreateScope();

        var gateway = scope.ServiceProvider.GetRequiredService<IProCursorGateway>();

        Assert.IsType<ManagedRemoteProCursorGateway>(gateway);
        Assert.Null(FindService<IProCursorIndexJobRepository>(services));
        Assert.Null(FindService<IProCursorIndexSnapshotRepository>(services));
    }

    [Fact]
    public void Program_WithDisabledProCursorConfiguration_UsesDisabledGatewayMode()
    {
        var mode = InvokeEffectiveProCursorMode(
            CreateConfiguration(
                false,
                new Dictionary<string, string?>
                {
                    ["PROCURSOR_REMOTE_MODE"] = "disabled",
                }));

        Assert.Equal("disabled", mode);
    }

    [Fact]
    public void AddProCursorRemoteMode_RegistersDisabledGatewayAndRemoteHealthDependencies()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            false,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_REMOTE_MODE"] = "disabled",
            });

        services.AddOptions();
        services.AddLogging();
        services.AddHealthChecks();
        services.AddProCursorRemoteMode(configuration);

        Assert.NotNull(FindService<DisabledProCursorGateway>(services));
        Assert.NotNull(FindService<HttpProCursorGateway>(services));
    }

    [Fact]
    public void AddProCursorRemoteMode_InDisabledMode_DoesNotResolveManagedRemoteGateway()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(
            false,
            new Dictionary<string, string?>
            {
                ["PROCURSOR_REMOTE_MODE"] = "disabled",
            });

        services.AddOptions();
        services.AddLogging();
        services.AddHealthChecks();
        services.AddDataProtection();
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration, includeAdapters: false);
        services.AddProCursorRemoteMode(configuration);
        services.AddSingleton(Substitute.For<IAiConnectionRepository>());
        services.AddSingleton(Substitute.For<ITenantProviderPolicyProvider>());
        services.AddSingleton(Substitute.For<IProCursorKnowledgeSourceRepository>());
        services.AddScoped<ManagedRemoteProCursorGateway>();
        services.AddScoped<IProCursorGateway>(sp => sp.GetRequiredService<DisabledProCursorGateway>());

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });
        using var scope = provider.CreateScope();

        var gateway = scope.ServiceProvider.GetRequiredService<IProCursorGateway>();

        Assert.IsType<DisabledProCursorGateway>(gateway);
    }

    // The license state provider and the licensing clock are singletons over scoped stores, which they have to
    // reach through a scope of their own. Taking a store as a constructor dependency instead would capture one
    // request's database context for the life of the process, so the composition is built with scope validation
    // on.
    [Fact]
    public void LicensingModule_ResolvesTheLicenseStateProviderWithoutCapturingAScope()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddSingleton(configuration);
        services.AddOptions();
        services.AddLogging();
        services.AddDataProtection();
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration, includeAdapters: false);
        services.AddLicensingModule(configuration);

        // Shared support registers services whose own dependencies come from the modules this test leaves out,
        // and build-time validation covers every descriptor in the collection, so those are substituted.
        services.AddSingleton(Substitute.For<IAiConnectionRepository>());
        services.AddSingleton(Substitute.For<ITenantProviderPolicyProvider>());

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });

        var stateProvider = provider.GetRequiredService<ILicenseStateProvider>();

        Assert.IsType<CachedLicenseStateProvider>(stateProvider);
        Assert.IsType<RatchetedLicensingClock>(provider.GetRequiredService<ILicensingClock>());

        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IActivatedLicenseStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILicensingPolicyStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IHighestObservedTimeStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILicenseLimitResolver>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IStockQuotaGate>());

        // The two completion hooks take the recorder as an optional constructor parameter, so a registration
        // that goes missing is filled with null and every month silently counts nobody. Nothing fails at
        // startup, which is why the composition is resolved here. The store and the identity read it depends
        // on are resolved beside it, because the recorder cannot be built without them.
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthorActivityRollupStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IConfiguredReviewerIdentitySource>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthorActivityRecorder>());

        // The administration read takes the allowance evaluation as an optional constructor parameter, so a
        // registration that goes missing is filled with null and an installation above its licensed author
        // number silently reports no overage and writes no record. Nothing fails at startup, which is why the
        // evaluation and the store it writes through are resolved here.
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthorOverageStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthorOverageEvaluator>());
    }

    // The consumption resolver takes its licensing dependencies as optional constructor parameters, so a
    // registration that goes missing is filled with null and a commercial installation quietly sends the
    // community payload shape. Nothing fails at startup, so the composition the host builds is resolved here
    // and every port the resolver reads is asserted to resolve alongside it.
    [Fact]
    public void UsageStatisticsModule_ResolvesTheSnapshotBuilderWithTheLicensingPortsItReads()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddSingleton(configuration);
        services.AddOptions();
        services.AddLogging();
        services.AddDataProtection();
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration, includeAdapters: false);
        services.AddLicensingModule(configuration);
        services.AddUsageStatisticsModule(configuration);

        // Shared support registers services whose own dependencies come from the modules this test leaves out,
        // and build-time validation covers every descriptor in the collection, so those are substituted.
        services.AddSingleton(Substitute.For<IAiConnectionRepository>());
        services.AddSingleton(Substitute.For<ITenantProviderPolicyProvider>());

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<UsageStatisticsSnapshotBuilder>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<UsageStatisticsLicensedConsumptionResolver>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILicenseStateProvider>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILicensingIdentityStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ISystemProfileStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ILicensedResourceCountSource>());
    }

    // The three places that enforce a tenant's provider policy take the policy provider as a required
    // dependency, so a composition that stops registering it cannot construct any of them: every review and
    // every write through them fails immediately, and in an environment where the container validates on build
    // the host does not come up at all. While the parameter was optional the same missing registration produced
    // a host that started, served reviews, and enforced no policy anywhere. Asserted both ways round, because a
    // resolution that failed for some unrelated reason would prove nothing.
    [Fact]
    public void ComposedModules_WithoutTheTenantProviderPolicyProvider_CannotConstructTheEnforcementPoints()
    {
        using (var composed = ComposeHostModules().BuildServiceProvider())
        {
            using var scope = composed.CreateScope();

            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ITenantProviderPolicyProvider>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAiConnectionRepository>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAiConnectionScopeGuard>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAiRuntimeResolver>());
        }

        var withoutThePolicyProvider = ComposeHostModules();
        withoutThePolicyProvider.RemoveAll<ITenantProviderPolicyProvider>();

        using var provider = withoutThePolicyProvider.BuildServiceProvider();
        using var brokenScope = provider.CreateScope();

        foreach (var enforcementPoint in new[]
                 {
                     typeof(IAiConnectionRepository),
                     typeof(IAiConnectionScopeGuard),
                     typeof(IAiRuntimeResolver),
                 })
        {
            var failure = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService(enforcementPoint));

            Assert.Contains(nameof(ITenantProviderPolicyProvider), failure.Message, StringComparison.Ordinal);
        }
    }

    // The runtime resolver takes the chat settings store, the scope guard, the client registry and the licensing service as
    // optional constructor parameters. A composition that misses one of them builds a resolver that answers every chat
    // runtime request with NotSupportedException, and nothing fails at startup. The composition of the host is therefore
    // resolved here with the installation variables set, and a runtime is requested for a chat model. The installation
    // has no license, so the refusal comes from the check of the license, which runs after the check of the dependencies
    // and therefore proves that the resolver received them.
    [Fact]
    public async Task ChatModule_ResolvesTheChatServicesAndTheRuntimeResolutionFromTheHostComposition()
    {
        using var provider = ComposeChatModule().BuildServiceProvider();
        using var scope = provider.CreateScope();

        var options = scope.ServiceProvider.GetRequiredService<IOptions<ChatInstallationOptions>>().Value;
        var availability = scope.ServiceProvider.GetRequiredService<ChatAvailabilityService>();
        var settings = scope.ServiceProvider.GetRequiredService<ChatSettingsService>();
        var conversations = scope.ServiceProvider.GetRequiredService<ChatConversationService>();
        var definitions = scope.ServiceProvider.GetRequiredService<AiDefinitionService>();
        var resolver = scope.ServiceProvider.GetRequiredService<IAiRuntimeResolver>();

        Assert.True(options.AllowedByDefault);
        Assert.Equal(14, options.RetentionDays);
        Assert.Null(await availability.GetAsync(Guid.NewGuid(), Guid.NewGuid()));
        Assert.Null(await settings.GetAsync(Guid.NewGuid()));
        Assert.Equal(ChatRefusalKind.NotFound, (await conversations.AuthorizeAsync(Guid.NewGuid(), Guid.NewGuid())).Refusal?.Kind);
        Assert.IsType<ChatConversationStore>(scope.ServiceProvider.GetRequiredService<IChatConversationStore>());
        Assert.Null(await definitions.FindClientAsync(Guid.NewGuid()));
        var refusal = await Assert.ThrowsAsync<ChatUnlicensedException>(() =>
            resolver.ResolveChatRuntimeForUseAsync(Guid.NewGuid(), Guid.NewGuid(), ClientAiModelUse.Chat));
        Assert.Equal(ChatCodes.ChatUnlicensed, refusal.Code);
    }

    // The store of the review drafts changes the messages of prepared comments through the chat module.
    [Fact]
    public void PullRequestViewModule_ResolvesTheStoreOfTheReviewDraftsWithTheChatModuleOnly()
    {
        using var provider = ComposeChatModule().BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<PullRequestReviewDraftStore>(scope.ServiceProvider.GetRequiredService<IPullRequestReviewDraftStore>());

        var configuration = CreateConfiguration(true);
        var services = ComposeHostModules(configuration);
        services.AddPullRequestViewModule(configuration);
        using var withoutChat = services.BuildServiceProvider();
        using var scopeWithoutChat = withoutChat.CreateScope();

        var failure = Assert.Throws<InvalidOperationException>(() =>
            scopeWithoutChat.ServiceProvider.GetRequiredService<IPullRequestReviewDraftStore>());
        Assert.Contains(nameof(IReviewDraftChatComments), failure.Message, StringComparison.Ordinal);
    }

    // The worker of the chat turns is a singleton, so the lease store and the event writer open their own contexts, and the
    // runner that it resolves per turn needs the scoped services of the chat. The variables set the slots of an instance and
    // the limits of a turn.
    [Fact]
    public void ChatModule_ResolvesTheTurnServicesWithTheirLifetimesAndReadsItsLimits()
    {
        var services = ComposeChatModule(
            new Dictionary<string, string?> { ["CHAT_MAX_RUNNING_TURNS_PER_INSTANCE"] = "7", ["CHAT_MAX_TOOL_CALLS_PER_TURN"] = "5" });

        // The provider validates the scopes, as the host does in development, so a service of the instance that depends
        // on a service of a request scope fails the resolution.
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        Assert.Equal(7, provider.GetRequiredService<IOptions<ChatTurnOptions>>().Value.MaxRunningTurnsPerInstance);
        Assert.Equal(5, provider.GetRequiredService<IOptions<ChatTurnOptions>>().Value.MaxToolCallsPerTurn);
        Assert.IsType<ChatTurnStore>(first.ServiceProvider.GetRequiredService<IChatTurnStore>());
        Assert.IsType<ChatTurnRunner>(first.ServiceProvider.GetRequiredService<IChatTurnRunner>());
        AssertPerScope<IChatTurnStore>(first, second);
        AssertPerScope<IChatTurnRunner>(first, second);
        AssertPerScope<ChatTurnService>(first, second);
        AssertPerScope<ChatBudgetCheck>(first, second);
        Assert.IsType<ChatTurnLeaseStore>(provider.GetRequiredService<IChatTurnLeaseStore>());
        Assert.Same(provider.GetRequiredService<ChatTelemetry>(), second.ServiceProvider.GetRequiredService<ChatTelemetry>());
        Assert.IsType<ChatExecutionScopes>(first.ServiceProvider.GetRequiredService<ChatExecutionScopes>());
        Assert.IsType<ChatTurnEventWriter>(provider.GetRequiredService<IChatTurnEventWriter>());
        AssertPerInstance<IChatTurnLeaseStore>(provider, first, second);
        AssertPerInstance<IChatTurnEventWriter>(provider, first, second);
        AssertPerInstance<ChatTurnQueue>(provider, first, second);
        AssertPerInstance<ChatTurnCancellationRegistry>(provider, first, second);
    }

    // A service of a request is the same within its scope and another one in each scope.
    private static void AssertPerScope<T>(IServiceScope first, IServiceScope second)
        where T : class
    {
        Assert.Same(first.ServiceProvider.GetRequiredService<T>(), first.ServiceProvider.GetRequiredService<T>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<T>(), second.ServiceProvider.GetRequiredService<T>());
    }

    // A service of the instance is the same in the root and in every scope.
    private static void AssertPerInstance<T>(IServiceProvider root, IServiceScope first, IServiceScope second)
        where T : class
    {
        Assert.Same(root.GetRequiredService<T>(), first.ServiceProvider.GetRequiredService<T>());
        Assert.Same(root.GetRequiredService<T>(), second.ServiceProvider.GetRequiredService<T>());
    }

    // The resolver of the host composition receives the licensing service, so it resolves a chat model that a client
    // selected only while the capability ai-chat is available. The selection of the client lies in the database and is
    // read by the chat settings store of the composition. The connection, the client registry, the scope guard and the
    // runtime factory are substitutes, because this composition loads no provider family that could build a runtime, and
    // the client registry reads through a context factory that points at PostgreSQL.
    [Fact]
    public async Task ChatModule_TheResolverOfTheHostComposition_ResolvesAChatModelOnlyWithTheCapability()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var model = new AiConfiguredModelDto(
            Guid.NewGuid(),
            "gpt-chat",
            "gpt-chat",
            [AiOperationKind.Chat],
            [ProviderDeclaredProtocolModes.Auto],
            SupportsToolUse: true);
        var connection = new AiConnectionDto(
            Guid.NewGuid(),
            clientId,
            "Client connection",
            "meisterdev/openAiCompatible",
            "https://ai.example.test/",
            "meisterdev/openAiCompatible:ApiKey",
            AiDiscoveryMode.ManualOnly,
            true,
            [model],
            [],
            new AiVerificationResultDto(AiVerificationStatus.Verified),
            now,
            now);
        var connections = Substitute.For<IAiConnectionRepository>();
        connections.GetByIdAsync(connection.Id, Arg.Any<CancellationToken>()).Returns(connection);
        var clients = Substitute.For<IClientRegistry>();
        clients.GetTenantIdAsync(clientId, Arg.Any<CancellationToken>()).Returns(tenantId);
        var guard = Substitute.For<IAiConnectionScopeGuard>();
        guard.ValidateAsync(connection, tenantId, Arg.Any<CancellationToken>()).Returns((string?)null);
        var expected = Substitute.For<IResolvedAiChatRuntime>();
        var runtimes = Substitute.For<IAiRuntimeFactory>();
        runtimes.CreateChatRuntime(connection, model, Arg.Any<AiPurposeBindingDto>(), Arg.Any<string?>()).Returns(expected);
        var aiChat = false;
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.GetCapabilityAsync(PremiumCapabilityKey.AiChat, Arg.Any<CancellationToken>()).Returns(_ => new CapabilitySnapshot(
            PremiumCapabilityKey.AiChat,
            "AI chat",
            true,
            PremiumCapabilityOverrideState.Default,
            aiChat,
            aiChat ? null : "The license does not include the AI chat.",
            aiChat ? null : PremiumCapabilityUnavailableReason.NotInLicense));
        var services = ComposeChatModule();
        services.RemoveAll<ILicensingCapabilityService>();
        services.AddSingleton(licensing);
        services.RemoveAll<IAiConnectionRepository>();
        services.AddSingleton(connections);
        services.RemoveAll<IClientRegistry>();
        services.AddSingleton(clients);
        services.RemoveAll<IAiConnectionScopeGuard>();
        services.AddSingleton(guard);
        services.RemoveAll<IAiRuntimeFactory>();
        services.AddSingleton(runtimes);
        using var provider = services.BuildServiceProvider();
        using (var seed = provider.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.ClientAiModelUses.Add(
                new ClientAiModelUseRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = clientId,
                    ConnectionId = connection.Id,
                    ConfiguredModelId = model.Id,
                    Use = ClientAiModelUse.Chat,
                    IsDefault = true,
                    UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        using var scope = provider.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IAiRuntimeResolver>();

        var refusal = await Assert.ThrowsAsync<ChatUnlicensedException>(() =>
            resolver.ResolveChatRuntimeForUseAsync(clientId, model.Id, ClientAiModelUse.Chat));
        aiChat = true;
        var runtime = await resolver.ResolveChatRuntimeForUseAsync(clientId, model.Id, ClientAiModelUse.Chat);

        Assert.Equal(ChatCodes.ChatUnlicensed, refusal.Code);
        Assert.Same(expected, runtime);
    }

    // The modules of the host with the licensing module, the chat module and the installation variables of the chat. The
    // in-memory store replaces PostgreSQL, so the services resolve without a database server.
    private static IServiceCollection ComposeChatModule(IReadOnlyDictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["CHAT_ALLOWED_BY_DEFAULT"] = "true",
            ["CHAT_RETENTION_DAYS"] = "14",
            ["PROCURSOR_REMOTE_MODE"] = "disabled",
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var configuration = CreateConfiguration(true, settings);
        var services = ComposeHostModules(configuration);
        services.AddLicensingModule(configuration);
        services.AddPullRequestIndexModule(configuration);
        services.AddPullRequestViewModule(configuration);
        services.AddReviewWorkspaceServices(configuration);
        services.AddChatModule(configuration);

        // The generic host registers the lifetime of the application.
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());

        // The host registers the ProCursor gateway after the modules and chooses it by the remote mode; without
        // ProCursor, it is the disabled gateway.
        services.AddLogging();
        services.AddHealthChecks();
        services.AddProCursorRemoteMode(configuration);
        services.AddScoped<IProCursorGateway>(sp => sp.GetRequiredService<DisabledProCursorGateway>());

        // The composition points the context at PostgreSQL. The in-memory store replaces it, so the resolution runs
        // without a database server. The name is fixed outside the options, because the options are built for every scope
        // and every scope reads the same store.
        services.RemoveAll<IDbContextOptionsConfiguration<MeisterProPRDbContext>>();
        services.RemoveAll<DbContextOptions<MeisterProPRDbContext>>();
        var database = $"chat-module-{Guid.NewGuid():N}";
        services.AddDbContext<MeisterProPRDbContext>(
            options => options.UseInMemoryDatabase(database),
            ServiceLifetime.Scoped,
            ServiceLifetime.Singleton);
        return services;
    }

    private static IServiceCollection ComposeHostModules(IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        configuration ??= CreateConfiguration(true);

        services.AddDataProtection();
        services.AddSingleton(new VssConnectionFactory(Substitute.For<TokenCredential>()));
        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);
        services.AddCrawlingModule(configuration);
        services.AddClientsModule(configuration);
        services.AddIdentityAndAccessModule(configuration);
        services.AddMentionsModule(configuration);
        services.AddPromptCustomizationModule(configuration);
        services.AddUsageReportingModule(configuration);
        services.AddProCursorModule(configuration);

        return services;
    }

    [Fact]
    public void ReviewingModule_RegistersDeterministicReviewFindingGateAndInvariantProviders()
    {
        var services = new ServiceCollection();
        var configuration = CreateConfiguration(true);

        services.AddInfrastructureSupport(configuration);
        services.AddProvidersModule(configuration);
        services.AddReviewingModule(configuration);

        using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IDeterministicReviewFindingGate>();
        var invariantProviders = provider.GetServices<IReviewInvariantFactProvider>().ToList();

        Assert.Equal("DeterministicReviewFindingGate", gate.GetType().Name);
        Assert.Contains(invariantProviders, service => service.GetType().Name == "DomainReviewInvariantFactProvider");
        Assert.Contains(invariantProviders, service => service.GetType().Name == "PersistenceReviewInvariantFactProvider");
    }

    private static string InvokeSelectedCommentRelevanceFilterId()
    {
        var method = typeof(Program).GetMethod(
            "GetSelectedCommentRelevanceFilterId",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.NotNull(method);

        var result = method!.Invoke(null, []);
        Assert.IsType<string>(result);
        return (string)result;
    }

    private static string InvokeEffectiveProCursorMode(IConfiguration configuration)
    {
        var method = typeof(Program).GetMethod(
            "GetEffectiveProCursorMode",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.NotNull(method);

        var result = method!.Invoke(null, [configuration]);
        Assert.IsType<string>(result);
        return (string)result;
    }

    private static IConfiguration CreateConfiguration(
        bool withDatabaseConnectionString,
        IEnumerable<KeyValuePair<string, string?>>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ADO_SKIP_TOKEN_VALIDATION"] = "true",
            ["ADO_STUB_PR"] = "true",
            ["MEISTER_JWT_SECRET"] = "test-module-registration-jwt-secret-32!",
            ["DB_CONNECTION_STRING"] = withDatabaseConnectionString
                ? "Host=localhost;Database=meister;Username=test;Password=test"
                : null,
        };

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private static ServiceDescriptor? FindService<TService>(IServiceCollection services)
    {
        return services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(TService));
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(ModuleRegistrationTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; }
            = new PhysicalFileProvider(AppContext.BaseDirectory);
    }
}
