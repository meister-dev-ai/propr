// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>Timing and limits of the pull request index.</summary>
public sealed class PullRequestIndexOptions
{
    /// <summary>The shortest time between two refreshes of the pull requests of one repository.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The shortest time between two enumerations of the repositories of one client.</summary>
    public TimeSpan RepositoryRefreshInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The shortest time between two forced refreshes of one client.</summary>
    public TimeSpan ForcedRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How far back the index reads pull requests. A pull request in any state that last changed before this window is
    ///     not read, gets no build status, votes or work items read, and is removed from the index. It is also how long the
    ///     index keeps the pull requests of a repository after its last refresh without a failure.
    /// </summary>
    public TimeSpan History { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    ///     How often each instance removes the pull requests that are older than <see cref="History" />, also when nobody
    ///     opens the list.
    /// </summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     How long a refresh holds its lease before another instance may take the client or the source over. A refresh
    ///     that runs longer than this stores nothing once another refresh has taken the lease.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    ///     The number of pull requests after which a refresh of a repository reads no further page. The refresh keeps
    ///     the page it has read, so it can hold up to one page more. The pull requests that the provider lists after this
    ///     point are not read: the changes with the oldest update time for GitHub, GitLab and Forgejo, and the completed
    ///     and abandoned pull requests for Azure DevOps, which lists every active pull request first.
    /// </summary>
    public int MaxPullRequestsPerRefresh { get; set; } = 2000;

    /// <summary>The most pull requests whose build status and votes one refresh of a repository reads.</summary>
    public int MaxDetailsPerRefresh { get; set; } = 50;

    /// <summary>
    ///     How long after a change of an open pull request without a build status ProPR reads the build status again on
    ///     every refresh, so a build that CI starts after a push is shown.
    /// </summary>
    public TimeSpan BuildStartWindow { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     How long ProPR waits before it reads a succeeded or failed build of an open pull request again. CI can run a
    ///     build again for the same head commit, and the new result changes neither the head nor the update time of the
    ///     pull request.
    /// </summary>
    public TimeSpan FinishedBuildRecheckInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     How long after the last change of an open pull request ProPR reads a succeeded or failed build again, every
    ///     <see cref="FinishedBuildRecheckInterval" />. These reads come after every other detail read of a refresh.
    /// </summary>
    public TimeSpan FinishedBuildRecheckWindow { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    ///     How long one call of a provider in a refresh may take: one page of the list, or the build status and votes of
    ///     one pull request, each with the read of the response. A call that takes longer fails the refresh of the
    ///     repository, which records the failure and releases its lease.
    /// </summary>
    public TimeSpan ProviderCallTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     How long the index leaves the repositories of a connection alone after the provider limited the rate of its
    ///     requests without naming a wait time in a Retry-After header.
    /// </summary>
    public TimeSpan ThrottleDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The longest wait that the index accepts from a Retry-After header, so a wrong header cannot stop the list for days.</summary>
    public TimeSpan MaxThrottleDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     How long ProPR keeps the area paths and teams of an open Azure DevOps pull request before it reads the linked work
    ///     items again. A change of the head or of the update time makes the read due earlier. Zero reads them on every
    ///     refresh.
    /// </summary>
    public TimeSpan ClassificationInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The most pull requests whose linked work items one refresh of a repository reads.</summary>
    public int MaxClassificationsPerRefresh { get; set; } = 200;

    /// <summary>How long ProPR keeps the team field values of the teams of an Azure DevOps project.</summary>
    public TimeSpan TeamAreaCacheDuration { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How many refreshes run at once in one instance.</summary>
    public int Concurrency { get; set; } = 4;
}
