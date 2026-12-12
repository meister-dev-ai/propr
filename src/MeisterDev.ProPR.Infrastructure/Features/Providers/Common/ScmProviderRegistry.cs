// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Default registry for provider-family capability adapters.</summary>
internal sealed class ScmProviderRegistry(
    IEnumerable<IRepositoryDiscoveryProvider> repositoryDiscoveryProviders,
    IEnumerable<IActivePullRequestDiscoveryProvider> activePullRequestDiscoveryProviders,
    IEnumerable<ICodeReviewQueryService> codeReviewQueryServices,
    IEnumerable<ICodeReviewPublicationService> codeReviewPublicationServices,
    IEnumerable<IReviewDiscoveryProvider> reviewDiscoveryProviders,
    IEnumerable<IReviewerIdentityService> reviewerIdentityServices,
    IEnumerable<IReviewAssignmentService> reviewAssignmentServices,
    IEnumerable<IReviewThreadStatusWriter> reviewThreadStatusWriters,
    IEnumerable<IReviewThreadReplyPublisher> reviewThreadReplyPublishers,
    IEnumerable<IProviderAdminDiscoveryService> providerAdminDiscoveryServices,
    IEnumerable<IWebhookIngressService> webhookIngressServices,
    IEnumerable<ILinkedItemProvider> linkedItemProviders,
    IEnumerable<IReviewOverviewProvider>? reviewOverviewProviders = null,
    IEnumerable<IReviewSourcePolicy>? reviewSourcePolicies = null,
    IEnumerable<IScmConnectionConfigurationPolicy>? connectionConfigurationPolicies = null,
    IEnumerable<IScmIdentityPolicy>? identityPolicies = null,
    IEnumerable<ICodeReviewPreparationPolicy>? preparationPolicies = null,
    IEnumerable<IWebhookIngressPolicy>? webhookIngressPolicies = null,
    IScmProviderCompatibilityCodec? compatibilityCodec = null,
    IEnumerable<ILatestRevisionReader>? latestRevisionReaders = null) : IScmProviderRegistry
{
    public IScmProviderCompatibilityCodec CompatibilityCodec => compatibilityCodec
                                                                ?? throw new InvalidOperationException("The stored provider evidence codec is unavailable.");

    private readonly IReadOnlyDictionary<ScmProvider, IWebhookIngressPolicy> _webhookIngressPolicies =
        (webhookIngressPolicies ?? []).ToDictionary(policy => policy.Provider);

    public IWebhookIngressPolicy GetWebhookIngressPolicy(ScmProvider provider) =>
        this._webhookIngressPolicies.TryGetValue(provider, out var policy) ? policy : new UnregisteredWebhookIngressPolicy(provider);

    private readonly IReadOnlyDictionary<ScmProvider, ICodeReviewPreparationPolicy> _preparationPolicies =
        (preparationPolicies ?? []).ToDictionary(policy => policy.Provider);

    public ICodeReviewPreparationPolicy GetCodeReviewPreparationPolicy(ScmProvider provider) =>
        this._preparationPolicies.TryGetValue(provider, out var policy)
            ? policy
            : new UnregisteredCodeReviewPreparationPolicy(provider);

    private readonly IReadOnlyDictionary<ScmProvider, IScmIdentityPolicy> _identityPolicies =
        (identityPolicies ?? []).ToDictionary(policy => policy.Provider);

    public IScmIdentityPolicy GetIdentityPolicy(ScmProvider provider) =>
        this._identityPolicies.TryGetValue(provider, out var policy)
            ? policy
            : new UnregisteredScmIdentityPolicy(provider);

    private readonly IReadOnlyDictionary<ScmProvider, IScmConnectionConfigurationPolicy> _connectionPolicies =
        (connectionConfigurationPolicies ?? []).ToDictionary(policy => policy.Provider);

    public IScmConnectionConfigurationPolicy GetConnectionConfigurationPolicy(ScmProvider provider) =>
        this._connectionPolicies.TryGetValue(provider, out var policy)
            ? policy
            : new UnregisteredScmConnectionConfigurationPolicy(provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewSourcePolicy> _reviewSourcePoliciesByProvider =
        (reviewSourcePolicies ?? []).ToDictionary(policy => policy.Provider);

    public IReviewSourcePolicy GetReviewSourcePolicy(ScmProvider provider) =>
        this._reviewSourcePoliciesByProvider.TryGetValue(provider, out var policy)
            ? policy
            : throw new InvalidOperationException("The provider review-source policy is unavailable.");

    public IReviewSourcePolicy GetSourceIdentityPolicy(ScmProvider provider) =>
        this._reviewSourcePoliciesByProvider.TryGetValue(provider, out var policy)
            ? policy
            : new UnregisteredReviewSourcePolicy(provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewOverviewProvider> _reviewOverviewProvidersByProvider =
        (reviewOverviewProviders ?? []).ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, ILinkedItemProvider> _linkedItemProvidersByProvider =
        linkedItemProviders.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, ICodeReviewPublicationService>
        _codeReviewPublicationServicesByProvider =
            codeReviewPublicationServices.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, ICodeReviewQueryService> _codeReviewQueryServicesByProvider =
        codeReviewQueryServices.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, ILatestRevisionReader> _latestRevisionReadersByProvider =
        (latestRevisionReaders ?? []).ToDictionary(reader => reader.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IProviderAdminDiscoveryService>
        _providerAdminDiscoveryServicesByProvider =
            providerAdminDiscoveryServices.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IRepositoryDiscoveryProvider>
        _repositoryDiscoveryProvidersByProvider =
            repositoryDiscoveryProviders.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IActivePullRequestDiscoveryProvider>
        _activePullRequestDiscoveryProvidersByProvider =
            activePullRequestDiscoveryProviders.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewAssignmentService> _reviewAssignmentServicesByProvider =
        reviewAssignmentServices.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewDiscoveryProvider> _reviewDiscoveryProvidersByProvider =
        reviewDiscoveryProviders.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewThreadReplyPublisher>
        _reviewThreadReplyPublishersByProvider =
            reviewThreadReplyPublishers.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewThreadStatusWriter> _reviewThreadStatusWritersByProvider =
        reviewThreadStatusWriters.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IReviewerIdentityService> _reviewerIdentityServicesByProvider =
        reviewerIdentityServices.ToDictionary(provider => provider.Provider);

    private readonly IReadOnlyDictionary<ScmProvider, IWebhookIngressService> _webhookIngressServicesByProvider =
        webhookIngressServices.ToDictionary(provider => provider.Provider);

    public bool IsRegistered(ScmProvider provider)
    {
        return this._repositoryDiscoveryProvidersByProvider.ContainsKey(provider) &&
               this._codeReviewQueryServicesByProvider.ContainsKey(provider) &&
               this._codeReviewPublicationServicesByProvider.ContainsKey(provider) &&
               this._reviewDiscoveryProvidersByProvider.ContainsKey(provider) &&
               this._reviewerIdentityServicesByProvider.ContainsKey(provider) &&
               this._webhookIngressServicesByProvider.ContainsKey(provider);
    }

    public IReadOnlyList<string> GetRegisteredCapabilities(ScmProvider provider)
    {
        var capabilities = new List<string>(12);

        AddCapability(capabilities, this._repositoryDiscoveryProvidersByProvider, provider, "repositoryDiscovery");
        AddCapability(
            capabilities,
            this._activePullRequestDiscoveryProvidersByProvider,
            provider,
            "activePullRequestDiscovery");
        AddCapability(capabilities, this._codeReviewQueryServicesByProvider, provider, "codeReviewQuery");
        AddCapability(capabilities, this._codeReviewPublicationServicesByProvider, provider, "codeReviewPublication");
        AddCapability(capabilities, this._reviewDiscoveryProvidersByProvider, provider, "reviewDiscovery");
        AddCapability(capabilities, this._reviewOverviewProvidersByProvider, provider, "reviewOverview");
        AddCapability(capabilities, this._reviewerIdentityServicesByProvider, provider, "reviewerIdentity");
        AddCapability(capabilities, this._reviewAssignmentServicesByProvider, provider, "reviewAssignment");
        AddCapability(capabilities, this._reviewThreadStatusWritersByProvider, provider, "reviewThreadStatus");
        AddCapability(capabilities, this._reviewThreadReplyPublishersByProvider, provider, "reviewThreadReply");
        AddCapability(capabilities, this._providerAdminDiscoveryServicesByProvider, provider, "providerAdminDiscovery");
        AddCapability(capabilities, this._webhookIngressServicesByProvider, provider, "webhookIngress");
        AddCapability(capabilities, this._linkedItemProvidersByProvider, provider, "linkedItems");

        return capabilities;
    }

    public IRepositoryDiscoveryProvider GetRepositoryDiscoveryProvider(ScmProvider provider)
    {
        return GetRequired(
            this._repositoryDiscoveryProvidersByProvider,
            provider,
            nameof(IRepositoryDiscoveryProvider));
    }

    public bool SupportsActivePullRequestDiscovery(ScmProvider provider)
    {
        return this._activePullRequestDiscoveryProvidersByProvider.ContainsKey(provider);
    }

    public bool SupportsReviewThreadReply(ScmProvider provider)
    {
        return this._reviewThreadReplyPublishersByProvider.ContainsKey(provider);
    }

    public bool RequiresReviewThreadIdentifier(ScmProvider provider)
    {
        return !this._reviewThreadReplyPublishersByProvider.TryGetValue(provider, out var publisher)
               || publisher.RequiresThreadIdentifier;
    }

    public ICodeReviewQueryService GetCodeReviewQueryService(ScmProvider provider)
    {
        return GetRequired(this._codeReviewQueryServicesByProvider, provider, nameof(ICodeReviewQueryService));
    }

    public ILatestRevisionReader GetLatestRevisionReader(ScmProvider provider)
    {
        // GitHub, GitLab and Forgejo identify a revision by its head commit and register no reader. For them the
        // registry reads the head commit through the review query adapter of the provider. Azure DevOps registers a
        // reader of its own, because it numbers the iterations of a pull request.
        return this._latestRevisionReadersByProvider.TryGetValue(provider, out var reader)
            ? reader
            : new CommitLatestRevisionReader(this.GetCodeReviewQueryService(provider));
    }

    public ICodeReviewPublicationService GetCodeReviewPublicationService(ScmProvider provider)
    {
        return GetRequired(
            this._codeReviewPublicationServicesByProvider,
            provider,
            nameof(ICodeReviewPublicationService));
    }

    public IReviewDiscoveryProvider GetReviewDiscoveryProvider(ScmProvider provider)
    {
        return GetRequired(this._reviewDiscoveryProvidersByProvider, provider, nameof(IReviewDiscoveryProvider));
    }

    public IReviewOverviewProvider GetReviewOverviewProvider(ScmProvider provider) =>
        GetRequired(this._reviewOverviewProvidersByProvider, provider, nameof(IReviewOverviewProvider));

    public IReviewerIdentityService GetReviewerIdentityService(ScmProvider provider)
    {
        return GetRequired(this._reviewerIdentityServicesByProvider, provider, nameof(IReviewerIdentityService));
    }

    public IReviewAssignmentService GetReviewAssignmentService(ScmProvider provider)
    {
        return GetRequired(this._reviewAssignmentServicesByProvider, provider, nameof(IReviewAssignmentService));
    }

    public IReviewThreadStatusWriter GetReviewThreadStatusWriter(ScmProvider provider)
    {
        return GetRequired(this._reviewThreadStatusWritersByProvider, provider, nameof(IReviewThreadStatusWriter));
    }

    public IReviewThreadReplyPublisher GetReviewThreadReplyPublisher(ScmProvider provider)
    {
        return GetRequired(this._reviewThreadReplyPublishersByProvider, provider, nameof(IReviewThreadReplyPublisher));
    }

    public IProviderAdminDiscoveryService GetProviderAdminDiscoveryService(ScmProvider provider)
    {
        return GetRequired(
            this._providerAdminDiscoveryServicesByProvider,
            provider,
            nameof(IProviderAdminDiscoveryService));
    }

    public IWebhookIngressService GetWebhookIngressService(ScmProvider provider)
    {
        return GetRequired(this._webhookIngressServicesByProvider, provider, nameof(IWebhookIngressService));
    }

    public ILinkedItemProvider GetLinkedItemProvider(ScmProvider provider)
    {
        return GetRequired(this._linkedItemProvidersByProvider, provider, nameof(ILinkedItemProvider));
    }

    private static TService GetRequired<TService>(
        IReadOnlyDictionary<ScmProvider, TService> servicesByProvider,
        ScmProvider provider,
        string capabilityName)
        where TService : class
    {
        if (servicesByProvider.TryGetValue(provider, out var service))
        {
            return service;
        }

        throw new InvalidOperationException($"No {capabilityName} is registered for provider {provider}.");
    }

    private static void AddCapability<TService>(
        ICollection<string> capabilities,
        IReadOnlyDictionary<ScmProvider, TService> servicesByProvider,
        ScmProvider provider,
        string capabilityName)
        where TService : class
    {
        if (servicesByProvider.ContainsKey(provider))
        {
            capabilities.Add(capabilityName);
        }
    }
}
