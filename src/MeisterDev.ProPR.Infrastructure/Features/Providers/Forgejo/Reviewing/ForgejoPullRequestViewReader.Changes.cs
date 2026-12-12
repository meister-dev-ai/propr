// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

// The file listing of a Forgejo pull request holds the line counts and no patch, so ProPR builds the diff of a file from
// its raw content at the base and at the head.
internal sealed partial class ForgejoPullRequestViewReader
{
    private const string ComparisonOutsideHistory =
        "The commit to compare with is no longer part of the history of the branch, for example after a rebase or a force push. Show all changes instead.";

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);
            var revision = Revision(pullRequest);
            var files = compareTo is null
                ? (await this.ReadFileListingAsync(connection, host, repositoryPath, target, revision, ct).ConfigureAwait(false))
                .Select(ToChangedFile)
                .ToList()
                : await this.ReadComparisonAsync(connection, host, repositoryPath, compareTo, revision, ct).ConfigureAwait(false);
            return new PullRequestViewChanges(revision, files, []);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewFileDiff> ReadFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision revision,
        PullRequestViewChangedFile file,
        string? compareTo,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(file);
        // The extension of a binary file spares the reads, and the content of each side shows binary files of other names.
        if (BinaryFileDetector.IsBinary(file.Path))
        {
            return PullRequestViewDiffs.Binary(file);
        }

        var baseCommit = compareTo ?? revision.BaseSha;
        if (string.IsNullOrWhiteSpace(baseCommit) || string.IsNullOrWhiteSpace(revision.HeadSha))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The revision names no head or base commit.");
        }

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var repositoryPath = await this.ResolveRepositoryPathAsync(connection, host, target.RepositoryId, ct).ConfigureAwait(false);
            var baseContent = file.ChangeType == ChangeType.Add
                ? PullRequestViewFileContent.None
                : await this.ReadRawAsync(connection, host, repositoryPath, file.OriginalPath ?? file.Path, baseCommit, ct).ConfigureAwait(false);
            var headContent = file.ChangeType == ChangeType.Delete
                ? PullRequestViewFileContent.None
                : await this.ReadRawAsync(connection, host, repositoryPath, file.Path, revision.HeadSha, ct).ConfigureAwait(false);
            return PullRequestViewDiffs.FromContent(file, baseContent, headContent);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    // A copied file does not exist at the base under its path, so its diff shows it as added.
    private static PullRequestViewChangedFile ToChangedFile(FileResponse file)
    {
        var changeType = file.Status?.Trim().ToLowerInvariant() switch
        {
            "added" or "copied" => ChangeType.Add,
            "deleted" or "removed" => ChangeType.Delete,
            "renamed" => ChangeType.Rename,
            _ => ChangeType.Edit,
        };
        return new PullRequestViewChangedFile(
            file.FileName,
            changeType == ChangeType.Rename && !string.IsNullOrWhiteSpace(file.PreviousFileName) ? file.PreviousFileName : null,
            changeType,
            file.Additions,
            file.Deletions);
    }

    private async Task<PullRequestResponse> ReadPullRequestAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        var pullRequest = await this.ReadAsync<PullRequestResponse>(connection, host, PullRequestPath(repositoryPath, target), "the pull request", ct)
            .ConfigureAwait(false);
        ThrowIfAnotherRepository(target.RepositoryId, pullRequest.Base?.RepoId);
        return pullRequest;
    }

    // Forgejo lists the files of the head at the time of each page, and a push can change the head during the read. The
    // pull request is read again after the listing, and a changed revision fails the read.
    private async Task<IReadOnlyList<FileResponse>> ReadFileListingAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        PullRequestViewTarget target,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        var files = await ProviderRestPager.LoadAllAsync(
                (page, pageSize, pageCt) => this.ReadPageAsync<FileResponse>(
                    connection,
                    host,
                    $"{PullRequestPath(repositoryPath, target)}/files",
                    page,
                    pageSize,
                    "the changed files of the pull request",
                    pageCt),
                file => file.FileName,
                $"Forgejo's changed files of pull request {target.Number.ToString(CultureInfo.InvariantCulture)}",
                ct,
                PageSize,
                PullRequestViewPaging.MaxPages,
                requireComplete: true)
            .ConfigureAwait(false);
        var after = await this.ReadPullRequestAsync(connection, host, repositoryPath, target, ct).ConfigureAwait(false);
        if (Revision(after).Key != revision.Key)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed, "The pull request received new commits during the read. Load its changes again.");
        }

        return files;
    }

    // The comparison names both commits, so a push during the read does not change it. Forgejo compares from the merge
    // base of the two commits, which is the reviewed head only while the head descends from it. The comparison in the
    // other direction lists the commits of the reviewed head that the head does not contain, and any such commit means
    // that a rebase or a force push removed the reviewed head from the history of the branch.
    private async Task<IReadOnlyList<PullRequestViewChangedFile>> ReadComparisonAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        string compareTo,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision.HeadSha))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Forgejo returned the pull request without a head commit.");
        }

        var reverse = await this.ReadAsync<CompareResponse>(
                connection,
                host,
                $"/repos/{repositoryPath}/compare/{Uri.EscapeDataString(revision.HeadSha)}...{Uri.EscapeDataString(compareTo)}",
                "the comparison of two commits",
                ct)
            .ConfigureAwait(false);
        if (reverse.TotalCommits > 0)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, ComparisonOutsideHistory);
        }

        var comparison = await this.ReadAsync<CompareResponse>(
                connection,
                host,
                $"/repos/{repositoryPath}/compare/{Uri.EscapeDataString(compareTo)}...{Uri.EscapeDataString(revision.HeadSha)}",
                "the comparison of two commits",
                ct)
            .ConfigureAwait(false);
        return CombineCommitFiles(comparison.Commits ?? []);
    }

    // Forgejo lists the files of a comparison commit by commit, with the status of each commit and without line counts,
    // so a file that several commits touch appears once per commit. The reader combines the entries of a file from the
    // oldest commit to the newest: the first entry shows whether the file existed at the reviewed head, and the last one
    // whether it exists at the head. A file that did not exist at either end is left out. Forgejo lists a rename here as a
    // deletion of the old path and an addition of the new path, and the file list shows it that way.
    private static List<PullRequestViewChangedFile> CombineCommitFiles(IReadOnlyList<CommitResponse> commitsNewestFirst)
    {
        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        var last = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in commitsNewestFirst.Reverse().SelectMany(commit => commit.Files ?? []))
        {
            var status = file.Status?.Trim().ToLowerInvariant() ?? string.Empty;
            first.TryAdd(file.FileName, status);
            last[file.FileName] = status;
        }

        return first.Keys
            .Order(StringComparer.Ordinal)
            .Select(path => (Added: first[path] is "added" or "copied" or "renamed", Removed: last[path] is "removed" or "deleted") switch
            {
                (true, true) => null,
                (true, false) => new PullRequestViewChangedFile(path, null, ChangeType.Add),
                (false, true) => new PullRequestViewChangedFile(path, null, ChangeType.Delete),
                (false, false) => new PullRequestViewChangedFile(path, null, ChangeType.Edit),
            })
            .OfType<PullRequestViewChangedFile>()
            .ToList();
    }

    // The raw endpoint returns the content of a file at a commit as it is stored. Each segment of the path is escaped,
    // so a slash keeps separating the folders. The content is read with the size limit of a diff.
    private async Task<PullRequestViewFileContent> ReadRawAsync(
        ForgejoConnectionVerifier.ForgejoConnectionContext connection,
        ProviderHostRef host,
        string repositoryPath,
        string path,
        string commit,
        CancellationToken ct)
    {
        var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/raw/{escapedPath}", $"ref={Uri.EscapeDataString(commit)}"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the content of the file");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await PullRequestViewFileContent.ReadAsync(stream, ct).ConfigureAwait(false);
    }

    private sealed record FileResponse(
        [property: JsonPropertyName("filename")]
        string FileName,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("previous_filename")]
        string? PreviousFileName,
        [property: JsonPropertyName("additions")]
        int? Additions,
        [property: JsonPropertyName("deletions")]
        int? Deletions);

    private sealed record CompareResponse(
        [property: JsonPropertyName("total_commits")]
        int TotalCommits,
        [property: JsonPropertyName("commits")]
        IReadOnlyList<CommitResponse>? Commits);

    private sealed record CommitResponse([property: JsonPropertyName("files")] IReadOnlyList<CommitFileResponse>? Files);

    private sealed record CommitFileResponse(
        [property: JsonPropertyName("filename")]
        string FileName,
        [property: JsonPropertyName("status")] string? Status);
}
