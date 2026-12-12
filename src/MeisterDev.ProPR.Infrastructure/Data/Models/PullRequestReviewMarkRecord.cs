// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>
///     A file that one user marked as reviewed on one pull request in one client, with the head commit of the mark and the
///     diff version of the file at that commit.
/// </summary>
public sealed class PullRequestReviewMarkRecord : IPullRequestUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid ClientId { get; set; }
    public ScmProvider Provider { get; set; }

    /// <summary>The host without case and without a trailing slash.</summary>
    public string HostBaseUrl { get; set; } = string.Empty;

    /// <summary>The repository identifier without case.</summary>
    public string RepositoryId { get; set; } = string.Empty;

    public int Number { get; set; }

    /// <summary>The path of the file at the head commit of the mark.</summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>The head commit of the revision at which the user marked the file, in lower case.</summary>
    public string HeadSha { get; set; } = string.Empty;

    /// <summary>
    ///     A SHA-256 of the kind of change, the old path and the diff version of the file in the file list at the head
    ///     commit of the mark, in lower-case hexadecimal, or null when the file list held no diff version.
    /// </summary>
    public string? DiffVersion { get; set; }

    public DateTimeOffset MarkedAt { get; set; }

    public AppUserRecord? User { get; set; }
    public ClientRecord? Client { get; set; }
}
