// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

// GitHub lists the commits of a pull request oldest first, with their parents, and at most 250 of them. The changes of a
// commit come from the comparison of its first parent with the commit. A commit descends from its first parent, so the
// merge base of the comparison is the parent itself, and the comparison holds the patch of every file.
internal sealed partial class GitHubPullRequestViewReader
{
    private const string TooManyCommitFiles =
        "GitHub lists at most 300 changed files of a comparison, so ProPR cannot list the changes of this commit.";

    /// <inheritdoc />
    public async Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        var host = EnsureTarget(target);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var number = target.Number.ToString(CultureInfo.InvariantCulture);
            var (commits, truncated) = await PullRequestViewRevisionPager.ReadAsync(
                    (page, pageSize, pageCt) => this.GetRestPageAsync<CommitResponse>(
                        context, host, $"{path.RestPath}/pulls/{number}/commits", "commits", page, pageSize, pageCt),
                    ct)
                .ConfigureAwait(false);
            return new PullRequestViewCommits(
                commits
                    .Select(commit => PullRequestViewCommitReads.Commit(
                        commit.Sha,
                        commit.Parents?.Select(parent => parent.Sha),
                        commit.Commit?.Message,
                        false,
                        commit.Commit?.Author?.Name,
                        commit.Commit?.Author?.Date))
                    .OfType<PullRequestViewCommit>()
                    .ToList(),
                truncated || commits.Count >= MaxListedCommits);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the commits of the pull request.");
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadCommitChangesAsync(PullRequestViewTarget target, PullRequestViewCommit commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var host = EnsureTarget(target);
        var revision = PullRequestViewCommitReads.RevisionOf(commit.Sha, commit.Parents);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var files = await this.ReadComparedFilesAsync(context, host, path, revision.BaseSha!, revision.HeadSha!, TooManyCommitFiles, ct)
                .ConfigureAwait(false);
            var changed = files.Select(ToChangedFile).ToList();
            return new PullRequestViewChanges(
                revision,
                changed,
                changed.Zip(files, (file, listed) => PullRequestViewDiffs.FromPatch(file, listed.Patch, MissingPatch)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the changes of the commit.");
        }
    }

    /// <inheritdoc />
    /// <remarks>GitHub has no diff of one file, so the reader reads the comparison again and takes the patch of the file.</remarks>
    public async Task<PullRequestViewFileDiff> ReadCommitFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision commit,
        PullRequestViewChangedFile file,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(file);
        var changes = await this.ReadCommitChangesAsync(target, PullRequestViewCommitReads.CommitOf(commit), ct).ConfigureAwait(false);
        return changes.Diffs.FirstOrDefault(diff => string.Equals(diff.Path, file.Path, StringComparison.Ordinal))
               ?? PullRequestViewDiffs.Unavailable(file, "GitHub does not list this file in the changes of the commit.");
    }
}
