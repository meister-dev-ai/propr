// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>
///     A provider function has the same cases on every platform that implements it. The tests find the provider interfaces and the
///     suites by reflection, so a new interface without a suite fails here and nobody has to register it.
/// </summary>
/// <remarks>
///     A provider interface is an interface of the application layer that the code of more than one platform implements. Most of
///     them are implemented for all four platforms and need four suites.
/// </remarks>
public sealed class ProviderConformanceCompletenessTests
{
    private const string SharedReadCases =
        "The shared cases for reads do not exist yet. They have to cover refused and limited reads and the limits of a page.";

    private const string SharedPolicyCases = "The shared cases for the policies, which decide without a request to the platform, do not exist yet.";
    private const string SharedReviewWriteCases = "The shared cases for the writes of the review pipeline do not exist yet.";

    private static readonly string ProvidersNamespace = typeof(PullRequestWriteFailures).Namespace![..^"Common".Length];
    private static readonly string[] Platforms = Enum.GetNames<ScmProvider>();

    /// <summary>The namespaces below the namespace of the providers with code that belongs to no single platform.</summary>
    private static readonly string[] SharedNamespaces = ["Common", "Hosting"];

    /// <summary>
    ///     The provider interfaces without any suite, each with the reason. The list only gets shorter: a new interface gets a suite
    ///     for each of its platforms, and an entry whose interface has a suite fails
    ///     <see cref="AKnownGap_IsListedOnlyWhileTheInterfaceHasNoSuite" />.
    /// </summary>
    private static readonly IReadOnlyDictionary<Type, string> KnownGaps = new Dictionary<Type, string>
    {
        [typeof(ICodeReviewPreparationPolicy)] = SharedPolicyCases,
        [typeof(ICodeReviewPublicationService)] = SharedReviewWriteCases,
        [typeof(ICodeReviewQueryService)] = SharedReadCases,
        [typeof(ILinkedItemProvider)] = SharedReadCases,
        [typeof(IPersonalScmTokenProbe)] = SharedReadCases,
        [typeof(IPullRequestIndexProvider)] = SharedReadCases,
        [typeof(IPullRequestReadinessReader)] = SharedReadCases,
        [typeof(IPullRequestViewReader)] = SharedReadCases,
        [typeof(IRepositoryDiscoveryProvider)] = SharedReadCases,
        [typeof(IReviewAssignmentService)] = SharedReviewWriteCases + " Only Azure DevOps and GitHub assign a reviewer.",
        [typeof(IReviewDiscoveryPageProvider)] = SharedReadCases,
        [typeof(IReviewDiscoveryProvider)] = SharedReadCases,
        [typeof(IReviewOverviewProvider)] = SharedReadCases,
        [typeof(IReviewSourcePolicy)] = SharedPolicyCases,
        [typeof(IReviewThreadReplyPublisher)] = SharedReviewWriteCases,
        [typeof(IReviewThreadStatusWriter)] = SharedReviewWriteCases + " Forgejo has no API for the status of a thread.",
        [typeof(IReviewerIdentityService)] = SharedReadCases,
        [typeof(IReviewerThreadStatusFetcher)] = SharedReadCases,
        [typeof(IScmConnectionConfigurationPolicy)] = SharedPolicyCases,
        [typeof(IScmIdentityPolicy)] = SharedPolicyCases,
        [typeof(IWebhookIngressPolicy)] = SharedPolicyCases,
        [typeof(IWebhookIngressService)] = "The shared cases for the signature and the content of webhook deliveries do not exist yet.",
    };

    /// <summary>A new provider interface, and a new platform of an existing one, needs a suite with the shared cases.</summary>
    [Fact]
    public void EveryProviderInterface_HasASuiteForEachOfItsPlatforms()
    {
        var suites = Suites();
        var withASuite = suites.Select(suite => suite.Contract).ToHashSet();

        var missing = ProviderInterfaces()
            .Where(entry => !suites.Contains(entry))
            .Where(entry => withASuite.Contains(entry.Contract) || !KnownGaps.ContainsKey(entry.Contract))
            .Select(entry => $"{entry.Contract.Name} on {entry.Platform}")
            .ToList();

        Assert.True(
            missing.Count == 0,
            $"No class derives the shared cases for {string.Join(", ", missing)}. " +
            $"Derive a suite from {nameof(ProviderConformanceTests<object>)} for each platform, as .meister-propr/instructions-testing.md describes.");
    }

    /// <summary>
    ///     A case exists on every platform or on none, so an interface has either no suite or a suite for each of its platforms. An
    ///     entry for an interface with a suite would hide a missing platform.
    /// </summary>
    [Fact]
    public void AKnownGap_IsListedOnlyWhileTheInterfaceHasNoSuite()
    {
        var withoutASuite = ProviderInterfaces().Select(entry => entry.Contract).Except(Suites().Select(suite => suite.Contract));

        var unneeded = KnownGaps.Keys.Except(withoutASuite).Select(contract => contract.Name).ToList();

        Assert.True(
            unneeded.Count == 0,
            $"Remove {string.Join(", ", unneeded)} from the known gaps, because the interface has a suite or is no provider interface.");
        Assert.All(KnownGaps.Values, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
    }

    /// <summary>The tests of this class find the code of a platform by its namespace, so the namespace has to have the name of the platform.</summary>
    [Fact]
    public void EveryPlatform_HasItsCodeInTheNamespaceOfItsName()
    {
        var found = ProviderInterfaces().Select(entry => entry.Platform).ToHashSet();

        Assert.All(Platforms, platform => Assert.Contains(platform, found));
    }

    /// <summary>The tests of this class would not find an implementation in a namespace that belongs to no platform.</summary>
    [Fact]
    public void EveryNamespaceOfTheProviders_BelongsToAPlatformOrIsShared()
    {
        var names = typeof(PullRequestWriteFailures).Assembly.GetTypes()
            .Where(type => type.Namespace?.StartsWith(ProvidersNamespace, StringComparison.Ordinal) == true)
            .Select(type => type.Namespace![ProvidersNamespace.Length..].Split('.')[0])
            .Distinct();

        Assert.Empty(names.Except([.. Platforms, .. SharedNamespaces]));
    }

    private static HashSet<(Type Contract, string? Platform)> Suites() =>
    [
        .. typeof(ProviderConformanceCompletenessTests).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IProviderConformanceSuite)))
            .Select(type => (IProviderConformanceSuite)Activator.CreateInstance(type)!)
            .Select(suite => (suite.Contract, PlatformOf(suite.Implementation))),
    ];

    private static IEnumerable<(Type Contract, string? Platform)> ProviderInterfaces()
    {
        var application = typeof(IPullRequestCommentWriter).Assembly;
        return typeof(PullRequestWriteFailures).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && PlatformOf(type) is not null)
            .SelectMany(type => type.GetInterfaces(), (type, contract) => (Contract: contract, Platform: PlatformOf(type)))
            .Where(entry => entry.Contract.Assembly == application)
            .Distinct()
            .GroupBy(entry => entry.Contract)
            .Where(platforms => platforms.Count() > 1)
            .SelectMany(platforms => platforms);
    }

    // The code of a platform lies in the namespace of the platform below the namespace of the providers.
    private static string? PlatformOf(Type type) =>
        Platforms.FirstOrDefault(platform => $"{type.Namespace}.".StartsWith($"{ProvidersNamespace}{platform}.", StringComparison.Ordinal));
}
