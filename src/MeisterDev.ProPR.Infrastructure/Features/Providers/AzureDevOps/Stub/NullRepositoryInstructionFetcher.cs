// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;

/// <summary>
///     No-op implementation of <see cref="IRepositoryInstructionFetcher" /> used when
///     <c>ADO_STUB_PR=true</c> is set. Always returns an empty instruction list.
/// </summary>
internal sealed class NullRepositoryInstructionFetcher : IRepositoryInstructionFetcher
{
    /// <inheritdoc />
    public Task<IReadOnlyList<RepositoryInstruction>> FetchAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        string targetBranch,
        Guid? clientId,
        CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<RepositoryInstruction>>([]);
    }
}
