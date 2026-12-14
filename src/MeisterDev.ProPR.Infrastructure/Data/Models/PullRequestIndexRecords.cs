// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>The state of the pull request index of one client: the enumeration of its repositories and the forced refresh.</summary>
public sealed class PullRequestIndexClientRecord
{
    public Guid ClientId { get; set; }
    public DateTimeOffset? SourcesRefreshedAt { get; set; }
    public DateTimeOffset NextSourcesRefreshAt { get; set; }
    public DateTimeOffset? ForcedAt { get; set; }
    public Guid? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastFailure { get; set; }

    public ClientRecord? Client { get; set; }
}

/// <summary>One repository of a client whose pull requests the index lists.</summary>
public sealed class PullRequestIndexSourceRecord
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid ConnectionId { get; set; }
    public ScmProvider Provider { get; set; }
    public string HostBaseUrl { get; set; } = string.Empty;
    public string ProviderScopePath { get; set; } = string.Empty;
    public string ProviderProjectKey { get; set; } = string.Empty;
    public string RepositoryId { get; set; } = string.Empty;
    public string RepositoryOwner { get; set; } = string.Empty;
    public string RepositoryPath { get; set; } = string.Empty;
    public string RepositoryName { get; set; } = string.Empty;
    public string OwnerDisplayName { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;
    public DateTimeOffset? Watermark { get; set; }

    /// <summary>When an enumeration first found the repository; the prune counts from it until a refresh succeeds.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RefreshedAt { get; set; }
    public DateTimeOffset NextRefreshAt { get; set; }
    public Guid? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastFailure { get; set; }
    public string? DetailsFailure { get; set; }

    /// <summary>
    ///     Until when no refresh of the source starts, because the provider limited the rate of requests of its connection.
    ///     A forced refresh does not shorten this time.
    /// </summary>
    public DateTimeOffset? ThrottledUntil { get; set; }

    /// <summary>The enabled scopes of the client that listed the repository in the last enumeration that found it.</summary>
    public List<Guid> ScopeIds { get; set; } = [];

    public ClientRecord? Client { get; set; }
    public ClientScmConnectionRecord? Connection { get; set; }
    public ICollection<PullRequestIndexEntryRecord> Entries { get; set; } = [];
}

/// <summary>One pull request of one repository in the index.</summary>
public sealed class PullRequestIndexEntryRecord
{
    public Guid SourceId { get; set; }
    public int Number { get; set; }
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public CodeReviewState State { get; set; }
    public string? AuthorLogin { get; set; }
    public string? AuthorName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? SourceBranch { get; set; }
    public string? TargetBranch { get; set; }
    public string? HeadSha { get; set; }
    public string? ProviderRevisionId { get; set; }
    public string? WebUrl { get; set; }
    public PullRequestBuildStatus BuildStatus { get; set; }

    /// <summary>Whether the provider list carried the reviewers, so the next refresh takes them from the list again.</summary>
    public bool ReviewersFromList { get; set; }

    /// <summary>The reviewers with their votes, as JSON.</summary>
    public string Reviewers { get; set; } = "[]";

    /// <summary>The combined vote of the reviewers, stored so the list filters by it in the query.</summary>
    public PullRequestVoteSummary VoteSummary { get; set; }

    public DateTimeOffset? DetailsAt { get; set; }
    public string? DetailsHeadSha { get; set; }
    public DateTimeOffset? DetailsUpdatedAt { get; set; }
    public DateTimeOffset? DetailsAttemptedAt { get; set; }
    public DateTimeOffset? HeadSeenAt { get; set; }

    /// <summary>The area paths of the linked work items, or null when they were never read.</summary>
    public List<string>? AreaPaths { get; set; }

    /// <summary>The teams that own these area paths, as JSON, or null when they were never read.</summary>
    public string? Teams { get; set; }

    public DateTimeOffset? ClassifiedAt { get; set; }
    public string? ClassifiedHeadSha { get; set; }
    public DateTimeOffset? ClassifiedUpdatedAt { get; set; }
    public DateTimeOffset? ClassificationAttemptedAt { get; set; }

    public PullRequestIndexSourceRecord? Source { get; set; }
}

/// <summary>
///     A repository that an administrator selected for the pull request list of a client, in one scope of an SCM connection.
///     The enumeration of the index reads the coordinates and the names from here and makes no provider request.
/// </summary>
public sealed class PullRequestListRepositoryRecord
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid ScopeId { get; set; }
    public string ProviderScopePath { get; set; } = string.Empty;
    public string ProviderProjectKey { get; set; } = string.Empty;
    public string RepositoryId { get; set; } = string.Empty;
    public string RepositoryOwner { get; set; } = string.Empty;
    public string RepositoryPath { get; set; } = string.Empty;
    public string RepositoryName { get; set; } = string.Empty;
    public string OwnerDisplayName { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public ClientRecord? Client { get; set; }
    public ClientScmScopeRecord? Scope { get; set; }
}
