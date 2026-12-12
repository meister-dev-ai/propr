// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

// The commits of a pull request and the changes of one commit against its first parent. The commit list belongs to the
// current revision of the pull request, and the files and diffs of a commit are stored under the same revision, so a new
// revision deletes them with the other parts of the earlier revision. ProPR reads the changes of a commit only for a
// commit in the commit list, so a request reads no content outside the history of the pull request. The retained data
// holds no commits, so a failed live read leaves the list empty.
public sealed partial class PullRequestViewContentService
{
    /// <summary>Reads the commits of the pull request in the client, in the order of the provider.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The commits, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewCommitsContent?> GetCommitsAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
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
            return Commits(unavailable, null);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Commits(overviewFailure, overview.FailureMessage);
        }

        var current = CurrentRevision(overview);
        var commits = await this.ReadCommitsPartAsync(context, current, ct).ConfigureAwait(false);
        return commits.Failure is { } failure
            ? Commits(failure, commits.FailureMessage)
            : new PullRequestViewCommitsContent(commits.Source, commits.ReadAt, null, null, current, commits.Value!.Commits, commits.Value.Truncated);
    }

    /// <summary>Reads the files that one commit of the pull request in the client changes against its first parent.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="commit">The full hash of a commit in the commit list of the pull request, in lower case.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The files, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewFilesContent?> GetCommitFilesAsync(Guid clientId, PullRequestIdentity identity, string commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(commit);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return CommitFiles(PullRequestViewChangesOutcome.Answered, unavailable, null, PullRequestViewRevision.None, commit);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return CommitFiles(PullRequestViewChangesOutcome.Answered, overviewFailure, overview.FailureMessage, PullRequestViewRevision.None, commit);
        }

        var current = CurrentRevision(overview);
        var found = await this.FindCommitAsync(context, current, commit, ct).ConfigureAwait(false);
        if (found.Failure is { } commitsFailure)
        {
            return CommitFiles(PullRequestViewChangesOutcome.Answered, commitsFailure, found.FailureMessage, PullRequestViewRevision.None, commit);
        }

        if (found.Commit is not { } entry)
        {
            return CommitFiles(PullRequestViewChangesOutcome.UnknownCommit, null, null, PullRequestViewRevision.None, commit);
        }

        var changes = await this.ReadCommitChangesPartAsync(context, current, entry, ct).ConfigureAwait(false);
        return changes.Failure is { } failure
            ? CommitFiles(PullRequestViewChangesOutcome.Answered, failure, changes.FailureMessage, PullRequestViewRevision.None, commit)
            : new PullRequestViewFilesContent(
                PullRequestViewChangesOutcome.Answered,
                changes.Source,
                changes.ReadAt,
                null,
                null,
                current,
                null,
                null,
                changes.Value!.Files,
                commit,
                changes.Value.Revision.BaseSha);
    }

    /// <summary>Reads the diff of one file that a commit of the pull request in the client changes against its first parent.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="revisionKey">The <see cref="PullRequestViewRevision.Key" /> of the revision whose file list the caller holds.</param>
    /// <param name="commit">The full hash of a commit in the commit list of the pull request, in lower case.</param>
    /// <param name="path">The path of the file as the files of the commit give it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The diff, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewFileDiffContent?> GetCommitFileDiffAsync(
        Guid clientId,
        PullRequestIdentity identity,
        string revisionKey,
        string commit,
        string path,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(revisionKey);
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(path);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return CommitDiff(PullRequestViewChangesOutcome.Answered, unavailable, null, PullRequestViewRevision.None, commit);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return CommitDiff(PullRequestViewChangesOutcome.Answered, overviewFailure, overview.FailureMessage, PullRequestViewRevision.None, commit);
        }

        // The files of a commit are stored under the revision of the pull request, as the files of the pull request are, so
        // a new revision answers as it does there: the caller loads the commit list and the files of the commit again.
        var current = CurrentRevision(overview);
        if (current.Key != revisionKey)
        {
            return CommitDiff(PullRequestViewChangesOutcome.RevisionChanged, null, null, current, commit);
        }

        var found = await this.FindCommitAsync(context, current, commit, ct).ConfigureAwait(false);
        if (found.Failure is { } commitsFailure)
        {
            return CommitDiff(PullRequestViewChangesOutcome.Answered, commitsFailure, found.FailureMessage, PullRequestViewRevision.None, commit);
        }

        if (found.Commit is not { } entry)
        {
            return CommitDiff(PullRequestViewChangesOutcome.UnknownCommit, null, null, PullRequestViewRevision.None, commit);
        }

        // The files of the commit give the change type, the old path of a renamed file and the first parent, which the diff
        // read needs.
        var changes = await this.ReadCommitChangesPartAsync(context, current, entry, ct).ConfigureAwait(false);
        if (changes.Failure is { } changesFailure)
        {
            return CommitDiff(PullRequestViewChangesOutcome.Answered, changesFailure, changes.FailureMessage, PullRequestViewRevision.None, commit);
        }

        var file = changes.Value!.Files.FirstOrDefault(candidate => string.Equals(candidate.Path, path, StringComparison.Ordinal));
        if (file is null)
        {
            return CommitDiff(PullRequestViewChangesOutcome.FileNotChanged, null, null, current, commit);
        }

        var diff = await this.ReadCommitDiffPartAsync(context, current, changes.Value.Revision, file, ct).ConfigureAwait(false);
        return diff.Failure is { } diffFailure
            ? CommitDiff(PullRequestViewChangesOutcome.Answered, diffFailure, diff.FailureMessage, current, commit)
            : new PullRequestViewFileDiffContent(
                PullRequestViewChangesOutcome.Answered, diff.Source, diff.ReadAt, null, null, current, null, diff.Value, commit);
    }

    private static PullRequestViewCommitsContent Commits(PullRequestViewLiveFailure failure, string? message) =>
        new(PullRequestViewContentSource.Unavailable, null, failure, message, PullRequestViewRevision.None, [], false);

    private static PullRequestViewFilesContent CommitFiles(
        PullRequestViewChangesOutcome outcome,
        PullRequestViewLiveFailure? failure,
        string? message,
        PullRequestViewRevision revision,
        string commit) =>
        new(outcome, PullRequestViewContentSource.Unavailable, null, failure, message, revision, null, null, [], commit);

    private static PullRequestViewFileDiffContent CommitDiff(
        PullRequestViewChangesOutcome outcome,
        PullRequestViewLiveFailure? failure,
        string? message,
        PullRequestViewRevision revision,
        string commit) =>
        new(outcome, PullRequestViewContentSource.Unavailable, null, failure, message, revision, null, null, commit);

    // The commit in the commit list of the current revision, or the reason why ProPR could not read the list. A commit that
    // the list does not hold is refused, also when the pull request has more commits than the list holds.
    private async Task<CommitLookup> FindCommitAsync(LiveContext context, PullRequestViewRevision current, string commit, CancellationToken ct)
    {
        var commits = await this.ReadCommitsPartAsync(context, current, ct).ConfigureAwait(false);
        return commits.Failure is { } failure
            ? new CommitLookup(null, failure, commits.FailureMessage)
            : new CommitLookup(commits.Value!.Find(commit), null, null);
    }

    // The commit list of the current revision. A push after the overview read can add a newer commit to the list, which the
    // copy keeps under the revision of the overview until the next overview read finds the new revision.
    private Task<PartRead<PullRequestViewCommits>> ReadCommitsPartAsync(LiveContext context, PullRequestViewRevision revision, CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.Commits(revision.Key),
            (reader, token) => reader.ReadCommitsAsync(context.Target!, token),
            commits => new PullRequestViewCopyWrite(Serialize(commits)),
            withContent: true,
            ct);

    // The files of a commit, stored under the revision of the pull request. The write names no revision, because the
    // revision of the changes is the commit and its parent, not a revision of the pull request. The diffs that the listing
    // of the provider held are stored with the files as diff parts of the commit.
    private Task<PartRead<PullRequestViewChanges>> ReadCommitChangesPartAsync(
        LiveContext context,
        PullRequestViewRevision revision,
        PullRequestViewCommit commit,
        CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.CommitFiles(revision.Key, commit.Sha),
            (reader, token) => reader.ReadCommitChangesAsync(context.Target!, commit, token),
            changes => new PullRequestViewCopyWrite(
                Serialize(changes with { Diffs = [] }),
                Diffs: changes.Diffs.Select(diff => new PullRequestViewCopyDiff(diff.Path, Serialize(diff))).ToList()),
            withContent: true,
            ct);

    // A path longer than the column of a diff part cannot be stored, so its diff is read live on every request.
    private Task<PartRead<PullRequestViewFileDiff>> ReadCommitDiffPartAsync(
        LiveContext context,
        PullRequestViewRevision revision,
        PullRequestViewRevision commit,
        PullRequestViewChangedFile file,
        CancellationToken ct)
    {
        Task<PullRequestViewFileDiff> Read(IPullRequestViewReader reader, CancellationToken token) =>
            reader.ReadCommitFileDiffAsync(context.Target!, commit, file, token);

        return file.Path.Length > PullRequestViewCopyOptions.MaxFilePathLength
            ? this.ReadLiveAsync(context, Read, ct)
            : this.ReadPartAsync(
                context,
                PullRequestViewCopyPart.CommitDiff(revision.Key, commit.HeadSha!, file.Path),
                Read,
                diff => new PullRequestViewCopyWrite(Serialize(diff)),
                withContent: true,
                ct);
    }

    private sealed record CommitLookup(PullRequestViewCommit? Commit, PullRequestViewLiveFailure? Failure, string? FailureMessage);
}
