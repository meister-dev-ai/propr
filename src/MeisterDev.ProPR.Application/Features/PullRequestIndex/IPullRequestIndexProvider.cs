// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     Lists the pull requests of a repository in every state, and reads the build status and the votes of one pull
///     request, with the client connection named in the discovery context.
/// </summary>
public interface IPullRequestIndexProvider
{
    /// <summary>The provider family this implementation serves.</summary>
    ScmProvider Provider { get; }

    /// <summary>Lists one page of the pull requests of a repository, newest change first.</summary>
    /// <param name="clientId">The client whose connection is used.</param>
    /// <param name="repository">The repository.</param>
    /// <param name="context">The connection and the provider scope of the repository.</param>
    /// <param name="query">The oldest update time of interest and the continuation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page, with a continuation while older pull requests changed after the given time remain.</returns>
    /// <exception cref="InvalidOperationException">The provider refused the request or answered with an error.</exception>
    Task<PullRequestIndexPage> ListPullRequestsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexQuery query,
        CancellationToken ct);

    /// <summary>Reads the build status of the head and the votes of the reviewers of one pull request.</summary>
    /// <param name="clientId">The client whose connection is used.</param>
    /// <param name="repository">The repository of the pull request.</param>
    /// <param name="context">The connection and the provider scope of the repository.</param>
    /// <param name="pullRequest">The pull request as the list returned it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The build status and the reviewers.</returns>
    /// <exception cref="InvalidOperationException">The provider refused the request or answered with an error.</exception>
    Task<PullRequestIndexDetails> GetDetailsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexItem pullRequest,
        CancellationToken ct);
}
