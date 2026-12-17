// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Resolves the provider rules that need neither a credential nor a live adapter.</summary>
/// <remarks>
///     The Providers module registers this service. A class that needs the rules requires it, so a host composed without
///     the Providers module reports the missing service when it resolves the class.
/// </remarks>
public interface IScmProviderPolicies
{
    /// <summary>Decodes stored boundary evidence without enabling operational capabilities.</summary>
    IScmProviderCompatibilityCodec CompatibilityCodec { get; }

    /// <summary>Lists the registered native authentication configuration rules of every provider family.</summary>
    IReadOnlyCollection<IScmConnectionConfigurationPolicy> ConnectionConfigurationPolicies { get; }

    /// <summary>Resolves credential-free native webhook diagnostic and retry metadata.</summary>
    IWebhookIngressPolicy GetWebhookIngressPolicy(ScmProvider provider);

    /// <summary>Resolves credential-free native identity rules.</summary>
    IScmIdentityPolicy GetIdentityPolicy(ScmProvider provider);

    /// <summary>Resolves credential-free revision, comparison and publication preparation.</summary>
    ICodeReviewPreparationPolicy GetCodeReviewPreparationPolicy(ScmProvider provider);

    /// <summary>Resolves local review-source scope and identity rules for the provider family.</summary>
    IReviewSourcePolicy GetReviewSourcePolicy(ScmProvider provider);

    /// <summary>Resolves local captured-source projection, including historical unknown provider values.</summary>
    IReviewSourcePolicy GetSourceIdentityPolicy(ScmProvider provider);

    /// <summary>Resolves local native authentication configuration rules.</summary>
    IScmConnectionConfigurationPolicy GetConnectionConfigurationPolicy(ScmProvider provider);
}
