// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

// Forgejo lists the commits of a pull request newest first, with their parents. The commit itself lists the files that it
// changes against its first parent, each as added, modified or removed and without line counts; Forgejo detects no renames
// there, so a moved file appears as a removed and an added path. The diff of a file is built from its raw content at the
// parent and at the commit, as for the changes of the pull request.
internal sealed partial class ForgejoPullRequestViewReader
{
    /// <inheritdoc />
    public async Task<PullRequestViewCommits> ReadCommitsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var (commits, truncated) = await PullRequestViewRevisionPager.ReadAsync(
                    (page, pageSize, pageCt) => this.ReadPageAsync<RevisionCommitResponse>(
                        connection,
                        host,
                        $"{PullRequestPath(repositoryPath, target)}/commits",
                        page,
                        pageSize,
                        "the commits of the pull request",
                        pageCt,
                        "files=false&verification=false"),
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
                        commit.Commit?.Author?.Date ?? commit.Created))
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
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var detail = await this.ReadAsync<SingleCommitResponse>(
                    connection,
                    host,
                    $"/repos/{repositoryPath}/git/commits/{Uri.EscapeDataString(commit.Sha)}",
                    "the commit",
                    ct,
                    "stat=false&verification=false&files=true")
                .ConfigureAwait(false);
            var revision = PullRequestViewCommitReads.RevisionOf(commit.Sha, PullRequestViewCommitReads.Parents(detail.Parents?.Select(parent => parent.Sha)));
            var files = (detail.Files ?? [])
                .Where(file => !string.IsNullOrWhiteSpace(file.FileName))
                .DistinctBy(file => file.FileName, StringComparer.Ordinal)
                .OrderBy(file => file.FileName, StringComparer.Ordinal)
                .Select(file => new PullRequestViewChangedFile(
                    file.FileName,
                    null,
                    file.Status?.Trim().ToLowerInvariant() switch
                    {
                        "added" or "copied" => ChangeType.Add,
                        "removed" or "deleted" => ChangeType.Delete,
                        _ => ChangeType.Edit,
                    }))
                .ToList();
            return new PullRequestViewChanges(revision, files, []);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <inheritdoc />
    public Task<PullRequestViewFileDiff> ReadCommitFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision commit,
        PullRequestViewChangedFile file,
        CancellationToken ct) =>
        this.ReadFileDiffAsync(target, commit, file, null, ct);

    private sealed record SingleCommitResponse(
        [property: JsonPropertyName("parents")]
        IReadOnlyList<RevisionCommitParentResponse>? Parents,
        [property: JsonPropertyName("files")] IReadOnlyList<CommitFileResponse>? Files);
}
