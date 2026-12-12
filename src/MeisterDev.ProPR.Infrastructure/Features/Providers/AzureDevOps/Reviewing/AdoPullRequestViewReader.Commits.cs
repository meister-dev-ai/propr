// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

// Azure DevOps lists the commits of a pull request newest first, page by page with a continuation token. The listing names
// no parents and shortens a long commit message, which it marks as truncated. The changes of a commit are listed against
// its first parent, page by page, and the parents come from the commit itself. Azure DevOps has no patch API, so the diff
// of a file is built from its content at the parent and at the commit, as for the changes of the pull request.
internal sealed partial class AdoPullRequestViewReader
{
    private const int CommitPageSize = 100;

    private const int CommitChangePageSize = 1000;

    /// <inheritdoc />
    public async Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        EnsureTarget(target);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var commits = new List<GitCommitRef>();
            string? continuation = null;
            var stalled = false;
            do
            {
                var page = await gitClient.GetPullRequestCommitsPagedAsync(
                        target.ProviderProjectKey,
                        target.RepositoryId,
                        target.Number,
                        CommitPageSize,
                        continuation,
                        null,
                        ct)
                    .ConfigureAwait(false);
                commits.AddRange(page);
                // A page that repeats the token or holds no commit would not advance the read. Azure DevOps still announced
                // more commits, so the list counts as truncated.
                stalled = !string.IsNullOrEmpty(page.ContinuationToken) && (page.Count == 0 || page.ContinuationToken == continuation);
                continuation = stalled ? null : page.ContinuationToken;
            } while (!string.IsNullOrEmpty(continuation) && commits.Count <= PullRequestViewCommits.MaxCommits);

            var listed = commits
                .Select(commit => PullRequestViewCommitReads.Commit(
                    commit.CommitId,
                    commit.Parents,
                    commit.Comment,
                    commit.CommentTruncated,
                    commit.Author?.Name,
                    commit.Author is { } author ? ToUtc(author.Date) : null))
                .OfType<PullRequestViewCommit>()
                .DistinctBy(commit => commit.Sha, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new PullRequestViewCommits(
                listed.Take(PullRequestViewCommits.MaxCommits).ToList(),
                listed.Count > PullRequestViewCommits.MaxCommits || !string.IsNullOrEmpty(continuation) || stalled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the commits of the pull request.");
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadCommitChangesAsync(PullRequestViewTarget target, PullRequestViewCommit commit, CancellationToken ct)
    {
        EnsureTarget(target);
        ArgumentNullException.ThrowIfNull(commit);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var parents = commit.Parents;
            if (parents.Count == 0)
            {
                var detail = await gitClient.GetCommitAsync(target.ProviderProjectKey, commit.Sha, target.RepositoryId, 0, null, ct).ConfigureAwait(false);
                parents = PullRequestViewCommitReads.Parents(detail?.Parents);
            }

            var revision = PullRequestViewCommitReads.RevisionOf(commit.Sha, parents);
            var changes = new List<GitChange>();
            for (var skip = 0;; skip += CommitChangePageSize)
            {
                var page = await gitClient.GetChangesAsync(
                        target.ProviderProjectKey,
                        commit.Sha,
                        target.RepositoryId,
                        CommitChangePageSize,
                        skip,
                        null,
                        ct)
                    .ConfigureAwait(false);
                var entries = page?.Changes?.ToList() ?? [];
                changes.AddRange(entries);
                if (entries.Count < CommitChangePageSize)
                {
                    break;
                }

                if (skip / CommitChangePageSize >= PullRequestViewPaging.MaxPages)
                {
                    throw new PullRequestViewReadException(
                        PullRequestViewReadFailure.Failed, "Azure DevOps lists more changes of the commit than ProPR reads.");
                }
            }

            return new PullRequestViewChanges(revision, changes.Select(ToChangedFile).OfType<PullRequestViewChangedFile>().ToList(), []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the changes of the commit.");
        }
    }

    /// <inheritdoc />
    public Task<PullRequestViewFileDiff> ReadCommitFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision commit,
        PullRequestViewChangedFile file,
        CancellationToken ct) =>
        this.ReadFileDiffAsync(target, commit, file, null, ct);
}
