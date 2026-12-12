// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>
///     A pull request of a client whose automatic reviews are suppressed until its head commit changes. The coordinates
///     are stored in the normalized form of the suppression key.
/// </summary>
public sealed class PullRequestReviewSuppressionRecord
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public string ProviderScopePath { get; set; } = string.Empty;
    public string ProviderProjectKey { get; set; } = string.Empty;
    public string RepositoryId { get; set; } = string.Empty;
    public int PullRequestId { get; set; }
    public string? HeadSha { get; set; }
    public Guid? SuppressedByUserId { get; set; }
    public DateTimeOffset SuppressedAt { get; set; }

    public ClientRecord? Client { get; set; }
}
