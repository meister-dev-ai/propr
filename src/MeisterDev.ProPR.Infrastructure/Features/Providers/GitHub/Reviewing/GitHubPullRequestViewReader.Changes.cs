// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

// The file listing of a GitHub pull request holds the line counts and a patch per file, so one read returns the diffs of
// every file. GitHub lists at most 3,000 files of a pull request and 300 files of a comparison without saying that it left
// files out, so the reader fails a listing that reaches these limits. GitHub also leaves out the patch of a binary file
// and of a very large diff.
internal sealed partial class GitHubPullRequestViewReader
{
    private const string MissingPatch =
        "GitHub returns no patch for this file. GitHub leaves out the patch of binary files and of very large diffs.";

    private const int MaxComparisonFiles = 300;

    private const string ComparisonOutsideHistory =
        "The commit to compare with is no longer part of the history of the branch, for example after a rebase or a force push. Show all changes instead.";

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct)
    {
        var host = EnsureTarget(target);
        var context = await this.VerifyAsync(target, host, ct).ConfigureAwait(false);
        try
        {
            var path = await this.ResolveRepositoryPathAsync(context, host, target, ct).ConfigureAwait(false);
            var pullRequest = await this.ReadPullRequestAsync(context, host, path, target.Number, ct).ConfigureAwait(false);
            var revision = new PullRequestViewRevision(pullRequest.Head?.Sha, pullRequest.Base?.Sha);
            var files = compareTo is null
                ? await this.ReadFileListingAsync(context, host, path, target.Number, revision, ct).ConfigureAwait(false)
                : await this.ReadComparisonAsync(context, host, path, compareTo, revision, ct).ConfigureAwait(false);
            var changed = files.Select(ToChangedFile).ToList();
            return new PullRequestViewChanges(
                revision,
                changed,
                changed.Zip(files, (file, listed) => PullRequestViewDiffs.FromPatch(file, listed.Patch, MissingPatch)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the changes of the pull request.");
        }
    }

    /// <inheritdoc />
    /// <remarks>GitHub has no diff of one file, so the reader reads the listing again and takes the patch of the file.</remarks>
    public async Task<PullRequestViewFileDiff> ReadFileDiffAsync(
        PullRequestViewTarget target,
        PullRequestViewRevision revision,
        PullRequestViewChangedFile file,
        string? compareTo,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(file);
        var changes = await this.ReadChangesAsync(target, compareTo, ct).ConfigureAwait(false);
        if (changes.Revision.Key != revision.Key)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The pull request has new commits. Load its changes again.");
        }

        return changes.Diffs.FirstOrDefault(diff => string.Equals(diff.Path, file.Path, StringComparison.Ordinal))
               ?? PullRequestViewDiffs.Unavailable(file, "GitHub no longer lists this file in the changes of the pull request.");
    }

    private static PullRequestViewChangedFile ToChangedFile(FileResponse file)
    {
        var changeType = GitHubPullRequestFetcher.MapChangeType(file.Status);
        return new PullRequestViewChangedFile(
            file.FileName,
            changeType == ChangeType.Rename && !string.IsNullOrWhiteSpace(file.PreviousFileName) ? file.PreviousFileName : null,
            changeType,
            file.Additions,
            file.Deletions,
            PullRequestViewDiffVersions.FromPatch(file.Sha, file.Patch));
    }

    // GitHub lists the files of the head at the time of each page, and a push can change the head during the read. The
    // pull request is read again after the listing, and a changed revision fails the read.
    private async Task<IReadOnlyList<FileResponse>> ReadFileListingAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        int number,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        var text = number.ToString(CultureInfo.InvariantCulture);
        var files = await ProviderRestPager.LoadAllAsync(
                (page, pageSize, pageCt) => this.GetRestPageAsync<FileResponse>(
                    context, host, $"{path.RestPath}/pulls/{text}/files", "changed files", page, pageSize, pageCt),
                file => file.FileName,
                $"GitHub's changed files of pull request {text}",
                ct,
                maxPages: PullRequestViewPaging.MaxPages,
                requireComplete: true)
            .ConfigureAwait(false);
        var after = await this.ReadPullRequestAsync(context, host, path, number, ct).ConfigureAwait(false);
        if (new PullRequestViewRevision(after.Head?.Sha, after.Base?.Sha).Key != revision.Key)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed, "The pull request received new commits during the read. Load its changes again.");
        }

        if (after.ChangedFiles is { } changedFiles && changedFiles > files.Count)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"GitHub listed {files.Count} of the {changedFiles} changed files of the pull request. GitHub lists at most 3,000 files."));
        }

        return files;
    }

    // The comparison names both commits, so a push during the read does not change it. GitHub returns every file of a
    // comparison on its first page. GitHub compares from the merge base of the two commits, which is the reviewed head only
    // while the head descends from it; the status of the comparison is then ahead or identical. After a rebase or a force
    // push the status is diverged or behind, and the files from the merge base are not the changes since the review.
    private async Task<IReadOnlyList<FileResponse>> ReadComparisonAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        string compareTo,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision.HeadSha))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitHub returned the pull request without a head commit.");
        }

        return await this.ReadComparedFilesAsync(
                context,
                host,
                path,
                compareTo,
                revision.HeadSha,
                "GitHub lists at most 300 changed files of a comparison, so ProPR cannot list the changes since that commit. Show all changes instead.",
                ct)
            .ConfigureAwait(false);
    }

    // The files that changed from one commit to another, with a patch per file. GitHub returns every file of a comparison
    // on its first page and at most 300 of them.
    private async Task<IReadOnlyList<FileResponse>> ReadComparedFilesAsync(
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        RepositoryPath path,
        string from,
        string to,
        string tooManyFiles,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"{path.RestPath}/compare/{Uri.EscapeDataString(from)}...{Uri.EscapeDataString(to)}"),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        ThrowIfFailed(response, "comparison");
        var comparison = await ReadAsync<CompareResponse>(response, ct).ConfigureAwait(false);
        if (comparison.Status is "diverged" or "behind")
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, ComparisonOutsideHistory);
        }

        var files = comparison.Files ?? [];
        if (files.Count >= MaxComparisonFiles)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, tooManyFiles);
        }

        return files;
    }

    private sealed record FileResponse(
        [property: JsonPropertyName("filename")]
        string FileName,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("previous_filename")]
        string? PreviousFileName,
        [property: JsonPropertyName("patch")] string? Patch,
        [property: JsonPropertyName("additions")]
        int? Additions,
        [property: JsonPropertyName("deletions")]
        int? Deletions,
        [property: JsonPropertyName("sha")] string? Sha = null);

    private sealed record CompareResponse(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("files")] IReadOnlyList<FileResponse>? Files);
}
