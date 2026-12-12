// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Reads the readiness of a pull request of one provider family with the connection of the client: the state, the
///     reviewers and their votes, whether the provider can merge the pull request now and what blocks it, and the merge
///     options of the repository.
/// </summary>
/// <remarks>
///     The reader uses the connection named in the target, as the live read of the PR view does, so the personal token of
///     a user never widens what ProPR reads. ProPR reads no permission of the user at the provider. Every failure is
///     reported as <see cref="PullRequestViewReadException" />.
/// </remarks>
public interface IPullRequestReadinessReader
{
    /// <summary>The provider family this reader reads.</summary>
    ScmProvider Provider { get; }

    /// <summary>Reads the readiness of the pull request.</summary>
    /// <param name="target">The pull request, as the live read of the PR view addresses it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="PullRequestViewReadException">The provider did not answer the read.</exception>
    Task<PullRequestReadiness> ReadReadinessAsync(PullRequestViewTarget target, CancellationToken ct);
}
