// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.HealthChecks;
using MeisterDev.ProPR.Api.Telemetry;
using MeisterDev.ProPR.Api.Workers;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Clients.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.HealthChecks;

public sealed class WorkerHealthCheckTests
{
    [Fact]
    public async Task CheckHealthAsync_WithConfiguredRegistry_ReportsSeparateActivationAndReadinessSemantics()
    {
        var registry = MeisterDev.ProPR.TestSupport.LocalScmPolicies.CreateRuntimeSubstitute();
        registry.IsRegistered(Arg.Any<ScmProvider>()).Returns(true);
        registry.GetRegisteredCapabilities(Arg.Any<ScmProvider>()).Returns(["repositoryDiscovery"]);
        var providerActivationService = Substitute.For<IProviderActivationService>();
        var updatedAt = DateTimeOffset.Parse("2026-04-20T10:00:00Z");
        providerActivationService.ListAsync(Arg.Any<CancellationToken>())
            .Returns(
            [
                new ProviderActivationStatusDto(
                    ScmProvider.AzureDevOps,
                    true,
                    true,
                    ["repositoryDiscovery"],
                    ProviderConnectionReadinessLevel.WorkflowComplete,
                    "Azure DevOps is fully supported.",
                    updatedAt),
                new ProviderActivationStatusDto(
                    ScmProvider.GitHub,
                    false,
                    true,
                    ["repositoryDiscovery"],
                    ProviderConnectionReadinessLevel.OnboardingReady,
                    "GitHub remains onboarding ready when enabled.",
                    updatedAt),
                new ProviderActivationStatusDto(
                    ScmProvider.GitLab,
                    true,
                    true,
                    ["repositoryDiscovery"],
                    ProviderConnectionReadinessLevel.OnboardingReady,
                    "GitLab remains onboarding ready when enabled.",
                    updatedAt),
                new ProviderActivationStatusDto(
                    ScmProvider.Forgejo,
                    false,
                    true,
                    ["repositoryDiscovery"],
                    ProviderConnectionReadinessLevel.OnboardingReady,
                    "Forgejo remains onboarding ready when enabled.",
                    updatedAt),
            ]);

        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton(providerActivationService);
        services.AddSingleton<IProviderReadinessProfileCatalog>(
            new StaticProviderReadinessProfileCatalog(MeisterDev.ProPR.TestSupport.LocalScmPolicies.ConfigurationPolicies));

        using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["DB_CONNECTION_STRING"] = "Host=localhost;Database=meisterpropr;Username=test;Password=test",
                })
            .Build();
        using var metrics = new ReviewJobMetrics(Substitute.For<IServiceScopeFactory>());
        var worker = new ReviewJobWorker(
            Substitute.For<IServiceScopeFactory>(),
            Options.Create(new WorkerOptions()),
            Options.Create(new ReviewLeaseOptions()),
            metrics,
            new ReviewJobCancellationRegistry(),
            TimeProvider.System,
            NullLogger<ReviewJobWorker>.Instance);

        var sut = new WorkerHealthCheck(worker, provider, configuration);

        var result = await sut.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal("installationWideAdminPolicy", result.Data["providerActivationSemantics"]);
        Assert.Equal("leastReadyHostVariantSupportClaim", result.Data["providerReadinessSemantics"]);
        Assert.True((bool)result.Data["provider.azureDevOps.enabled"]);
        Assert.True((bool)result.Data["provider.azureDevOps.effectiveAvailable"]);
        Assert.False((bool)result.Data["provider.github.enabled"]);
        Assert.False((bool)result.Data["provider.github.effectiveAvailable"]);
        Assert.Equal("workflowComplete", result.Data["provider.azureDevOps.supportClaimReadiness"]);
        Assert.Equal("onboardingReady", result.Data["provider.github.supportClaimReadiness"]);
        Assert.Equal("onboardingReady", result.Data["provider.gitLab.supportClaimReadiness"]);
    }
}
