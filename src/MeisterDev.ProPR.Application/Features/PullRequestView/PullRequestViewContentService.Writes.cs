// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>The pull request and the connection of a client through which a user writes on the pull request.</summary>
/// <param name="Location">Where the client lists the pull request.</param>
/// <param name="Identity">The pull request.</param>
/// <param name="Target">The pull request as the live read addresses it, or null when ProPR cannot read it live.</param>
/// <param name="Failure">Why ProPR cannot read the pull request live, or null.</param>
public sealed record PullRequestViewWriteScope(
    PullRequestViewLocation Location,
    PullRequestIdentity Identity,
    PullRequestViewTarget? Target,
    PullRequestViewLiveFailure? Failure);

/// <summary>The conversation that a write checks its thread against.</summary>
/// <param name="Threads">The threads, or null when ProPR could not read the conversation.</param>
/// <param name="Failure">Why ProPR could not read the conversation, or null.</param>
public sealed record PullRequestViewWriteConversation(IReadOnlyList<PullRequestViewThread>? Threads, PullRequestViewLiveFailure? Failure);

/// <summary>The revision, the changed file and its diff that a comment on lines of the file is checked against.</summary>
/// <param name="Outcome">
///     <see cref="PullRequestViewChangesOutcome.Answered" /> with the file and its diff or with a failure,
///     <see cref="PullRequestViewChangesOutcome.RevisionChanged" /> when the pull request has another revision, or
///     <see cref="PullRequestViewChangesOutcome.FileNotChanged" /> when the revision does not change the file.
/// </param>
/// <param name="Revision">The revision that ProPR read: the requested one, or the current one when the revision changed.</param>
/// <param name="File">The changed file, as the file list of the revision lists it, or null.</param>
/// <param name="Diff">The diff of the file at the revision, without a comparison, or null.</param>
/// <param name="Failure">Why ProPR could not read the provider, or null.</param>
public sealed record PullRequestViewWriteFile(
    PullRequestViewChangesOutcome Outcome,
    PullRequestViewRevision Revision,
    PullRequestViewChangedFile? File,
    PullRequestViewFileDiff? Diff,
    PullRequestViewLiveFailure? Failure);

