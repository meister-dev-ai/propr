// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Features.PullRequestIndex;

/// <summary>The filter of the pull request list. Null or empty members other than the clients do not filter.</summary>
/// <param name="ClientIds">The clients to read; an empty collection reads nothing.</param>
/// <param name="States">The states to list.</param>
/// <param name="Providers">The provider families to list.</param>
/// <param name="Owner">The owner, namespace or project of the repository, as the UI shows it; compared without case.</param>
/// <param name="Repositories">The paths of the repositories, as the UI shows them; compared without case.</param>
/// <param name="Authors">The logins of the authors; compared without case.</param>
/// <param name="Votes">The combined votes to list.</param>
/// <param name="Search">Text that the title, the repository path, the author or the source branch contains, or the number.</param>
/// <param name="Limit">The most pull requests to return, newest change first.</param>
/// <param name="AreaPath">
///     An Azure DevOps area path; a pull request matches when one of its copies carries this path or a path below it.
///     Compared without case.
/// </param>
/// <param name="Team">The identifier of an Azure DevOps team; a pull request matches when one of its copies carries the team.</param>
/// <param name="SourceIds">The sources to read. Null reads every source of the clients, and an empty collection reads nothing.</param>
/// <param name="Offset">The number of matching pull requests to skip.</param>
public sealed record PullRequestIndexFilter(
    IReadOnlyCollection<Guid> ClientIds,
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

/// <summary>One page of the pull request list.</summary>
/// <param name="PullRequests">
///     The pull requests, newest change first. Each pull request holds the stored copy of every client that reaches it,
///     the copy that the list shows first.
/// </param>
/// <param name="Total">How many pull requests match the filter.</param>
public sealed record PullRequestIndexListPage(IReadOnlyList<IReadOnlyList<PullRequestIndexRow>> PullRequests, int Total);

/// <summary>A source of a client that lists the repository of a pull request, with the stored pull request when there is one.</summary>
/// <param name="Source">The source.</param>
/// <param name="Entry">The stored pull request, or null when the index of the source does not list it.</param>
public sealed record PullRequestIndexMatch(PullRequestIndexSource Source, PullRequestIndexEntry? Entry);

/// <summary>What the completion of a refresh stored.</summary>
public enum PullRequestIndexCompletion
{
    /// <summary>Another owner holds the lease, so nothing was stored.</summary>
    LeaseLost,

    /// <summary>The result was stored, and the next refresh is due at the time the caller passed.</summary>
    Stored,

    /// <summary>
    ///     The result was stored, and a user forced a refresh while this one ran, so the next refresh is due now. The
    ///     refresh that ran may have read the provider before the change the user wants to see.
    /// </summary>
    StoredAndForced,
}

/// <summary>
///     Stores the pull request index: the state per client, the repositories per client (sources) and the pull
///     requests per source. A refresh of a client or a source holds a lease until it completes or the lease expires.
///     While the lease lasts, no other refresh of the same client or source starts. A refresh that runs longer than its
///     lease can overlap with the next one, and its completion then stores nothing.
/// </summary>
public interface IPullRequestIndexStore
{
    /// <summary>Reads the state of the given clients; a client without a stored state is missing from the result.</summary>
    Task<IReadOnlyList<PullRequestIndexClientState>> GetClientStatesAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct);

    /// <summary>
    ///     Takes the lease for enumerating the repositories of a client when the enumeration is due and no other owner
    ///     holds the lease.
    /// </summary>
    /// <returns>True when the caller holds the lease until <paramref name="leaseUntil" />.</returns>
    Task<bool> TryLeaseClientAsync(Guid clientId, Guid owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct);

    /// <summary>
    ///     Stores the repositories that the enumeration found and releases the lease. Adds new sources and keeps
    ///     existing ones. Each source that the enumeration found takes the scopes that listed it in this enumeration. A
    ///     complete enumeration also removes the sources it no longer found, together with their pull requests; an
    ///     enumeration with a failure removes nothing, keeps the scopes of the sources it did not find and records the
    ///     failure. Does nothing when the caller
    ///     no longer holds the lease. When a user forced a refresh after <paramref name="leasedAt" />, the enumeration
    ///     stays due.
    /// </summary>
    Task<PullRequestIndexCompletion> CompleteClientAsync(
        Guid clientId,
        Guid owner,
        PullRequestIndexEnumeration enumeration,
        DateTimeOffset leasedAt,
        DateTimeOffset now,
        DateTimeOffset nextRefreshAt,
        CancellationToken ct);

    /// <summary>Reads the sources of the given clients, or of every client when null; an empty collection reads nothing.</summary>
    Task<IReadOnlyList<PullRequestIndexSource>> ListSourcesAsync(IReadOnlyCollection<Guid>? clientIds, CancellationToken ct);

    /// <summary>Reads the sources of a client for the repository with the given provider identifier, compared without case.</summary>
    Task<IReadOnlyList<PullRequestIndexSource>> FindSourcesAsync(Guid clientId, string repositoryId, CancellationToken ct);

    /// <summary>
    ///     Reads the sources of the given clients for the repository of a pull request, with the stored pull request of
    ///     each source. The provider family must agree, and the host and the repository identifier are compared without
    ///     case; the host also without a trailing slash. A source whose index does not list the pull request is returned
    ///     without an entry, because its client still reaches the repository.
    /// </summary>
    Task<IReadOnlyList<PullRequestIndexMatch>> FindPullRequestAsync(
        IReadOnlyCollection<Guid> clientIds,
        ScmProvider provider,
        string hostBaseUrl,
        string repositoryId,
        int number,
        CancellationToken ct);

    /// <summary>
    ///     Writes the reviewers that ProPR read after a vote of a user into the stored pull request of a source, and computes
    ///     the vote summary of the list again. The state, the head commit, the time when ProPR first saw the head, the build
    ///     status and the times of the detail reads stay unchanged, because the refresh keeps them consistent with each
    ///     other, and so do the watermark, the lease and the next refresh time of the source.
    /// </summary>
    /// <returns>True when the source stored the pull request; false when it does not list it.</returns>
    Task<bool> UpdateVotesAfterActionAsync(Guid sourceId, int number, IReadOnlyList<PullRequestIndexReviewer> reviewers, CancellationToken ct);

    /// <summary>
    ///     Writes the state that a merge or a change of state of a user left into the stored pull request of a source, so
    ///     the list shows the pull request in its new state before the next refresh. A merged or closed pull request takes
    ///     the time of the action as its closing time, and an open pull request or a draft has no closing time, so a
    ///     reopening clears the closing time of the close. The time of the action also becomes the time of change when it
    ///     is newer than the stored one. A title replaces the stored title. The head commit, the build status, the votes and
    ///     the times of the detail reads stay unchanged, and so do the watermark, the lease and the next refresh time of the
    ///     source. The next refresh that reads the pull request overwrites the state, the title and the times with the
    ///     values of the provider.
    /// </summary>
    /// <param name="sourceId">The source that stores the pull request.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="state">The state after the action.</param>
    /// <param name="title">
    ///     The title that the provider answered to the action. Null, an empty title and a title of white space keep the
    ///     stored title. The store keeps the first 1,024 characters of a longer title, as a refresh does. Forgejo and GitLab
    ///     change the title with the draft state.
    /// </param>
    /// <param name="at">The time of the action.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the source stored the pull request; false when it does not list it.</returns>
    Task<bool> UpdateStateAfterActionAsync(Guid sourceId, int number, CodeReviewState state, string? title, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    ///     Takes the lease for refreshing a source when the refresh is due, the provider does not hold back the requests of
    ///     its connection, and no other owner holds the lease.
    /// </summary>
    /// <returns>
    ///     The source with its watermark, or null when the refresh is not due, the connection is throttled, or another owner
    ///     holds the lease.
    /// </returns>
    Task<PullRequestIndexSource?> TryLeaseSourceAsync(Guid sourceId, Guid owner, DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken ct);

    /// <summary>
    ///     Holds back every source of a connection until <paramref name="until" />, because the provider limited the rate of
    ///     the requests of the connection. A later time already stored stays, and a forced refresh does not start a source
    ///     before that time.
    /// </summary>
    Task ThrottleConnectionAsync(Guid connectionId, DateTimeOffset until, CancellationToken ct);

    /// <summary>Reads the stored pull requests of a source with the given numbers.</summary>
    Task<IReadOnlyDictionary<int, PullRequestIndexEntry>> GetEntriesAsync(Guid sourceId, IReadOnlyCollection<int> numbers, CancellationToken ct);

    /// <summary>Reads the stored open and draft pull requests of a source that last changed at or after <paramref name="changedSince" />.</summary>
    Task<IReadOnlyList<PullRequestIndexEntry>> GetOpenEntriesAsync(Guid sourceId, DateTimeOffset changedSince, CancellationToken ct);

    /// <summary>
    ///     Reads at most <paramref name="limit" /> stored merged and closed pull requests of a source whose area paths and
    ///     teams were never read, newest change first.
    /// </summary>
    Task<IReadOnlyList<PullRequestIndexEntry>> GetUnclassifiedClosedEntriesAsync(Guid sourceId, int limit, CancellationToken ct);

    /// <summary>
    ///     Stores the pull requests a refresh read, sets the watermark and the next refresh time, removes the pull
    ///     requests last changed before <paramref name="pruneBefore" /> in every state, and releases the lease. It also
    ///     removes the pause of automatic reviews of every pull request that <paramref name="entries" /> lists as merged
    ///     or closed, when a user recorded the pause before <paramref name="leasedAt" />. A refresh with a failure passes
    ///     the old watermark. Does nothing when the caller no longer holds the
    ///     lease. When a user forced a refresh after <paramref name="leasedAt" />, the source stays due.
    /// </summary>
    /// <param name="failure">Why the pull requests could not be listed, or null when the listing completed.</param>
    /// <param name="detailsFailure">
    ///     Which reads of build status and votes failed in this refresh, or null when none failed. It replaces the note of
    ///     the previous refresh.
    /// </param>
    Task<PullRequestIndexCompletion> CompleteSourceAsync(
        Guid sourceId,
        Guid owner,
        IReadOnlyList<PullRequestIndexEntry> entries,
        DateTimeOffset? watermark,
        string? failure,
        string? detailsFailure,
        DateTimeOffset leasedAt,
        DateTimeOffset now,
        DateTimeOffset nextRefreshAt,
        DateTimeOffset pruneBefore,
        CancellationToken ct);

    /// <summary>
    ///     Removes the pull requests last changed before <paramref name="before" /> in every state, and every pull
    ///     request of a source whose last refresh without a failure, or its creation when no refresh succeeded, lies before
    ///     <paramref name="before" />. Such a source loses its watermark, so its next refresh reads it like a first
    ///     refresh. A pruned source also loses an expired lease, so a refresh that still runs on it stores nothing and
    ///     cannot write a pruned pull request back. A source whose lease has not expired at <paramref name="now" /> is
    ///     skipped, as is a source that another instance prunes or completes at the same time; a later run takes it. The
    ///     sources are pruned in batches, each in its own transaction.
    /// </summary>
    /// <returns>The number of removed pull requests.</returns>
    Task<int> PruneAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    ///     Makes every source and the enumeration of a client due now, unless a refresh was forced within
    ///     <paramref name="minimumInterval" />.
    /// </summary>
    /// <returns>True when the refresh was forced; false when the last forced refresh is too recent.</returns>
    Task<bool> TryForceAsync(Guid clientId, DateTimeOffset now, TimeSpan minimumInterval, CancellationToken ct);

    /// <summary>
    ///     Lists the pull requests of the given clients that match the filter, newest change first. A pull request that
    ///     several clients reach counts once. Its copy with the newest change, and among those the one with the newest
    ///     details, decides whether it matches, so a copy that an older refresh stored does not list a pull request in a
    ///     state it has left.
    /// </summary>
    Task<PullRequestIndexListPage> QueryAsync(PullRequestIndexFilter filter, CancellationToken ct);

    /// <summary>
    ///     Reads the owners, repository paths and authors of the stored pull requests of the given clients in the given
    ///     states and of the given provider families, for the filter choices. Null or empty states and providers do not
    ///     filter. Like <see cref="QueryAsync" />, the copy with the newest change decides the state of a pull request and
    ///     supplies its owner, path and author, so every choice lists at least one pull request. The area paths, with the
    ///     paths above them, and the teams come from every copy of these pull requests, as the filters of the list match
    ///     them.
    /// </summary>
    Task<PullRequestHubFacets> GetFacetsAsync(
        IReadOnlyCollection<Guid> clientIds,
        IReadOnlyCollection<CodeReviewState>? states,
        IReadOnlyCollection<ScmProvider>? providers,
        CancellationToken ct);
}
