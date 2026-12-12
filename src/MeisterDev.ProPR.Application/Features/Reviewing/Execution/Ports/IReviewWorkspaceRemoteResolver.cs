// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;

/// <summary>
///     Resolves provider-specific remote repository information needed for local git fetch operations.
/// </summary>
public interface IReviewWorkspaceRemoteResolver
{
    /// <summary>
    ///     Gets the provider handled by this resolver.
    /// </summary>
    ScmProvider Provider { get; }

    /// <summary>
    ///     Resolves remote access details for one review workspace request.
    /// </summary>
    Task<ReviewWorkspaceRemoteRef> ResolveAsync(ReviewRepositoryWorkspaceRequest request, CancellationToken ct);
}
