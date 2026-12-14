// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The combined vote of the reviewers of a pull request.</summary>
public enum PullRequestVoteSummary
{
    /// <summary>No reviewer has voted.</summary>
    None = 0,

    /// <summary>At least one reviewer approved, and nobody requested changes or waits for the author.</summary>
    Approved = 1,

    /// <summary>At least one reviewer waits for the author, and nobody requested changes.</summary>
    WaitingForAuthor = 2,

    /// <summary>At least one reviewer requested changes.</summary>
    ChangesRequested = 3,
}

/// <summary>The clients whose pull requests a caller lists and refreshes.</summary>
/// <param name="Roles">The roles of the user per client, or null for a platform administrator.</param>
/// <param name="ContentClients">
///     For a platform administrator, the clients whose content the administrator may read: the clients of the System
///     tenant and the clients an elevation covers. Null for every other caller, whose roles decide.
/// </param>
public sealed record PullRequestHubCaller(IReadOnlyDictionary<Guid, ClientRole>? Roles, IReadOnlyCollection<Guid>? ContentClients)
{
    /// <summary>A user who reaches the clients of the given roles.</summary>
    public static PullRequestHubCaller WithRoles(IReadOnlyDictionary<Guid, ClientRole> roles) => new(roles, null);

    /// <summary>A platform administrator who may read the content of the given clients.</summary>
    public static PullRequestHubCaller PlatformAdministrator(IReadOnlyCollection<Guid> contentClients) => new(null, contentClients);

    /// <summary>Whether the caller reaches the client.</summary>
    public bool Reaches(Guid clientId) =>
        this.Roles?.ContainsKey(clientId) ?? this.ContentClients?.Contains(clientId) ?? false;
}

/// <summary>The filter of the pull request list. Null or empty members do not filter.</summary>
/// <param name="ClientId">The client whose pull requests are listed.</param>
/// <param name="States">The states to list.</param>
/// <param name="Providers">The provider families to list.</param>
/// <param name="Owner">The owner, namespace or project of the repository, as the UI shows it.</param>
/// <param name="Repositories">The paths of the repositories, as the UI shows them.</param>
/// <param name="Authors">The logins of the authors.</param>
/// <param name="Votes">The combined votes to list.</param>
/// <param name="Search">Text that the title, the repository path, the author, the source branch or the number contains.</param>
/// <param name="Limit">The most pull requests to return.</param>
/// <param name="AreaPath">An Azure DevOps area path; the list also shows the pull requests of the paths below it.</param>
/// <param name="Team">The identifier of an Azure DevOps team.</param>
/// <param name="SourceIds">The sources of the index to read. Null reads every source of the clients, and an empty collection lists nothing.</param>
/// <param name="Offset">The number of matching pull requests to skip.</param>
public sealed record PullRequestHubQuery(
    Guid? ClientId,
    IReadOnlyCollection<CodeReviewState>? States,
    IReadOnlyCollection<ScmProvider>? Providers,
    string? Owner,
    IReadOnlyCollection<string>? Repositories,
    IReadOnlyCollection<string>? Authors,
    IReadOnlyCollection<PullRequestVoteSummary>? Votes,
    string? Search,
    int Limit,
    string? AreaPath = null,
    string? Team = null,
    IReadOnlyCollection<Guid>? SourceIds = null,
    int Offset = 0);

/// <summary>The latest review job of a pull request in one of the clients that reach it.</summary>
/// <param name="JobId">The review job.</param>
/// <param name="ClientId">The client of the job.</param>
/// <param name="Status">The status of the job.</param>
/// <param name="SubmittedAt">When the job was submitted.</param>
/// <param name="HeadSha">The head commit the job reviews, when the provider names one.</param>
public sealed record PullRequestHubReview(Guid JobId, Guid ClientId, JobStatus Status, DateTimeOffset SubmittedAt, string? HeadSha);

