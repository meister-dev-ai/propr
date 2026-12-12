// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>
///     The temporary copy of one pull request that the PR view read live for one client with one source control
///     connection. The row holds the revision, the summary of the conversation, the read times, the view time and the
///     lease of the provider read; the content is in the encrypted parts.
/// </summary>
public sealed class PullRequestViewCopyRecord
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid ConnectionId { get; set; }
    public ScmProvider Provider { get; set; }

    /// <summary>The host without case and without a trailing slash.</summary>
    public string HostBaseUrl { get; set; } = string.Empty;

    /// <summary>The repository identifier without case.</summary>
    public string RepositoryId { get; set; } = string.Empty;

    public int Number { get; set; }
    public string? HeadSha { get; set; }
    public string? BaseSha { get; set; }
    public int? Iteration { get; set; }
    public DateTimeOffset? OverviewReadAt { get; set; }
    public DateTimeOffset? ThreadsReadAt { get; set; }
    public int? ThreadCount { get; set; }
    public int? CommentCount { get; set; }
    public DateTimeOffset? NewestActivityAt { get; set; }
    public string? ThreadStamp { get; set; }
    public string? OverviewStamp { get; set; }
    public DateTimeOffset LastViewedAt { get; set; }
    public DateTimeOffset? ForcedAt { get; set; }
    public Guid? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public ClientRecord? Client { get; set; }
    public ClientScmConnectionRecord? Connection { get; set; }
    public ICollection<PullRequestViewCopyPartRecord> Parts { get; set; } = [];
}

/// <summary>One part of a temporary copy: the overview, the conversation, the file list of a revision or one diff.</summary>
public sealed class PullRequestViewCopyPartRecord
{
    public Guid Id { get; set; }
    public Guid CopyId { get; set; }
    public string Kind { get; set; } = string.Empty;

    /// <summary>The revision of a file list or a diff; empty for the overview and the conversation.</summary>
    public string RevisionKey { get; set; } = string.Empty;

    /// <summary>
    ///     The head commit of the earlier revision that a file list or a diff compares with; empty for every change of the
    ///     pull request and for the other parts.
    /// </summary>
    public string CompareTo { get; set; } = string.Empty;

    /// <summary>The path of the file of a diff; empty for the other parts.</summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>The content encrypted with the purpose <c>pull-request-view-copy</c>, or null when it exceeded a size limit.</summary>
    public string? Content { get; set; }

    /// <summary>The size of the content in plain text, in bytes, also when it was not stored.</summary>
    public long SizeBytes { get; set; }

    public DateTimeOffset ReadAt { get; set; }

    public PullRequestViewCopyRecord? Copy { get; set; }
}
