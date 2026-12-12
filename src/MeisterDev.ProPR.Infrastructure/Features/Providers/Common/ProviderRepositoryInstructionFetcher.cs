// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

internal sealed class ProviderRepositoryInstructionFetcher(
    IEnumerable<IProviderRepositoryInstructionFetcher> providerFetchers,
    IClientScmConnectionRepository? connectionRepository = null,
    IEnumerable<IScmConnectionConfigurationPolicy>? configurationPolicies = null) : IRepositoryInstructionFetcher
{
    private readonly IReadOnlyDictionary<ScmProvider, IProviderRepositoryInstructionFetcher>
        _providerFetchersByProvider =
            providerFetchers.ToDictionary(fetcher => fetcher.Provider);

    public async Task<IReadOnlyList<RepositoryInstruction>> FetchAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        string targetBranch,
        Guid? clientId,
        CancellationToken cancellationToken)
    {
        var provider = await ProviderResolutionUtilities.ResolveProviderAsync(
            organizationUrl,
            clientId,
            connectionRepository,
            cancellationToken,
            configurationPolicies);

        return this._providerFetchersByProvider.TryGetValue(provider, out var fetcher)
            ? await fetcher.FetchAsync(
                organizationUrl,
                projectId,
                repositoryId,
                targetBranch,
                clientId,
                cancellationToken)
            : [];
    }
}
