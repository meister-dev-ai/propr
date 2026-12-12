// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Providers.Identity;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>
///     Reads the content of the PR view live from the provider, keeps it in the temporary copy and falls back to the data
///     that ProPR retained when it cannot read live.
/// </summary>
/// <remarks>
///     <para>
///         ProPR reads a pull request live only through a client that covers its repository, with an active source control
///         connection of that client: the connection of the index source that lists the repository, and otherwise the
///         oldest active connection of the client for the provider and host. Without coverage, ProPR neither reads the
///         provider nor serves a copy.
///     </para>
///     <para>
///         A stored overview or conversation counts as current for <see cref="PullRequestViewCopyOptions.FreshFor" />.
///         After that, the next request reads the provider again under the lease of the copy, and other requests for the
///         same copy wait for the lease. A request whose lease another request took over while it read the provider
///         returns the part of the current holder, not its own read. When it loses the lease a second time, it returns its own read. A forced
///         refresh makes every part stale, at most once per
///         <see cref="PullRequestViewCopyOptions.RefreshInterval" /> and copy, and a read that began before the refresh
///         does not satisfy it. With an idle time of zero, ProPR keeps no copy and every request reads the provider.
///     </para>
///     <para>
///         When the provider read fails, the conversation comes from the retained threads that a connection of the client
///         on the host of the pull request retained. ProPR does not serve an older copy then, because the copy is no
///         longer current and the failure can mean that the connection lost access. The PR view never writes the retained
///         data.
///     </para>
///     <para>
///         The file list and the diffs of a pull request belong to one revision. ProPR takes the current revision from the
///         overview, which is current for <see cref="PullRequestViewCopyOptions.FreshFor" />, and keeps the file list and
///         the diffs of that revision in the copy until a read finds a new revision. A diff request for another revision
///         than the current one receives the current revision and no diff, so the page loads the new file list.
///     </para>
///     <para>
///         A comparison with an earlier revision names the head commit of a completed ProPR review of the pull request in
///         the client, or a revision in the revision list of the pull request: an iteration of an Azure DevOps pull
///         request or a commit of the other providers. ProPR refuses any other commit, so a comparison reads no content
///         outside the history of the pull request.
///     </para>
///     <para>
///         The reviewed marks of a user stay valid after a push while the file did not change between the head commit of
///         the mark and the current head. ProPR decides this with the same comparison as the Changes tab and keeps the
///         comparison in the copy. A mark whose comparison fails counts as outdated.
///     </para>
///     <para>
///         When ProPR cannot read live, the answer holds no files and no diff and names the reason. The diffs that ProPR
///         retained remain available through the endpoints of the retained data.
///     </para>
/// </remarks>
public sealed partial class PullRequestViewContentService(
    PullRequestViewService views,
    IPullRequestViewCopyStore copies,
    IEnumerable<IPullRequestViewReader> readers,
    IClientScmConnectionRepository connections,
    PullRequestCoverageResolver coverage,
    IScmProviderRegistry providers,
    IOptions<PullRequestViewCopyOptions> options,
    TimeProvider clock,
    ILogger<PullRequestViewContentService> logger,
    IPostedCommentOriginStore? origins = null,
    IReviewArchiveStore? archive = null,
    IPullRequestReviewMarkStore? marks = null,
    IEnumerable<IPullRequestReadinessReader>? readinessReaders = null)
{
    // A request that waits for the lease of another instance polls the copy at this interval.
    private static readonly TimeSpan LeasePollInterval = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions ContentJson = new(JsonSerializerDefaults.Web);

    private readonly PullRequestViewCopyOptions _options = options.Value;

    /// <summary>Reads the overview of the pull request in the client, with the live values when ProPR can read live.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The overview, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewOverviewContent?> GetOverviewAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var overview = await views.GetOverviewAsync(clientId, identity, ct).ConfigureAwait(false);
        var location = overview is null ? null : await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (overview is null || location is null)
        {
            return null;
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return new PullRequestViewOverviewContent(overview, null, PullRequestViewContentSource.Retained, null, unavailable);
        }

        var read = await this.ReadOverviewPartAsync(context, withContent: true, ct).ConfigureAwait(false);
        return read.Failure is { } failure
            ? new PullRequestViewOverviewContent(overview, null, PullRequestViewContentSource.Retained, null, failure)
            : new PullRequestViewOverviewContent(overview, read.Value, read.Source, read.ReadAt, null);
    }

    /// <summary>Reads the conversation of the pull request in the client.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The conversation, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewThreadsContent?> GetThreadsAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return await this.RetainedAsync(location, identity, unavailable, ct).ConfigureAwait(false);
        }

        var read = await this.ReadThreadsAsync(context, withContent: true, ct).ConfigureAwait(false);
        return read.Failure is { } failure
            ? await this.RetainedAsync(location, identity, failure, ct).ConfigureAwait(false)
            : new PullRequestViewThreadsContent(read.Source, read.ReadAt, null, read.Value!.Threads);
    }

    /// <summary>
    ///     Returns the state of the pull request in the client without content: the revision, the summary of the
    ///     conversation and the read times.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="readProvider">
    ///     Whether ProPR may read the provider and count the request as a view. False for a platform administrator who may
    ///     not read the content of the client: the state then comes from the copy as it is.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The state, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewState?> GetStateAsync(Guid clientId, PullRequestIdentity identity, bool readProvider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var retained = await this.RetainedStampAsync(clientId, identity, ct).ConfigureAwait(false);
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return Unavailable(unavailable) with { RetainedStamp = retained };
        }

        if (!readProvider)
        {
            var summary = this._options.KeepsCopies ? await copies.ReadSummaryAsync(context.Key!, ct).ConfigureAwait(false) : null;
            return summary is null
                ? new PullRequestViewState(
                    PullRequestViewContentSource.Unavailable, null, PullRequestViewRevision.None, null, null, null, RetainedStamp: retained)
                : new PullRequestViewState(
                    PullRequestViewContentSource.Copy, null, summary.Revision, summary.Threads, summary.OverviewReadAt, summary.ThreadsReadAt,
                    summary.OverviewStamp, retained);
        }

        return await this.ReadStateAsync(context, ct).ConfigureAwait(false) with { RetainedStamp = retained };
    }

    /// <summary>
    ///     Reads the overview and the conversation of the pull request from the provider again, at most once per
    ///     <see cref="PullRequestViewCopyOptions.RefreshInterval" /> and copy.
    /// </summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewRefresh?> RefreshAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var retained = await this.RetainedStampAsync(clientId, identity, ct).ConfigureAwait(false);
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return new PullRequestViewRefresh(Unavailable(unavailable) with { RetainedStamp = retained }, null);
        }

        // Without a copy every request reads the provider, so there is nothing to make stale and nothing to limit.
        if (this._options.KeepsCopies)
        {
            var now = clock.GetUtcNow();
            var forced = await copies.ForceAsync(context.Key!, now - PullRequestViewCopyOptions.RefreshInterval, ct).ConfigureAwait(false);
            if (forced is null)
            {
                return new PullRequestViewRefresh(null, PullRequestViewCopyOptions.RefreshInterval);
            }
        }

        return new PullRequestViewRefresh(await this.ReadStateAsync(context, ct).ConfigureAwait(false) with { RetainedStamp = retained }, null);
    }

    // A hash of the overview values that the pull request list and the review jobs of the client give, such as the
    // latest review, the build status and the votes. They change without the provider overview or the conversation.
    private async Task<string?> RetainedStampAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct) =>
        await views.GetOverviewAsync(clientId, identity, ct).ConfigureAwait(false) is { } overview ? Fingerprint(Serialize(overview)) : null;

    /// <summary>Summarizes a conversation for the state endpoint.</summary>
    /// <param name="conversation">The conversation.</param>
    public static PullRequestViewThreadSummary Summarize(PullRequestViewConversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        var threads = conversation.Threads;
        var newest = threads
            .SelectMany(thread => thread.Comments.SelectMany(comment => new[] { comment.PublishedAt, comment.EditedAt }).Append(thread.UpdatedAt))
            .Where(time => time.HasValue)
            .Select(time => time!.Value)
            .DefaultIfEmpty()
            .Max();
        var stamp = Fingerprint(Serialize(conversation));
        return new PullRequestViewThreadSummary(
            threads.Count,
            threads.Sum(thread => thread.Comments.Count),
            newest == default ? null : newest,
            stamp);
    }

    private static PullRequestViewState Unavailable(PullRequestViewLiveFailure failure) =>
        new(PullRequestViewContentSource.Unavailable, failure, PullRequestViewRevision.None, null, null, null);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, ContentJson);

    private static string Fingerprint(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..32].ToLowerInvariant();

    private static T? TryDeserialize<T>(string? content)
        where T : class
    {
        if (content is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, ContentJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PullRequestViewLiveFailure FailureOf(PullRequestViewReadFailure failure) => failure switch
    {
        PullRequestViewReadFailure.NotFound => PullRequestViewLiveFailure.NotFound,
        PullRequestViewReadFailure.Refused => PullRequestViewLiveFailure.Refused,
        PullRequestViewReadFailure.Throttled => PullRequestViewLiveFailure.Throttled,
        _ => PullRequestViewLiveFailure.Failed,
    };

    private static bool SameHost(ScmProvider provider, string hostBaseUrl, string identityHost)
    {
        if (!Uri.TryCreate(hostBaseUrl.Trim(), UriKind.Absolute, out _) || !Uri.TryCreate(identityHost.Trim(), UriKind.Absolute, out _))
        {
            return false;
        }

        return string.Equals(
            new ProviderHostRef(provider, hostBaseUrl).HostBaseUrl,
            new ProviderHostRef(provider, identityHost).HostBaseUrl,
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<PullRequestViewState> ReadStateAsync(LiveContext context, CancellationToken ct)
    {
        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Unavailable(overviewFailure);
        }

        var threads = await this.ReadThreadsAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (threads.Failure is { } threadsFailure)
        {
            return Unavailable(threadsFailure);
        }

        var revision = overview.Value?.Revision ?? overview.Summary?.Revision ?? PullRequestViewRevision.None;
        var overviewStamp = overview.Value is { } live ? Fingerprint(Serialize(live)) : overview.Summary?.OverviewStamp;
        var summary = threads.Value is { } conversation ? Summarize(conversation) : threads.Summary?.Threads;
        var source = overview.Source == PullRequestViewContentSource.Live || threads.Source == PullRequestViewContentSource.Live
            ? PullRequestViewContentSource.Live
            : PullRequestViewContentSource.Copy;
        return new PullRequestViewState(source, null, revision, summary, overview.ReadAt, threads.ReadAt, overviewStamp);
    }

    // The overview with a hash of its content, which the state stamp contains, so an edit of the title, the description
    // or the linked items changes the stamp as well.
    private Task<PartRead<PullRequestViewLiveOverview>> ReadOverviewPartAsync(LiveContext context, bool withContent, CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.Overview,
            (reader, token) => reader.ReadOverviewAsync(context.Target!, token),
            live =>
            {
                var content = Serialize(live);
                return new PullRequestViewCopyWrite(content, Revision: live.Revision, OverviewStamp: Fingerprint(content));
            },
            withContent,
            ct);

    private Task<PartRead<PullRequestViewConversation>> ReadThreadsAsync(LiveContext context, bool withContent, CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.Threads,
            async (reader, token) =>
            {
                var ownership = await this.OwnershipAsync(context, token).ConfigureAwait(false);
                var conversation = await reader.ReadConversationAsync(context.Target!, ownership, token).ConfigureAwait(false);
                return conversation with { Threads = Order(conversation.Threads) };
            },
            conversation => new PullRequestViewCopyWrite(Serialize(conversation), Threads: Summarize(conversation)),
            withContent,
            ct);

    // The threads in the order of their first comment, as one stream of general comments, review summaries and file
    // threads. A thread without a time keeps its place after the dated ones.
    private static List<PullRequestViewThread> Order(IReadOnlyList<PullRequestViewThread> threads) =>
        threads
            .Select((thread, index) => (thread, index))
            .OrderBy(entry => entry.thread.Comments.FirstOrDefault()?.PublishedAt ?? entry.thread.UpdatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(entry => entry.index)
            .Select(entry => entry.thread)
            .ToList();

    // Reads one part: from the copy when it is current, otherwise from the provider under the lease of the copy, and
    // without a copy from the provider directly. The value of a current part is decrypted only when the caller asked for
    // content; a part above the size limits is read live on every request. A read whose value belongs to another part
    // than the claimed one, such as a file list of a newer revision, is stored as the part that storeAs returns. A part
    // without a revision counts as current for FreshFor, or for freshFor when the caller gives a shorter time.
    private async Task<PartRead<T>> ReadPartAsync<T>(
        LiveContext context,
        PullRequestViewCopyPart part,
        Func<IPullRequestViewReader, CancellationToken, Task<T>> read,
        Func<T, PullRequestViewCopyWrite> write,
        bool withContent,
        CancellationToken ct,
        Func<T, PullRequestViewCopyPart>? storeAs = null,
        TimeSpan? freshFor = null)
        where T : class
    {
        if (!this._options.KeepsCopies)
        {
            return await this.ReadLiveAsync(context, read, ct).ConfigureAwait(false);
        }

        var waitedSince = clock.GetUtcNow();
        var lostLease = false;
        while (true)
        {
            // A file list or a diff belongs to one revision and does not change with time. The overview read finds a new
            // revision and deletes the parts of the old one, so only the overview and the conversation become stale.
            var staleBefore = part.RevisionKey.Length == 0 ? clock.GetUtcNow() - (freshFor ?? PullRequestViewCopyOptions.FreshFor) : DateTimeOffset.MinValue;
            var claim = await copies.ClaimAsync(context.Key!, part, staleBefore, withContent, ct).ConfigureAwait(false);
            switch (claim.Outcome)
            {
                case PullRequestViewCopyClaimOutcome.Current when !claim.ContentStored && withContent:
                    return await this.ReadLiveAsync(context, read, ct).ConfigureAwait(false);
                case PullRequestViewCopyClaimOutcome.Current when !withContent:
                    return new PartRead<T>(null, PullRequestViewContentSource.Copy, claim.ReadAt, null, claim.Summary);
                case PullRequestViewCopyClaimOutcome.Current:
                    // A part that an older version of ProPR stored in another shape is read live again.
                    return TryDeserialize<T>(claim.Content) is { } value
                        ? new PartRead<T>(value, PullRequestViewContentSource.Copy, claim.ReadAt, null, claim.Summary)
                        : await this.ReadLiveAsync(context, read, ct).ConfigureAwait(false);
                case PullRequestViewCopyClaimOutcome.Leased:
                    var (leased, final) = await this.ReadUnderLeaseAsync(context, part, claim.LeaseOwner!.Value, read, write, storeAs, ct)
                        .ConfigureAwait(false);
                    if (final || lostLease)
                    {
                        return leased;
                    }

                    // Another request took the lease over while this one read the provider, so the part of the current
                    // holder counts. The next claim returns it, or waits for the holder. A request that loses the lease a
                    // second time returns its own read, so a provider that answers slower than the lease does not keep
                    // two requests reading in turn.
                    lostLease = true;
                    waitedSince = clock.GetUtcNow();
                    continue;
            }

            // Another instance reads the provider. Its lease ends after LeaseDuration at the latest, and the next claim
            // then takes it over, so the wait ends. The bound only protects against a clock that does not advance.
            if (clock.GetUtcNow() - waitedSince > PullRequestViewCopyOptions.LeaseDuration * 2)
            {
                return await this.ReadLiveAsync(context, read, ct).ConfigureAwait(false);
            }

            await Task.Delay(LeasePollInterval, clock, ct).ConfigureAwait(false);
        }
    }

    // Reads the provider under the lease and stores the part. Final is false when the read succeeded but the lease was lost
    // during it, in which case nothing is stored and the copy keeps the part of the current lease holder.
    private async Task<(PartRead<T> Read, bool Final)> ReadUnderLeaseAsync<T>(
        LiveContext context,
        PullRequestViewCopyPart part,
        Guid leaseOwner,
        Func<IPullRequestViewReader, CancellationToken, Task<T>> read,
        Func<T, PullRequestViewCopyWrite> write,
        Func<T, PullRequestViewCopyPart>? storeAs,
        CancellationToken ct)
        where T : class
    {
        var startedAt = clock.GetUtcNow();
        T value;
        try
        {
            value = await read(context.Reader!, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            await this.ReleaseAsync(context.Key!, leaseOwner).ConfigureAwait(false);
            return (this.Failed<T>(context, exception), true);
        }
        catch
        {
            await this.ReleaseAsync(context.Key!, leaseOwner).ConfigureAwait(false);
            throw;
        }

        bool stored;
        try
        {
            stored = await copies.CompleteAsync(context.Key!, leaseOwner, storeAs?.Invoke(value) ?? part, write(value), ct).ConfigureAwait(false);
        }
        catch
        {
            // The part could not be stored, or the request was cancelled after the provider read. The lease is released,
            // so the next request for the part reads the provider at once and does not wait until the lease expires.
            await this.ReleaseAsync(context.Key!, leaseOwner).ConfigureAwait(false);
            throw;
        }

        return (new PartRead<T>(value, PullRequestViewContentSource.Live, startedAt, null, null), stored);
    }

    // Releases the lease of an unsuccessful read or completion. A failure of the release is logged and not thrown, so
    // the caller receives the result or the exception of the read or the completion. The lease then expires after
    // LeaseDuration.
    private async Task ReleaseAsync(PullRequestViewCopyKey key, Guid leaseOwner)
    {
        try
        {
            await copies.ReleaseAsync(key, leaseOwner, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLeaseReleaseFailed(logger, exception);
        }
    }

    private async Task<PartRead<T>> ReadLiveAsync<T>(
        LiveContext context,
        Func<IPullRequestViewReader, CancellationToken, Task<T>> read,
        CancellationToken ct)
        where T : class
    {
        try
        {
            var value = await read(context.Reader!, ct).ConfigureAwait(false);
            return new PartRead<T>(value, PullRequestViewContentSource.Live, clock.GetUtcNow(), null, null);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return this.Failed<T>(context, exception);
        }
    }

    // A reader reports a failure of the provider as PullRequestViewReadException. Any other exception of a reader, such
    // as a timeout of the HTTP client, counts as a failed read, so the view falls back to the retained data.
    private PartRead<T> Failed<T>(LiveContext context, Exception exception)
        where T : class
    {
        var failure = exception is PullRequestViewReadException read ? read.Failure : PullRequestViewReadFailure.Failed;
        LogLiveReadFailed(logger, context.Target!.Provider, failure, exception.GetType().Name);
        return new PartRead<T>(null, PullRequestViewContentSource.Unavailable, null, FailureOf(failure), null)
        {
            // A reader writes its messages without provider response text, credentials or content, so the page can show
            // them. The message of any other exception can hold provider text, so it is not returned.
            FailureMessage = (exception as PullRequestViewReadException)?.Message,
        };
    }

    // The connection, the reader and the copy for a live read, or the reason why ProPR cannot read live.
    private async Task<LiveContext> ResolveAsync(PullRequestViewLocation location, PullRequestIdentity identity, CancellationToken ct)
    {
        var covered = await coverage.CoversAsync(
                location.ClientId, identity.Provider, location.ProviderScopePath, location.ProviderProjectKey, location.RepositoryId, ct)
            .ConfigureAwait(false);
        if (!covered)
        {
            return new LiveContext(location, identity, null, null, null, PullRequestViewLiveFailure.NotCovered);
        }

        var reader = readers.FirstOrDefault(candidate => candidate.Provider == identity.Provider);
        var candidates = (await connections.GetByClientIdAsync(location.ClientId, ct).ConfigureAwait(false))
            .Where(connection => connection.IsActive &&
                                 connection.ProviderFamily == identity.Provider &&
                                 SameHost(identity.Provider, connection.HostBaseUrl, identity.HostBaseUrl))
            .ToList();
        var chosen = candidates.FirstOrDefault(connection => connection.Id == location.IndexConnectionId) ??
                     candidates.OrderBy(connection => connection.CreatedAt).ThenBy(connection => connection.Id).FirstOrDefault();
        if (reader is null || chosen is null)
        {
            return new LiveContext(location, identity, null, null, null, PullRequestViewLiveFailure.NoConnection);
        }

        var target = new PullRequestViewTarget(
            location.ClientId,
            chosen.Id,
            identity.Provider,
            new ProviderHostRef(identity.Provider, identity.HostBaseUrl).HostBaseUrl,
            location.ProviderScopePath,
            location.ProviderProjectKey,
            identity.RepositoryId,
            identity.Number);
        return new LiveContext(location, identity, target, reader, PullRequestViewCopyKey.For(location.ClientId, chosen.Id, identity), null);
    }

    // The provenance of the comments ProPR posted on the pull request in the client, under every repository coordinate
    // of its jobs. Only the records of jobs on the provider source of the pull request count: another host can hold a
    // repository with the same identifier and a pull request with the same number, and a record whose job no longer
    // shows its source is left out. A failed lookup leaves the comments without originating job; the reader still
    // recognizes ProPR's own comments by the account of the connection.
    private async Task<ThreadOwnershipResolver> OwnershipAsync(LiveContext context, CancellationToken ct)
    {
        var provider = context.Identity.Provider;
        var scope = ProviderCommentIdScopes.For(providers.GetIdentityPolicy(provider));
        var policy = providers.GetSourceIdentityPolicy(provider);
        var source = ProviderSourceIdentity.FromReviewSource(
                provider, policy.SelectCapturedSource(context.Target!.ProviderScopePath, context.Target.HostBaseUrl), policy)
            .Value;
        if (origins is null || string.IsNullOrWhiteSpace(source))
        {
            return ThreadOwnershipResolver.Create([], ThreadOwnerIdentity.None, scope);
        }

        var rows = new List<PostedCommentOriginRow>();
        try
        {
            foreach (var repositoryId in this.RepositoryIds(context.Location))
            {
                var snapshot = await origins
                    .GetOriginsForProviderSourceAsync(context.Location.ClientId, repositoryId, context.Identity.Number, provider, source, ct)
                    .ConfigureAwait(false);
                rows.AddRange(snapshot.Matched);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogProvenanceFailed(logger, exception);
            rows.Clear();
        }

        return ThreadOwnershipResolver.Create(rows, ThreadOwnerIdentity.None, scope);
    }

    private IEnumerable<string> RepositoryIds(PullRequestViewLocation location) =>
        location.StoredCoordinates
            .Select(coordinates => coordinates.RepositoryId)
            .Append(location.RepositoryId)
            .Where(repositoryId => !string.IsNullOrWhiteSpace(repositoryId))
            .Distinct(StringComparer.Ordinal);

    // The retained threads of the pull request in the client, under every repository coordinate of its jobs, when ProPR
    // cannot read live. The date of the newest retained thread is the age of the data.
    private async Task<PullRequestViewThreadsContent> RetainedAsync(
        PullRequestViewLocation location,
        PullRequestIdentity identity,
        PullRequestViewLiveFailure failure,
        CancellationToken ct)
    {
        if (archive is null)
        {
            return new PullRequestViewThreadsContent(PullRequestViewContentSource.Unavailable, null, failure, []);
        }

        // Only a connection of the client on the host of the pull request retained its threads. Another host can hold a
        // repository with the same identifier and a pull request with the same number.
        var hostConnections = (await connections.GetByClientIdAsync(location.ClientId, ct).ConfigureAwait(false))
            .Where(connection => connection.ProviderFamily == identity.Provider &&
                                 SameHost(identity.Provider, connection.HostBaseUrl, identity.HostBaseUrl))
            .Select(connection => connection.Id)
            .ToList();
        if (hostConnections.Count == 0)
        {
            return new PullRequestViewThreadsContent(PullRequestViewContentSource.Unavailable, null, failure, []);
        }

        var threads = new Dictionary<string, RetainedThreadView>(StringComparer.Ordinal);
        foreach (var repositoryId in this.RepositoryIds(location))
        {
            var retained = await archive.GetThreadsForPullRequestAsync(location.ClientId, hostConnections, repositoryId, identity.Number, ct)
                .ConfigureAwait(false);
            foreach (var thread in retained)
            {
                threads.TryAdd(thread.ThreadId, thread);
            }
        }

        if (threads.Count == 0)
        {
            return new PullRequestViewThreadsContent(PullRequestViewContentSource.Unavailable, null, failure, []);
        }

        var mapped = threads.Values.Select(thread => new PullRequestViewThread(
                thread.ThreadId,
                thread.ThreadId,
                thread.FilePath is null ? PullRequestViewThreadKind.General : PullRequestViewThreadKind.File,
                thread.FilePath,
                thread.Line,
                thread.Status,
                thread.UpdatedAt,
                thread.Comments.Select(comment => new PullRequestViewComment(
                        comment.CommentId,
                        comment.AuthorIdentity,
                        comment.AuthorIdentity,
                        null,
                        false,
                        comment.PublishedAt,
                        null,
                        comment.Text)
                    {
                        IsAiAuthored = comment.IsAiAuthored,
                        OriginatingJobId = comment.OriginatingJobId,
                    })
                    .ToList()))
            .ToList();
        return new PullRequestViewThreadsContent(
            PullRequestViewContentSource.Retained,
            threads.Values.Max(thread => thread.UpdatedAt),
            failure,
            Order(mapped));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PR view could not read a {Provider} pull request live: {Failure} ({ExceptionType}).")]
    private static partial void LogLiveReadFailed(ILogger logger, ScmProvider provider, PullRequestViewReadFailure failure, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PR view could not release the lease of a copy; the lease expires on its own.")]
    private static partial void LogLeaseReleaseFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PR view could not read the provenance of posted comments.")]
    private static partial void LogProvenanceFailed(ILogger logger, Exception exception);

    private sealed record LiveContext(
        PullRequestViewLocation Location,
        PullRequestIdentity Identity,
        PullRequestViewTarget? Target,
        IPullRequestViewReader? Reader,
        PullRequestViewCopyKey? Key,
        PullRequestViewLiveFailure? Failure);

    private sealed record PartRead<T>(
        T? Value,
        PullRequestViewContentSource Source,
        DateTimeOffset? ReadAt,
        PullRequestViewLiveFailure? Failure,
        PullRequestViewCopySummary? Summary)
        where T : class
    {
        // What failed in the live read, as the operator reads it, or null.
        public string? FailureMessage { get; init; }
    }
}
