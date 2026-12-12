// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

// GitLab lists the commits of a merge request newest first. The documented answer of the listing names no parents, so the
// reader reads the parents of a commit from the commit itself when the listing has none. The changes of a commit come from
// the direct comparison of its first parent with the commit, which holds a diff per file.
internal sealed partial class GitLabPullRequestViewReader
{
    /// <inheritdoc />
    public async Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var (commits, truncated) = await PullRequestViewRevisionPager.ReadAsync(
                    (page, pageSize, pageCt) => this.ReadCommitPageAsync(connection, host, target, page, pageSize, pageCt),
                    ct)
                .ConfigureAwait(false);
            return new PullRequestViewCommits(
                commits
                    .Select(commit => PullRequestViewCommitReads.Commit(
                        commit.Id,
                        commit.ParentIds,
                        commit.Message ?? commit.Title,
                        false,
                        commit.AuthorName,
                        commit.AuthoredDate ?? commit.CreatedAt))
                    .OfType<PullRequestViewCommit>()
                    .ToList(),
                truncated);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadCommitChangesAsync(PullRequestViewTarget target, PullRequestViewCommit commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(commit);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var parents = commit.Parents.Count > 0
                ? commit.Parents
                : PullRequestViewCommitReads.Parents((await this.ReadCommitAsync(connection, host, target, commit.Sha, ct).ConfigureAwait(false)).ParentIds);
            var revision = PullRequestViewCommitReads.RevisionOf(commit.Sha, parents);
            var entries = await this.ReadComparedDiffsAsync(connection, host, target, revision.BaseSha!, revision.HeadSha!, ct).ConfigureAwait(false);
            return Changes(revision, entries);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>GitLab has no diff of one file, so the reader reads the comparison again and takes the diff of the file.</remarks>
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
               ?? PullRequestViewDiffs.Unavailable(file, "GitLab does not list this file in the changes of the commit.");
    }

    private async Task<SingleCommitResponse> ReadCommitAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        string commit,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{ProjectPath(target)}/repository/commits/{Uri.EscapeDataString(commit)}"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the commit");
        return await response.Content.ReadFromJsonAsync<SingleCommitResponse>(ct).ConfigureAwait(false)
               ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the commit.");
    }

    private sealed record SingleCommitResponse(
        [property: JsonPropertyName("parent_ids")]
        IReadOnlyList<string?>? ParentIds);
}
