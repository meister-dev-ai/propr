// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>A merge request of a user that bypasses the branch policies of the target branch.</summary>
/// <param name="UserId">The user who requested the merge.</param>
/// <param name="ClientId">The client through which the user requested the merge.</param>
/// <param name="ClientName">The name of the client.</param>
/// <param name="Provider">The provider of the pull request.</param>
/// <param name="HostBaseUrl">The host of the pull request.</param>
/// <param name="RepositoryPath">The path of the repository, as the PR view shows it.</param>
/// <param name="Number">The number of the pull request.</param>
/// <param name="HeadSha">The head commit that the merge covers.</param>
/// <param name="Reason">The reason that the user entered for the bypass.</param>
public sealed record PullRequestPolicyBypass(
    Guid UserId,
    Guid ClientId,
    string ClientName,
    ScmProvider Provider,
    string HostBaseUrl,
    string RepositoryPath,
    int Number,
    string HeadSha,
    string Reason);

/// <summary>Records a bypass of branch policies in the audit history of the tenant of the client.</summary>
/// <remarks>
///     ProPR records the bypass before it sends the merge, so the entry stands for the request and also exists when the
///     provider refuses the merge. The outcome is in the application log.
/// </remarks>
public interface IPullRequestPolicyBypassAudit
{
    /// <summary>The event type of the entry in the audit history of the tenant.</summary>
    public const string EventType = "pull_request.policy_bypass";

    /// <summary>Writes the entry.</summary>
    /// <param name="bypass">The merge request with the bypass.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The client has no tenant, so ProPR cannot attribute the entry.</exception>
    Task RecordAsync(PullRequestPolicyBypass bypass, CancellationToken ct);
}
