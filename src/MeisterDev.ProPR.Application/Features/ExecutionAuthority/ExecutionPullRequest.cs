// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.ExecutionAuthority;

/// <summary>The pull request that an execution works on, with the coordinates that the execution authority receives.</summary>
/// <param name="Provider">The provider family of the pull request.</param>
/// <param name="HostBaseUrl">The address of the host.</param>
/// <param name="ProviderScopePath">The scope coordinate of the repository.</param>
/// <param name="ProviderProjectKey">The project coordinate of the repository.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
/// <param name="RepositoryDisplayPath">The path of the repository as the user sees it.</param>
/// <param name="Number">The number of the pull request.</param>
public sealed record ExecutionPullRequest(
    ScmProvider Provider,
    string HostBaseUrl,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string RepositoryDisplayPath,
    int Number);