/// <summary>Whether review jobs of a pull request in one client have not finished.</summary>
/// <param name="HasActiveReview">
///     Whether a review job of the pull request in the client is queued, running, or held for budget or admission. The
///     stop of the reviews of a pull request stops every such job, so the views offer the stop while this is true.
/// </param>
/// <param name="HasRunningReview">
///     Whether one of these jobs is queued, running or waiting for admission. Such a job changes its status without an
///     action of a user, so the views read the pull request again while this is true. A job held by a budget waits for
///     an administrator.
/// </param>
public sealed record PullRequestReviewActivity(bool HasActiveReview, bool HasRunningReview)
{
    /// <summary>The statuses of a review job that has not finished. The stop of the reviews of a pull request stops these jobs.</summary>
    public static IReadOnlyList<JobStatus> ActiveStatuses { get; } =
        [JobStatus.Pending, JobStatus.Processing, JobStatus.BudgetHeld, JobStatus.BudgetExceeded, JobStatus.AdmissionHeld];

    /// <summary>The statuses of a review job that changes its status without an action of a user.</summary>
    public static IReadOnlyList<JobStatus> RunningStatuses { get; } = [JobStatus.Pending, JobStatus.Processing, JobStatus.AdmissionHeld];

    /// <summary>The activity of a pull request whose review jobs have all finished.</summary>
    public static PullRequestReviewActivity None { get; } = new(false, false);

    /// <summary>Derives the activity from the statuses of the review jobs of a pull request in one client.</summary>
    /// <param name="statuses">The statuses of the jobs.</param>
    public static PullRequestReviewActivity From(IEnumerable<JobStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        var list = statuses.ToList();
        return new PullRequestReviewActivity(list.Any(ActiveStatuses.Contains), list.Any(RunningStatuses.Contains));
    }
}

/// <summary>
///     The rule by which a review job belongs to a pull request in a client. The pull request list and the PR view decide
///     with it whether to offer Stop, and the stop of the reviews of a pull request selects its jobs with it, so the stop
///     reaches every job for which the views offered it.
/// </summary>
/// <remarks>
///     <para>
///         A job belongs to the pull request when its client, provider and number match, its repository identifier
///         matches without case and surrounding spaces, and it ran on the host of the pull request. Every job that ProPR
///         creates records its host. A job from before the host was recorded is on the host when its scope coordinate is
///         the address of the host or begins with it. Repository identifiers and pull request numbers repeat across the
///         hosts of one provider, so a job on another host belongs to another pull request.
///     </para>
///     <para>
///         When the repository identifier names one repository on its host, the scope and project coordinates of the job
///         are not compared, because a crawl or webhook configuration can write them in another spelling. The identifier
///         names one repository when the pull request index lists the repository, because the index records the
///         identifier of the provider, and when the identifier is a GUID, which Azure DevOps assigns to each repository.
///         Any other identifier can be a bare repository name, which repeats across the projects of one Azure DevOps
///         organization and across the owners of one host. The job then also has to share the scope and the project
///         coordinate of the pull request, compared without case, surrounding spaces and a trailing slash on the scope.
///     </para>
/// </remarks>
public static class PullRequestReviewMatch
{
    /// <summary>Whether the job belongs to the pull request.</summary>
    /// <param name="job">The review job.</param>
    /// <param name="clientId">The client of the pull request.</param>
    /// <param name="provider">The provider of the pull request.</param>
    /// <param name="hostBaseUrl">The host of the pull request.</param>
    /// <param name="repositoryId">The repository identifier of the pull request.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="scope">
    ///     The scope and project coordinates that the job has to share, from <see cref="ScopeToCompare" />; null when the
    ///     repository identifier names one repository on its host.
    /// </param>
    public static bool IsJobOf(
        PullRequestLatestReview job,
        Guid clientId,
        ScmProvider provider,
        string hostBaseUrl,
        string repositoryId,
        int number,
        PullRequestRepositoryScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.ClientId == clientId
               && job.Provider == provider
               && job.PullRequestNumber == number
               && RepositoryKey(job.RepositoryId) == RepositoryKey(repositoryId)
               && IsOnHost(job, hostBaseUrl)
               && (scope is null || (job.ProviderScopePath is not null && job.ProviderProjectKey is not null &&
                                     SameScope(job.ProviderScopePath, scope.ProviderScopePath) &&
                                     SameProject(job.ProviderProjectKey, scope.ProviderProjectKey)));
    }