public sealed partial class PullRequestViewContentService
{
    /// <summary>Locates the pull request in the client and chooses the connection for a write, as for a live read.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scope of the write, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewWriteScope?> LocateForWriteAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        return new PullRequestViewWriteScope(location, identity, context.Target, context.Failure);
    }

    /// <summary>
    ///     Reads the conversation that a reply or a status change addresses: from the temporary copy while it is current,
    ///     otherwise from the provider with the connection of the client. The retained threads do not count, because a
    ///     write needs the thread identifiers of the provider as they are now.
    /// </summary>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewWriteConversation> ReadConversationForWriteAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        var context = this.LiveContextOf(scope);
        var read = await this.ReadThreadsAsync(context, withContent: true, ct).ConfigureAwait(false);
        return read.Failure is { } failure
            ? new PullRequestViewWriteConversation(null, failure)
            : new PullRequestViewWriteConversation(read.Value!.Threads, null);
    }

    /// <summary>
    ///     Reads the revision of the pull request from the provider, the file list of that revision and the diff of one
    ///     file, so a comment on lines of the file is checked against the head commit as it is now.
    /// </summary>
    /// <remarks>
    ///     The overview in the temporary copy is made stale first and read again under the lease of the copy, so the
    ///     check does not use an overview of up to a minute ago, and the next poll of every viewer contains a new
    ///     revision. The file list and the diff belong to the revision, so they come from the copy when it holds them. The
    ///     diff is the diff of all changes of the pull request, without a comparison.
    /// </remarks>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="revisionKey">The <see cref="PullRequestViewRevision.Key" /> of the revision whose diff the user saw.</param>
    /// <param name="path">The path of the file as the file list gives it.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewWriteFile> ReadFileForWriteAsync(
        PullRequestViewWriteScope scope,
        string revisionKey,
        string path,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(revisionKey);
        ArgumentNullException.ThrowIfNull(path);
        var context = this.LiveContextOf(scope);
        var overview = await this.ReadFreshOverviewAsync(context, false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return new PullRequestViewWriteFile(PullRequestViewChangesOutcome.Answered, PullRequestViewRevision.None, null, null, overviewFailure);
        }

        var current = CurrentRevision(overview);
        if (current.Key != revisionKey)
        {
            return new PullRequestViewWriteFile(PullRequestViewChangesOutcome.RevisionChanged, current, null, null, null);
        }

        // A file list read from the provider can find a newer revision than the overview did.
        var changes = await this.ReadChangesPartAsync(context, current, null, ct).ConfigureAwait(false);
        if (changes.Failure is { } changesFailure)
        {
            return new PullRequestViewWriteFile(PullRequestViewChangesOutcome.Answered, current, null, null, changesFailure);
        }

        var revision = changes.Value!.Revision;
        if (revision.Key != revisionKey)
        {
            return new PullRequestViewWriteFile(PullRequestViewChangesOutcome.RevisionChanged, revision, null, null, null);
        }

        var file = changes.Value.Files.FirstOrDefault(candidate => string.Equals(candidate.Path, path, StringComparison.Ordinal));
        if (file is null)
        {
            return new PullRequestViewWriteFile(PullRequestViewChangesOutcome.FileNotChanged, revision, null, null, null);
        }

        var diff = await this.ReadDiffPartAsync(context, revision, file, null, ct).ConfigureAwait(false);
        return diff.Failure is { } diffFailure
            ? new PullRequestViewWriteFile(PullRequestViewChangesOutcome.Answered, revision, file, null, diffFailure)
            : new PullRequestViewWriteFile(PullRequestViewChangesOutcome.Answered, revision, file, diff.Value, null);
    }

    /// <summary>
    ///     Reads the revision of the pull request from the provider after a provider refused a comment on lines because
    ///     its head moved, so the answer names the revision to load. The overview in the copy is made stale first, as for
    ///     <see cref="ReadFileForWriteAsync" />.
    /// </summary>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The current revision, or <see cref="PullRequestViewRevision.None" /> when ProPR could not read it.</returns>
    public async Task<PullRequestViewRevision> ReadRevisionForWriteAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        var overview = await this.ReadFreshOverviewAsync(this.LiveContextOf(scope), false, ct).ConfigureAwait(false);
        return overview.Failure is null ? CurrentRevision(overview) : PullRequestViewRevision.None;
    }

    /// <summary>
    ///     Reads the overview of the pull request from the provider before a change of its state, so the action checks the
    ///     state as it is now. The overview in the copy is made stale first, as for <see cref="ReadFileForWriteAsync" />.
    /// </summary>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The overview, or null when ProPR could not read it.</returns>
    public async Task<PullRequestViewLiveOverview?> ReadOverviewForWriteAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        // The state is part of the stored content, so a copy that another request read in the meantime is loaded with it.
        var overview = await this.ReadFreshOverviewAsync(this.LiveContextOf(scope), true, ct).ConfigureAwait(false);
        return overview.Failure is null ? overview.Value : null;
    }

    /// <summary>
    ///     Makes the conversation in the temporary copy stale after a write and reads the state of the pull request again,
    ///     so the answer to the write and the next poll of every viewer contain the change.
    /// </summary>
    /// <remarks>
    ///     The stale marking ignores the refresh interval of <see cref="RefreshAsync" />, because ProPR made the change
    ///     itself. The overview, the file lists and the diffs stay in the copy. The read of the conversation runs under the
    ///     lease of the copy, so several instances read the provider once.
    /// </remarks>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewState> AfterWriteAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        var context = this.LiveContextOf(scope);
        if (this._options.KeepsCopies)
        {
            await copies.MarkStaleAsync(context.Key!, PullRequestViewCopyPart.Threads, ct).ConfigureAwait(false);
        }

        var retained = await this.RetainedStampAsync(scope.Location.ClientId, scope.Identity, ct).ConfigureAwait(false);
        return await this.ReadStateAsync(context, ct).ConfigureAwait(false) with { RetainedStamp = retained };
    }

    /// <summary>
    ///     Makes the overview, the readiness and the conversation in the temporary copy stale after a vote or an action and
    ///     reads the state of the pull request again.
    /// </summary>
    /// <remarks>
    ///     Azure DevOps, GitLab and Forgejo list a vote as an entry of the conversation, and GitHub lists a change request
    ///     with its text as a review summary, so the conversation is read again together with the overview and the
    ///     readiness.
    /// </remarks>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<PullRequestViewState> AfterActionAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        var context = this.LiveContextOf(scope);
        if (this._options.KeepsCopies)
        {
            // The provider has carried out the write, so the copy turns stale also when the caller ends the request;
            // other viewers would otherwise read the state from before the write until the copy expires.
            await copies.MarkStaleAsync(context.Key!, PullRequestViewCopyPart.Overview, CancellationToken.None).ConfigureAwait(false);
            await copies.MarkStaleAsync(context.Key!, PullRequestViewCopyPart.Readiness, CancellationToken.None).ConfigureAwait(false);
        }

        return await this.AfterWriteAsync(scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Makes the readiness in the temporary copy stale after the provider refused a vote or an action, so the next read
    ///     of the vote menu shows the pull request as the provider sees it.
    /// </summary>
    /// <param name="scope">The scope of the write, with a target.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task MarkReadinessStaleAsync(PullRequestViewWriteScope scope, CancellationToken ct)
    {
        var context = this.LiveContextOf(scope);
        if (this._options.KeepsCopies)
        {
            await copies.MarkStaleAsync(context.Key!, PullRequestViewCopyPart.Readiness, ct).ConfigureAwait(false);
        }
    }

    // The overview of the provider as it is now: the stored overview is deleted and read again under the lease.
    private async Task<PartRead<PullRequestViewLiveOverview>> ReadFreshOverviewAsync(LiveContext context, bool withContent, CancellationToken ct)
    {
        if (this._options.KeepsCopies)
        {
            await copies.MarkStaleAsync(context.Key!, PullRequestViewCopyPart.Overview, ct).ConfigureAwait(false);
        }

        return await this.ReadOverviewPartAsync(context, withContent, ct).ConfigureAwait(false);
    }

    private LiveContext LiveContextOf(PullRequestViewWriteScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var target = scope.Target ?? throw new InvalidOperationException("The pull request cannot be read live, so it cannot be written.");
        var reader = readers.FirstOrDefault(candidate => candidate.Provider == target.Provider)
                     ?? throw new InvalidOperationException($"ProPR has no reader for {target.Provider}.");
        return new LiveContext(
            scope.Location,
            scope.Identity,
            target,
            reader,
            PullRequestViewCopyKey.For(scope.Location.ClientId, target.ConnectionId, scope.Identity),
            null);
    }
}
