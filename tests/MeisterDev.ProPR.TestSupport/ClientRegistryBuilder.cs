// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Runtime.CompilerServices;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.ValueObjects;
using NSubstitute;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>
///     Builds a substitute <see cref="IClientRegistry" /> that answers <see cref="IClientRegistry.GetReviewSettingsAsync" />
///     with the settings of the builder for every client. The substitute reads the settings at the time of the call, so a
///     test can change them after it has handed the registry to the service under test. A test that needs another answer
///     for one call configures the substitute in <see cref="Registry" /> directly. A substitute has one builder, which
///     <see cref="ClientRegistrySubstitutes.ReviewSettings" /> returns.
/// </summary>
public sealed class ClientRegistryBuilder
{
    private static readonly ConditionalWeakTable<IClientRegistry, ClientRegistryBuilder> Builders = new();

    /// <summary>Creates a builder for a new substitute.</summary>
    public ClientRegistryBuilder()
        : this(Substitute.For<IClientRegistry>())
    {
        Builders.Add(this.Registry, this);
    }

    private ClientRegistryBuilder(IClientRegistry registry)
    {
        this.Registry = registry;
        registry.GetReviewSettingsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => this.Settings);
    }

    /// <summary>The substitute that the builder configures.</summary>
    public IClientRegistry Registry { get; }

    /// <summary>The settings the substitute returns. They start as <see cref="ClientReviewSettings.Default" />.</summary>
    public ClientReviewSettings Settings { get; set; } = ClientReviewSettings.Default;

    /// <summary>Changes the settings that decide how ProPR reviews.</summary>
    public ClientRegistryBuilder WithBehaviour(Func<ClientReviewBehaviourSettings, ClientReviewBehaviourSettings> change)
    {
        this.Settings = this.Settings with { Behaviour = change(this.Settings.Behaviour) };
        return this;
    }

    /// <summary>Changes the settings that decide what ProPR posts.</summary>
    public ClientRegistryBuilder WithPublication(Func<ClientPublicationSettings, ClientPublicationSettings> change)
    {
        this.Settings = this.Settings with { Publication = change(this.Settings.Publication) };
        return this;
    }

    /// <summary>Sets the size bounds of a review.</summary>
    public ClientRegistryBuilder WithAdmission(ReviewAdmissionPolicy admission)
    {
        this.Settings = this.Settings with { Admission = admission };
        return this;
    }

    /// <summary>Sets the per-file byte limits of the tenant.</summary>
    public ClientRegistryBuilder WithLimits(TenantReviewLimits limits)
    {
        this.Settings = this.Settings with { Limits = limits };
        return this;
    }

    /// <summary>Sets the grouping of related files.</summary>
    public ClientRegistryBuilder WithGrouping(FileReviewGroupingSettings grouping)
    {
        this.Settings = this.Settings with { Grouping = grouping };
        return this;
    }

    /// <summary>Makes the substitute name the given tenant as the owner of every client.</summary>
    public ClientRegistryBuilder WithTenant(Guid? tenantId)
    {
        this.Registry.GetTenantIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(tenantId);
        return this;
    }

    /// <summary>Returns the configured substitute.</summary>
    public IClientRegistry Build()
    {
        return this.Registry;
    }

    /// <summary>Returns the builder of the given substitute and creates it at the first call.</summary>
    internal static ClientRegistryBuilder Of(IClientRegistry registry)
    {
        return Builders.GetValue(registry, substitute => new ClientRegistryBuilder(substitute));
    }
}

/// <summary>Configures the review settings of a substitute <see cref="IClientRegistry" /> that a test created itself.</summary>
public static class ClientRegistrySubstitutes
{
    /// <summary>
    ///     Returns the builder that answers <see cref="IClientRegistry.GetReviewSettingsAsync" /> for the substitute. Every
    ///     call for the same substitute returns the same builder, so the changes of several calls add up.
    /// </summary>
    /// <param name="registry">The substitute.</param>
    public static ClientRegistryBuilder ReviewSettings(this IClientRegistry registry)
    {
        return ClientRegistryBuilder.Of(registry);
    }
}
