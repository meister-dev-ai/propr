// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.CodeInsights;
using MeisterDev.ProPR.CodeInsights.Metrics;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Hosting;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Clients;
using MeisterDev.ProPR.Infrastructure.Features.Crawling;
using MeisterDev.ProPR.Infrastructure.Features.Licensing;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using MeisterDev.ProPR.Infrastructure.Features.Providers;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Api.Tests.Startup;

/// <summary>
///     Every host registers the providers itself. These tests build the services of each host, and they compose the modules
///     without the providers to assert that the container reports the missing service.
/// </summary>
public sealed class ProviderCompositionTests
{
    private const string Database = "Host=localhost;Database=meister;Username=test;Password=test";

    [Fact]
    public void ProPRHost_WithADatabase_ResolvesTheRegistryWithTheAdaptersOfEveryProvider()
    {
        using var provider = ComposeProPRHost(Database).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IScmProviderRegistry>();

        Assert.All(
            Enum.GetValues<ScmProvider>(),
            family =>
            {
                Assert.True(registry.IsRegistered(family));
                Assert.Equal(family, registry.GetRepositoryDiscoveryProvider(family).Provider);
                Assert.Equal(family, registry.GetCodeReviewQueryService(family).Provider);
                Assert.Equal(family, registry.GetCodeReviewPublicationService(family).Provider);
                Assert.Equal(family, registry.GetLatestRevisionReader(family).Provider);
                AssertPolicies(scope.ServiceProvider, registry, family);
            });
    }

    [Fact]
    public void ProPRHost_WithoutADatabase_RegistersTheAdaptersAndNoRegistry()
    {
        var services = ComposeProPRHost(null);

        Assert.DoesNotContain(services, service => service.ServiceType == typeof(IScmProviderRegistry));
        Assert.Equal(4, services.Count(service => service.ServiceType == typeof(IRepositoryDiscoveryProvider)));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var policies = provider.GetRequiredService<IScmProviderPolicies>();

        Assert.All(Enum.GetValues<ScmProvider>(), family => AssertPolicies(provider, policies, family));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReviewEvalHarness_ResolvesTheRegistryWithThePoliciesOfEveryProvider(bool withDatabase)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewEvalHarness(Configuration(withDatabase));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IScmProviderRegistry>();

        // The harness reviews recorded fixtures, so its registry offers the rules of a provider and no adapter.
        Assert.All(
            Enum.GetValues<ScmProvider>(),
            family =>
            {
                Assert.False(registry.IsRegistered(family));
                AssertPolicies(scope.ServiceProvider, registry, family);
            });
        Assert.Equal(withDatabase ? 4 : 0, services.Count(service => service.ServiceType == typeof(IRepositoryDiscoveryProvider)));
    }

    [Theory]
    [InlineData("clients", typeof(IClientScmConnectionRepository))]
    [InlineData("clients", typeof(IClientRegistry))]
    [InlineData("crawling", typeof(IWebhookConfigurationRepository))]
    [InlineData("reviewing", typeof(IJobRepository))]
    [InlineData("reviewing", typeof(IReviewJobIntakeStore))]
    [InlineData("licensing", typeof(IAuthorActivityRecorder))]
    [InlineData("codeInsights", typeof(ReviewerPerformanceRangeReader))]
    public void Module_WithoutTheProvidersModule_ReportsTheMissingService(string module, Type service)
    {
        using (var complete = Compose(module, true).BuildServiceProvider())
        using (var scope = complete.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService(service));
        }

        using var incomplete = Compose(module, false).BuildServiceProvider();
        using var incompleteScope = incomplete.CreateScope();
        var failure = Assert.Throws<InvalidOperationException>(() => incompleteScope.ServiceProvider.GetRequiredService(service));

        Assert.Contains("IScmProvider", failure.Message, StringComparison.Ordinal);
    }

    // A policy of an unregistered provider family also returns the requested family, so the tests compare the instances.
    private static void AssertPolicies(IServiceProvider services, IScmProviderPolicies policies, ScmProvider family)
    {
        Assert.Same(services.GetServices<IReviewSourcePolicy>().Single(policy => policy.Provider == family), policies.GetReviewSourcePolicy(family));
        Assert.Same(services.GetServices<IReviewSourcePolicy>().Single(policy => policy.Provider == family), policies.GetSourceIdentityPolicy(family));
        Assert.Same(services.GetServices<IScmIdentityPolicy>().Single(policy => policy.Provider == family), policies.GetIdentityPolicy(family));
        Assert.Same(
            services.GetServices<IScmConnectionConfigurationPolicy>().Single(policy => policy.Provider == family),
            policies.GetConnectionConfigurationPolicy(family));
        Assert.Same(
            services.GetServices<ICodeReviewPreparationPolicy>().Single(policy => policy.Provider == family),
            policies.GetCodeReviewPreparationPolicy(family));
        Assert.Same(services.GetServices<IWebhookIngressPolicy>().Single(policy => policy.Provider == family), policies.GetWebhookIngressPolicy(family));
    }

    private static IServiceCollection ComposeProPRHost(string? database)
    {
        string[] args = ["--environment=Production", "--MEISTER_JWT_SECRET=provider-composition-jwt-secret-32!", $"--DB_CONNECTION_STRING={database}"];
        var builder = ProPRHost.CreateBuilder(args);
        ProPRHost.AddProPRServices(builder, new ProPRHostOptions(), ProPRHost.HostComposition.Read(builder.Configuration, builder.Environment, args));
        return builder.Services;
    }

    private static ServiceCollection Compose(string module, bool withProviders)
    {
        var services = new ServiceCollection();
        var configuration = Configuration(true);
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddDataProtection();
        services.AddInfrastructureSupport(configuration);
        if (withProviders)
        {
            services.AddProvidersModule(configuration);
        }

        _ = module switch
        {
            "clients" => services.AddClientsModule(configuration),
            "crawling" => services.AddCrawlingModule(configuration),
            "reviewing" => services.AddReviewingModule(configuration),
            "licensing" => services.AddLicensingModule(configuration),
            _ => services.AddCodeInsightsModule(configuration),
        };
        return services;
    }

    private static IConfiguration Configuration(bool withDatabase) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["DB_CONNECTION_STRING"] = withDatabase ? Database : null,
                    ["MEISTER_JWT_SECRET"] = "provider-composition-jwt-secret-32!",
                })
            .Build();
}
