// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The repositories that an enumeration of a client's selected repositories found.</summary>
/// <param name="Repositories">The repositories, without duplicates.</param>
/// <param name="Failure">
///     The failure of a scope or connection that could not be enumerated, or null when every scope was enumerated.
///     With a failure the list is incomplete, so the index adds the repositories found and removes none.
/// </param>
public sealed record PullRequestIndexEnumeration(IReadOnlyList<PullRequestIndexRepository> Repositories, string? Failure);

/// <summary>Enumerates the repositories that administrators selected for the pull request list of a client.</summary>
public interface IPullRequestIndexRepositoryEnumerator
{
    /// <summary>Lists the selected repositories of the client with the coordinates its review jobs record.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The repositories, and the failure of any scope that could not be enumerated.</returns>
    Task<PullRequestIndexEnumeration> ListAsync(Guid clientId, CancellationToken ct);
}
