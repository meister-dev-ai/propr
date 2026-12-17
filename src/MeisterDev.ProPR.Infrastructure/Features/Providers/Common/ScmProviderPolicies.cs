// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>Looks up the registered provider rules by provider family.</summary>
internal sealed class ScmProviderPolicies(
    IEnumerable<IReviewSourcePolicy> reviewSourcePolicies,
    IEnumerable<IScmConnectionConfigurationPolicy> connectionConfigurationPolicies,
    IEnumerable<IScmIdentityPolicy> identityPolicies,
    IEnumerable<ICodeReviewPreparationPolicy> preparationPolicies,
    IEnumerable<IWebhookIngressPolicy> webhookIngressPolicies,
    IScmProviderCompatibilityCodec compatibilityCodec) : IScmProviderPolicies
{
    private readonly Dictionary<ScmProvider, IReviewSourcePolicy> _reviewSourcePolicies =
        reviewSourcePolicies.ToDictionary(policy => policy.Provider);

    private readonly Dictionary<ScmProvider, IScmConnectionConfigurationPolicy> _connectionConfigurationPolicies =
        connectionConfigurationPolicies.ToDictionary(policy => policy.Provider);

    private readonly Dictionary<ScmProvider, IScmIdentityPolicy> _identityPolicies =
        identityPolicies.ToDictionary(policy => policy.Provider);

    private readonly Dictionary<ScmProvider, ICodeReviewPreparationPolicy> _preparationPolicies =
        preparationPolicies.ToDictionary(policy => policy.Provider);

    private readonly Dictionary<ScmProvider, IWebhookIngressPolicy> _webhookIngressPolicies =
        webhookIngressPolicies.ToDictionary(policy => policy.Provider);

    public IScmProviderCompatibilityCodec CompatibilityCodec => compatibilityCodec;

    public IReadOnlyCollection<IScmConnectionConfigurationPolicy> ConnectionConfigurationPolicies => this._connectionConfigurationPolicies.Values;

    public IWebhookIngressPolicy GetWebhookIngressPolicy(ScmProvider provider) =>
        this._webhookIngressPolicies.TryGetValue(provider, out var policy) ? policy : new UnregisteredWebhookIngressPolicy(provider);

    public IScmIdentityPolicy GetIdentityPolicy(ScmProvider provider) =>
        this._identityPolicies.TryGetValue(provider, out var policy) ? policy : new UnregisteredScmIdentityPolicy(provider);

    public ICodeReviewPreparationPolicy GetCodeReviewPreparationPolicy(ScmProvider provider) =>
        this._preparationPolicies.TryGetValue(provider, out var policy) ? policy : new UnregisteredCodeReviewPreparationPolicy(provider);

    public IReviewSourcePolicy GetReviewSourcePolicy(ScmProvider provider) =>
        this._reviewSourcePolicies.TryGetValue(provider, out var policy)
            ? policy
            : throw new InvalidOperationException("The provider review-source policy is unavailable.");

    public IReviewSourcePolicy GetSourceIdentityPolicy(ScmProvider provider) =>
        this._reviewSourcePolicies.TryGetValue(provider, out var policy) ? policy : new UnregisteredReviewSourcePolicy(provider);

    public IScmConnectionConfigurationPolicy GetConnectionConfigurationPolicy(ScmProvider provider) =>
        this._connectionConfigurationPolicies.TryGetValue(provider, out var policy)
            ? policy
            : new UnregisteredScmConnectionConfigurationPolicy(provider);
}
