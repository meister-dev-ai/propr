// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>A row that a user stored for a pull request in a client, with the host and the repository without case.</summary>
internal interface IPullRequestUserRecord
{
    Guid UserId { get; }
    Guid ClientId { get; }
    ScmProvider Provider { get; }
    string HostBaseUrl { get; }
    string RepositoryId { get; }
    int Number { get; }
}
