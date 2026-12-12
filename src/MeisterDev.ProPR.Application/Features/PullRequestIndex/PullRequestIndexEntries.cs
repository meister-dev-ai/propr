// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>
///     One repository of a client that the index lists pull requests for, with the coordinates that review jobs of
///     the client record for it.
/// </summary>
/// <param name="Id">The identifier of the source row.</param>
/// <param name="ClientId">The client.</param>
/// <param name="ConnectionId">The source control connection of the client that reaches the repository.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="ProviderScopePath">The scope coordinate that review jobs of the client record for the repository.</param>
/// <param name="ProviderProjectKey">The project coordinate that review jobs of the client record for the repository.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="RepositoryOwner">The owner, namespace or project of the repository.</param>
/// <param name="RepositoryPath">The path of the repository, such as acme/shop.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="OwnerDisplayName">The name of the owner as the UI shows it, such as the Azure DevOps project name.</param>
/// <param name="DisplayPath">The path of the repository as the UI shows it, such as Project/repository.</param>
/// <param name="Watermark">The newest update time of a pull request that the last complete refresh read.</param>
/// <param name="RefreshedAt">When the last refresh completed.</param>
/// <param name="NextRefreshAt">When the source may be refreshed again.</param>
/// <param name="LastFailure">The failure of the last refresh, if it failed.</param>
/// <param name="LeaseUntil">Until when a refresh holds the lease of the source, or null when no refresh holds it.</param>
/// <param name="DetailsFailure">Which reads of build status, votes, area paths and teams failed in the last refresh, or null when none failed.</param>
/// <param name="ScopeIds">
///     The enabled scopes of the client that listed the repository in the last complete enumeration that found it, plus
///     the scopes that later enumerations with a failure found. Two scopes can list the same repository, for example an
///     organization scope and a repository scope. A source stored before ProPR recorded the scopes has none until the
///     next enumeration finds the repository.
/// </param>
public sealed record PullRequestIndexSource(
    Guid Id,
    Guid ClientId,
    Guid ConnectionId,
    ScmProvider Provider,
    string HostBaseUrl,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string RepositoryOwner,
    string RepositoryPath,
    string RepositoryName,
    string OwnerDisplayName,
    string DisplayPath,
    DateTimeOffset? Watermark,
    DateTimeOffset? RefreshedAt,
    DateTimeOffset NextRefreshAt,
    string? LastFailure,
    DateTimeOffset? LeaseUntil = null,
    string? DetailsFailure = null,
    IReadOnlyList<Guid>? ScopeIds = null);

/// <summary>A repository that the enumeration of a client's scopes found, before it is stored as a source.</summary>
/// <param name="ConnectionId">The source control connection of the client that reaches the repository.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="ProviderScopePath">The scope coordinate that review jobs of the client record for the repository.</param>
/// <param name="ProviderProjectKey">The project coordinate that review jobs of the client record for the repository.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="RepositoryOwner">The owner, namespace or project of the repository.</param>
/// <param name="RepositoryPath">The path of the repository.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="OwnerDisplayName">The name of the owner as the UI shows it, such as the Azure DevOps project name.</param>
/// <param name="DisplayPath">The path of the repository as the UI shows it, such as Project/repository.</param>
/// <param name="ScopeIds">The enabled scopes of the client that listed the repository in this enumeration.</param>
public sealed record PullRequestIndexRepository(
    Guid ConnectionId,
    ScmProvider Provider,
    string HostBaseUrl,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    string RepositoryOwner,
    string RepositoryPath,
    string RepositoryName,
    string OwnerDisplayName,
    string DisplayPath,
    IReadOnlyList<Guid>? ScopeIds = null);

/// <summary>One stored pull request of one source.</summary>
/// <param name="SourceId">The source the pull request belongs to.</param>
/// <param name="Item">The pull request as the provider listed it.</param>
/// <param name="BuildStatus">The build status of the head, as the last detail read found it.</param>
/// <param name="Reviewers">The reviewers with their votes, from the list or from the last detail read.</param>
/// <param name="DetailsAt">When the details were last read successfully, or null when they were never read.</param>
/// <param name="DetailsHeadSha">The head commit that the last successful detail read was for.</param>
/// <param name="DetailsUpdatedAt">The update time of the pull request that the last successful detail read was for.</param>
/// <param name="DetailsAttemptedAt">When the details were last requested, whether the request succeeded or failed.</param>
/// <param name="HeadSeenAt">
///     When ProPR first listed the current head commit. For a pull request that ProPR lists for the first time this is
///     its update time.
/// </param>
/// <param name="Classification">
///     The area paths and teams from the work items linked to the pull request, as the last successful read found them, or
///     null when they were never read. Only Azure DevOps pull requests have them.
/// </param>
/// <param name="ClassificationAttemptedAt">When ProPR last tried to read the linked work items, whether the read succeeded or failed.</param>
public sealed record PullRequestIndexEntry(
    Guid SourceId,
    PullRequestIndexItem Item,
    PullRequestBuildStatus BuildStatus,
    IReadOnlyList<PullRequestIndexReviewer> Reviewers,
    DateTimeOffset? DetailsAt,
    string? DetailsHeadSha,
    DateTimeOffset? DetailsUpdatedAt = null,
    DateTimeOffset? DetailsAttemptedAt = null,
    DateTimeOffset? HeadSeenAt = null,
    PullRequestIndexClassification? Classification = null,
    DateTimeOffset? ClassificationAttemptedAt = null);

/// <summary>A stored pull request together with its source, as a query returns it.</summary>
/// <param name="Source">The source of the pull request.</param>
/// <param name="Entry">The pull request.</param>
public sealed record PullRequestIndexRow(PullRequestIndexSource Source, PullRequestIndexEntry Entry);

/// <summary>The state of the index for one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="SourcesRefreshedAt">When the repositories of the client's scopes were last enumerated.</param>
/// <param name="NextSourcesRefreshAt">When the repositories may be enumerated again.</param>
/// <param name="ForcedAt">When a user last forced a refresh of the client's pull requests.</param>
/// <param name="LastFailure">The failure of the last enumeration, if it failed.</param>
/// <param name="LeaseUntil">Until when an enumeration holds the lease of the client, or null when no enumeration holds it.</param>
public sealed record PullRequestIndexClientState(
    Guid ClientId,
    DateTimeOffset? SourcesRefreshedAt,
    DateTimeOffset NextSourcesRefreshAt,
    DateTimeOffset? ForcedAt,
    string? LastFailure,
    DateTimeOffset? LeaseUntil = null);
