// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

public sealed partial class PullRequestViewContentService
{
    /// <summary>Reads the changed files of the pull request in the client at its current revision.</summary>
    /// <param name="userId">The calling user, whose reviewed marks name further commits for <paramref name="compareTo" />, or null.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="compareTo">
    ///     An earlier commit of the pull request, in lower case, to list the files that changed since that commit: the head
    ///     commit of a completed ProPR review of the pull request in the client, the head commit of a reviewed mark of the
    ///     user, or a revision in the revision list of the pull request. Null for every change of the pull request.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The files, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewFilesContent?> GetFilesAsync(
        Guid? userId,
        Guid clientId,
        PullRequestIdentity identity,
        string? compareTo,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        var reviewed = await views.ReadReviewedHeadsAsync(clientId, identity, ct).ConfigureAwait(false);
        var lastReviewed = reviewed.FirstOrDefault();
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return Files(PullRequestViewChangesOutcome.Answered, unavailable, null, compareTo, lastReviewed);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Files(PullRequestViewChangesOutcome.Answered, overviewFailure, overview.FailureMessage, compareTo, lastReviewed);
        }

        var current = CurrentRevision(overview);
        var comparison = await this.CheckComparisonAsync(context, current, compareTo, reviewed, userId, ct).ConfigureAwait(false);
        if (comparison.Failure is { } comparisonFailure)
        {
            return Files(PullRequestViewChangesOutcome.Answered, comparisonFailure, comparison.FailureMessage, compareTo, lastReviewed);
        }

        if (!comparison.Known)
        {
            return Files(PullRequestViewChangesOutcome.UnknownComparison, null, null, compareTo, lastReviewed);
        }

        var changes = await this.ReadChangesPartAsync(context, current, compareTo, ct).ConfigureAwait(false);
        return changes.Failure is { } failure
            ? Files(PullRequestViewChangesOutcome.Answered, failure, changes.FailureMessage, compareTo, lastReviewed)
            : new PullRequestViewFilesContent(
                PullRequestViewChangesOutcome.Answered,
                changes.Source,
                changes.ReadAt,
                null,
                null,
                changes.Value!.Revision,
                compareTo,
                lastReviewed,
                changes.Value.Files);
    }

    /// <summary>Reads the diff of one changed file of the pull request in the client at the given revision.</summary>
    /// <param name="userId">The calling user, as for <see cref="GetFilesAsync" />, or null.</param>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="revisionKey">The <see cref="PullRequestViewRevision.Key" /> of the revision whose file list the caller holds.</param>
    /// <param name="path">The path of the file as the file list gives it.</param>
    /// <param name="compareTo">The earlier commit to compare with, as for <see cref="GetFilesAsync" />.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The diff, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewFileDiffContent?> GetFileDiffAsync(
        Guid? userId,
        Guid clientId,
        PullRequestIdentity identity,
        string revisionKey,
        string path,
        string? compareTo,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(revisionKey);
        ArgumentNullException.ThrowIfNull(path);
        var location = await views.LocateAsync(clientId, identity, ct).ConfigureAwait(false);
        if (location is null)
        {
            return null;
        }

        IReadOnlyList<string> reviewed = compareTo is null ? [] : await views.ReadReviewedHeadsAsync(clientId, identity, ct).ConfigureAwait(false);
        var context = await this.ResolveAsync(location, identity, ct).ConfigureAwait(false);
        if (context.Failure is { } unavailable)
        {
            return Diff(PullRequestViewChangesOutcome.Answered, unavailable, null, PullRequestViewRevision.None, compareTo);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Diff(PullRequestViewChangesOutcome.Answered, overviewFailure, overview.FailureMessage, PullRequestViewRevision.None, compareTo);
        }

        // A new revision answers before the comparison check: a force push can remove the commit of the comparison from
        // the revision list, and the caller then needs the current revision to load the file list again.
        var current = CurrentRevision(overview);
        if (current.Key != revisionKey)
        {
            return Diff(PullRequestViewChangesOutcome.RevisionChanged, null, null, current, compareTo);
        }

        var comparison = await this.CheckComparisonAsync(context, current, compareTo, reviewed, userId, ct).ConfigureAwait(false);
        if (comparison.Failure is { } comparisonFailure)
        {
            return Diff(PullRequestViewChangesOutcome.Answered, comparisonFailure, comparison.FailureMessage, PullRequestViewRevision.None, compareTo);
        }

        if (!comparison.Known)
        {
            return Diff(PullRequestViewChangesOutcome.UnknownComparison, null, null, PullRequestViewRevision.None, compareTo);
        }

        // The file list gives the change type and the old path of a renamed file, which the diff read needs. A file list
        // read from the provider can find a newer revision than the overview did.
        var changes = await this.ReadChangesPartAsync(context, current, compareTo, ct).ConfigureAwait(false);
        if (changes.Failure is { } changesFailure)
        {
            return Diff(PullRequestViewChangesOutcome.Answered, changesFailure, changes.FailureMessage, PullRequestViewRevision.None, compareTo);
        }

        var revision = changes.Value!.Revision;
        if (revision.Key != revisionKey)
        {
            return Diff(PullRequestViewChangesOutcome.RevisionChanged, null, null, revision, compareTo);
        }

        var file = changes.Value.Files.FirstOrDefault(candidate => string.Equals(candidate.Path, path, StringComparison.Ordinal));
        if (file is null)
        {
            return Diff(PullRequestViewChangesOutcome.FileNotChanged, null, null, revision, compareTo);
        }

        var diff = await this.ReadDiffPartAsync(context, revision, file, compareTo, ct).ConfigureAwait(false);
        return diff.Failure is { } diffFailure
            ? Diff(PullRequestViewChangesOutcome.Answered, diffFailure, diff.FailureMessage, revision, compareTo)
            : new PullRequestViewFileDiffContent(PullRequestViewChangesOutcome.Answered, diff.Source, diff.ReadAt, null, null, revision, compareTo, diff.Value);
    }

    /// <summary>Reads the iterations or commits of the pull request in the client, newest first.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="identity">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The revisions, or null when the client is not active or does not reach the pull request.</returns>
    public async Task<PullRequestViewRevisionsContent?> GetRevisionsAsync(Guid clientId, PullRequestIdentity identity, CancellationToken ct)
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
            return Revisions(unavailable, null);
        }

        var overview = await this.ReadOverviewPartAsync(context, withContent: false, ct).ConfigureAwait(false);
        if (overview.Failure is { } overviewFailure)
        {
            return Revisions(overviewFailure, overview.FailureMessage);
        }

        var current = CurrentRevision(overview);
        var revisions = await this.ReadRevisionsPartAsync(context, current, ct).ConfigureAwait(false);
        return revisions.Failure is { } failure
            ? Revisions(failure, revisions.FailureMessage)
            : new PullRequestViewRevisionsContent(
                revisions.Source, revisions.ReadAt, null, null, current, revisions.Value!.Revisions, revisions.Value.Truncated);
    }

    private static PullRequestViewRevisionsContent Revisions(PullRequestViewLiveFailure failure, string? message) =>
        new(PullRequestViewContentSource.Unavailable, null, failure, message, PullRequestViewRevision.None, [], false);

    private static PullRequestViewFilesContent Files(
        PullRequestViewChangesOutcome outcome,
        PullRequestViewLiveFailure? failure,
        string? message,
        string? compareTo,
        string? lastReviewed) =>
        new(outcome, PullRequestViewContentSource.Unavailable, null, failure, message, PullRequestViewRevision.None, compareTo, lastReviewed, []);

    private static PullRequestViewFileDiffContent Diff(
        PullRequestViewChangesOutcome outcome,
        PullRequestViewLiveFailure? failure,
        string? message,
        PullRequestViewRevision revision,
        string? compareTo) =>
        new(outcome, PullRequestViewContentSource.Unavailable, null, failure, message, revision, compareTo, null);

    // The revision of the overview read: the read itself, or the summary of the copy when the stored overview is current.
    // A file list that found a newer revision than the stored overview deleted the overview, so the two agree.
    private static PullRequestViewRevision CurrentRevision(PartRead<PullRequestViewLiveOverview> overview) =>
        overview.Value?.Revision ?? overview.Summary?.Revision ?? PullRequestViewRevision.None;

    // The file list of the revision. The diffs that the listing of the provider held are stored with it as diff parts, and
    // the stored file list holds no diffs. A listing of a newer revision is stored under that revision.
    private Task<PartRead<PullRequestViewChanges>> ReadChangesPartAsync(
        LiveContext context,
        PullRequestViewRevision revision,
        string? compareTo,
        CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.Files(revision.Key, compareTo),
            (reader, token) => reader.ReadChangesAsync(context.Target!, compareTo, token),
            changes => new PullRequestViewCopyWrite(
                Serialize(changes with { Diffs = [] }),
                Revision: changes.Revision,
                Diffs: changes.Diffs.Select(diff => new PullRequestViewCopyDiff(diff.Path, Serialize(diff))).ToList()),
            withContent: true,
            ct,
            changes => PullRequestViewCopyPart.Files(changes.Revision.Key, compareTo));

    // A comparison reads content only between commits of the pull request: the head commit of a completed ProPR review or
    // of a reviewed mark of the user, which need no provider read, or a revision in the revision list of the pull request.
    // A change of the marks accepts only the current head and the revisions of the pull request, so the head of a mark was
    // a revision when the user marked the file, and it stays a valid comparison after a force push removed it from the
    // list. Without a comparison there is nothing to check.
    private async Task<ComparisonCheck> CheckComparisonAsync(
        LiveContext context,
        PullRequestViewRevision current,
        string? compareTo,
        IReadOnlyList<string> reviewed,
        Guid? userId,
        CancellationToken ct)
    {
        if (compareTo is null || reviewed.Contains(compareTo, StringComparer.Ordinal))
        {
            return new ComparisonCheck(true, null, null);
        }

        if (userId is { } user && marks is not null)
        {
            var marked = await marks.ReadAsync(user, context.Location.ClientId, context.Identity, ct).ConfigureAwait(false);
            if (marked.Any(mark => string.Equals(mark.HeadSha, compareTo, StringComparison.OrdinalIgnoreCase)))
            {
                return new ComparisonCheck(true, null, null);
            }
        }

        var revisions = await this.ReadRevisionsPartAsync(context, current, ct).ConfigureAwait(false);
        return revisions.Failure is { } failure
            ? new ComparisonCheck(false, failure, revisions.FailureMessage)
            : new ComparisonCheck(revisions.Value!.Contains(compareTo), null, null);
    }

    // The revision list of the current revision. A push after the overview read can add a newer commit to the list, which
    // the copy keeps under the revision of the overview until the next overview read finds the new revision.
    private Task<PartRead<PullRequestViewRevisions>> ReadRevisionsPartAsync(LiveContext context, PullRequestViewRevision revision, CancellationToken ct) =>
        this.ReadPartAsync(
            context,
            PullRequestViewCopyPart.Revisions(revision.Key),
            (reader, token) => reader.ReadRevisionsAsync(context.Target!, token),
            revisions => new PullRequestViewCopyWrite(Serialize(revisions)),
            withContent: true,
            ct);

    // A path longer than the column of a diff part cannot be stored, so its diff is read live on every request.
    private Task<PartRead<PullRequestViewFileDiff>> ReadDiffPartAsync(
        LiveContext context,
        PullRequestViewRevision revision,
        PullRequestViewChangedFile file,
        string? compareTo,
        CancellationToken ct)
    {
        Task<PullRequestViewFileDiff> Read(IPullRequestViewReader reader, CancellationToken token) =>
            reader.ReadFileDiffAsync(context.Target!, revision, file, compareTo, token);

        return file.Path.Length > PullRequestViewCopyOptions.MaxFilePathLength
            ? this.ReadLiveAsync(context, Read, ct)
            : this.ReadPartAsync(
                context,
                PullRequestViewCopyPart.Diff(revision.Key, compareTo, file.Path),
                Read,
                diff => new PullRequestViewCopyWrite(Serialize(diff)),
                withContent: true,
                ct);
    }

    private sealed record ComparisonCheck(bool Known, PullRequestViewLiveFailure? Failure, string? FailureMessage);
}
