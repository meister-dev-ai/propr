// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>Resolves production native policies without any credential or live adapter registration.</summary>
public static class LocalScmPolicies
{
    private static readonly IServiceProvider Services = new ServiceCollection().AddScmProviderLocalPolicies().BuildServiceProvider();

    /// <summary>The rules of the four providers, as a host registers them.</summary>
    public static IScmProviderPolicies Policies { get; } = Services.GetRequiredService<IScmProviderPolicies>();

    /// <summary>The registry of a host that registers the rules of the four providers and no adapter.</summary>
    public static IScmProviderRegistry Registry { get; } = Services.GetRequiredService<IScmProviderRegistry>();

    public static IScmProviderRegistry CreateRuntimeSubstitute()
    {
        var registry = Substitute.For<IScmProviderRegistry>();
        registry.CompatibilityCodec.Returns(Registry.CompatibilityCodec);
        registry.ConnectionConfigurationPolicies.Returns(Registry.ConnectionConfigurationPolicies);
        registry.GetWebhookIngressPolicy(Arg.Any<ScmProvider>()).Returns(call => Registry.GetWebhookIngressPolicy(call.Arg<ScmProvider>()));
        registry.GetConnectionConfigurationPolicy(Arg.Any<ScmProvider>()).Returns(call => Registry.GetConnectionConfigurationPolicy(call.Arg<ScmProvider>()));
        registry.GetIdentityPolicy(Arg.Any<ScmProvider>()).Returns(call => Registry.GetIdentityPolicy(call.Arg<ScmProvider>()));
        registry.GetSourceIdentityPolicy(Arg.Any<ScmProvider>()).Returns(call => Registry.GetSourceIdentityPolicy(call.Arg<ScmProvider>()));
        registry.GetCodeReviewPreparationPolicy(Arg.Any<ScmProvider>()).Returns(call => Registry.GetCodeReviewPreparationPolicy(call.Arg<ScmProvider>()));
        return registry;
    }
}
