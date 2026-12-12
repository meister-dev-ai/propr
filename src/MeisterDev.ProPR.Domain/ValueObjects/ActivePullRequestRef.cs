// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>
///     Lightweight reference to an active pull request, used during mention scanning.
/// </summary>
/// <param name="OrganizationUrl">ADO organization URL.</param>
/// <param name="ProjectId">ADO project identifier.</param>
/// <param name="RepositoryId">ADO repository identifier.</param>
/// <param name="PullRequestId">ADO pull request number.</param>
/// <param name="LastUpdatedAt">When the pull request was last updated in ADO.</param>
public sealed record ActivePullRequestRef(
    string OrganizationUrl,
    string ProjectId,
    string RepositoryId,
    int PullRequestId,
    DateTimeOffset LastUpdatedAt);