    /// <summary>
    ///     The scope and project coordinates that a job has to share with the pull request, or null when the repository
    ///     identifier names one repository on its host: the pull request index lists the repository, or the identifier is
    ///     a GUID, as <see cref="Interfaces.PullRequestReviewSuppressionKey.NamesOneRepositoryOnItsHost" /> decides it.
    /// </summary>
    /// <param name="listedByIndex">Whether the pull request index lists the repository under these coordinates.</param>
    /// <param name="providerScopePath">The scope coordinate of the pull request in the client.</param>
    /// <param name="providerProjectKey">The project coordinate of the pull request in the client.</param>
    /// <param name="repositoryId">The repository identifier of the pull request in the client.</param>
    public static PullRequestRepositoryScope? ScopeToCompare(bool listedByIndex, string providerScopePath, string providerProjectKey, string repositoryId) =>
        listedByIndex || Guid.TryParse(repositoryId.Trim(), out _) ? null : new PullRequestRepositoryScope(providerScopePath, providerProjectKey);

    /// <summary>Whether two scope coordinates are equal without case, surrounding spaces and a trailing slash.</summary>
    /// <param name="scope">A scope coordinate.</param>
    /// <param name="other">The other scope coordinate.</param>
    public static bool SameScope(string scope, string other) =>
        string.Equals(scope.Trim().TrimEnd('/'), other.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether two project coordinates are equal without case and surrounding spaces.</summary>
    /// <param name="project">A project coordinate.</param>
    /// <param name="other">The other project coordinate.</param>
    public static bool SameProject(string project, string other) =>
        string.Equals(project.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The repository identifier as the rule compares it: without case and surrounding spaces. Only the space character
    ///     is trimmed, because the queries trim the stored identifier with the trim function of PostgreSQL, which removes
    ///     spaces and no other whitespace.
    /// </summary>
    /// <param name="repositoryId">The repository identifier.</param>
    public static string RepositoryKey(string repositoryId) => repositoryId.Trim(' ').ToLowerInvariant();

    /// <summary>The host as the rule compares it: without case, surrounding spaces and a trailing slash.</summary>
    /// <param name="hostBaseUrl">The address of the host.</param>
    public static string HostKey(string hostBaseUrl) => hostBaseUrl.Trim().TrimEnd('/').ToLowerInvariant();

    private static bool IsOnHost(PullRequestLatestReview job, string hostBaseUrl)
    {
        var host = HostKey(hostBaseUrl);
        if (job.HostBaseUrl is not null)
        {
            return HostKey(job.HostBaseUrl) == host;
        }

        var scope = job.ProviderScopePath?.Trim().ToLowerInvariant();
        return scope is not null && (scope.TrimEnd('/') == host || scope.StartsWith(host + "/", StringComparison.Ordinal));
    }
}

/// <summary>The scope and project coordinates of a pull request in a client.</summary>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
public sealed record PullRequestRepositoryScope(string ProviderScopePath, string ProviderProjectKey);

/// <summary>A client that reaches a pull request, with the coordinates its review jobs record for it.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Role">The role of the user in the client, or null for a platform administrator.</param>
/// <param name="ProviderScopePath">The scope coordinate of the client's review jobs.</param>
/// <param name="ProviderProjectKey">The project coordinate of the client's review jobs.</param>
/// <param name="RepositoryId">The repository coordinate of the client's review jobs.</param>
/// <param name="LatestReview">The latest review job of the pull request in this client.</param>
/// <param name="AutomaticReviewsSuppressed">
///     Whether a user stopped the review of the pull request in this client and the pull request index has seen no other
///     head commit since the stop, so the crawl and the webhooks of the client create no review of it.
/// </param>
/// <param name="ReviewActivity">
///     Whether review jobs of the pull request in this client have not finished. The latest review can have finished
///     while an older review still runs, so the list decides the stop from this value and not from the latest review.
/// </param>
public sealed record PullRequestHubClient(
    Guid ClientId,
    string ClientName,
    ClientRole? Role,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    PullRequestHubReview? LatestReview = null,
    bool AutomaticReviewsSuppressed = false,
    PullRequestReviewActivity? ReviewActivity = null);

/// <summary>One pull request of the list, merged across the clients that reach it.</summary>
/// <param name="Key">The identity of the pull request: provider, host, repository and number.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="HostBaseUrl">The base address of the host.</param>
/// <param name="Owner">The owner, namespace or project of the repository, as the UI shows it.</param>
/// <param name="RepositoryPath">The path of the repository, as the UI shows it.</param>
/// <param name="RepositoryName">The name of the repository.</param>
/// <param name="Item">The pull request as the provider listed it.</param>
/// <param name="BuildStatus">The build status of the head.</param>
/// <param name="Reviewers">The reviewers with their votes.</param>
/// <param name="Votes">The combined vote of the reviewers.</param>
/// <param name="Clients">The clients that reach the pull request.</param>
/// <param name="LatestReview">The latest review job of the pull request in any of these clients.</param>
/// <param name="AreaPaths">The area paths of the work items linked to an Azure DevOps pull request, from every copy.</param>
/// <param name="Teams">The teams that own these area paths, from every copy.</param>
public sealed record PullRequestHubItem(
    string Key,
    ScmProvider Provider,
    string HostBaseUrl,
    string Owner,
    string RepositoryPath,
    string RepositoryName,
    PullRequestIndexItem Item,
    PullRequestBuildStatus BuildStatus,
    IReadOnlyList<PullRequestIndexReviewer> Reviewers,
    PullRequestVoteSummary Votes,
    IReadOnlyList<PullRequestHubClient> Clients,
    PullRequestHubReview? LatestReview,
    IReadOnlyList<string>? AreaPaths = null,
    IReadOnlyList<PullRequestIndexTeam>? Teams = null);

/// <summary>The state of the index of one client, as the list shows it.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ClientName">The display name of the client.</param>
/// <param name="Repositories">How many repositories the index lists pull requests for.</param>
/// <param name="RefreshedAt">
///     When the oldest of the repositories that were read at least once was last refreshed. For a client without
///     repositories, it is the time when the repositories of the client were last listed. It is null while the client has
///     repositories of which none was read yet, and while the repositories of the client were never listed.
/// </param>
/// <param name="Refreshing">
///     Whether a refresh of the client or one of its repositories is queued in this instance, or holds an unexpired lease
///     in any instance.
/// </param>
/// <param name="Failures">
///     The failures of the last enumeration, of the last refresh of each repository, and of the reads of build status and
///     votes in that refresh. The list holds at most five failures.
/// </param>
/// <param name="FailureCount">How many distinct failures the client has, including those beyond the list.</param>
/// <param name="SelectedRepositories">How many repositories an administrator selected for the pull request list of the client.</param>
public sealed record PullRequestHubClientStatus(
    Guid ClientId,
    string ClientName,
    int Repositories,
    DateTimeOffset? RefreshedAt,
    bool Refreshing,
    IReadOnlyList<string> Failures,
    int FailureCount,
    int SelectedRepositories = 0);

/// <summary>
///     The owners, repository paths and authors of the pull requests of the listed clients in the selected states and
///     provider families, for the filter choices.
/// </summary>
/// <param name="Owners">The owners, namespaces and projects.</param>
/// <param name="Repositories">The repository paths.</param>
/// <param name="Authors">The authors.</param>
/// <param name="AreaPaths">The Azure DevOps area paths of the linked work items, with the paths above them.</param>
/// <param name="Teams">The Azure DevOps teams that own these area paths.</param>
public sealed record PullRequestHubFacets(
    IReadOnlyList<string> Owners,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<PullRequestIndexPerson> Authors,
    IReadOnlyList<string>? AreaPaths = null,
    IReadOnlyList<PullRequestIndexTeam>? Teams = null);

/// <summary>The pull request list.</summary>
/// <param name="Items">The pull requests that match the filter, newest change first.</param>
/// <param name="Total">How many pull requests match the filter.</param>
/// <param name="Clients">The state of the index of each client that was read.</param>
/// <param name="Facets">The filter choices.</param>
public sealed record PullRequestHubList(
    IReadOnlyList<PullRequestHubItem> Items,
    int Total,
    IReadOnlyList<PullRequestHubClientStatus> Clients,
    PullRequestHubFacets Facets);

/// <summary>The result of a forced refresh of one client.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="Forced">Whether the refresh was forced; false when the last forced refresh is too recent.</param>
/// <param name="RetryAt">When a forced refresh is possible again, when it was refused.</param>
public sealed record PullRequestHubForceResult(Guid ClientId, bool Forced, DateTimeOffset? RetryAt);
