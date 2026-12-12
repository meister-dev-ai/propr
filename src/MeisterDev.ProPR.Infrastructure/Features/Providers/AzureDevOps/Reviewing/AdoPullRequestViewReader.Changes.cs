// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

// The changes of an Azure DevOps pull request are the changes of its newest iteration, and a comparison with an earlier
// revision compares with the iteration whose head commit it names. Azure DevOps lists no line counts and has no patch
// API, so ProPR builds the diff of a file from its content at the base and at the head and counts the lines in it.
internal sealed partial class AdoPullRequestViewReader
{
    private const string MissingContent = "Azure DevOps returned no content for this file.";

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct)
    {
        EnsureTarget(target);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var latest = await GetLatestRevisionAsync(gitClient, target.ProviderProjectKey, target.RepositoryId, target.Number, ct)
                .ConfigureAwait(false);
            if (latest is null || !int.TryParse(latest.ProviderRevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out var iteration))
            {
                throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "Azure DevOps lists no iteration of the pull request.");
            }

            int? compareToIteration = compareTo is null ? null : await FindIterationAsync(gitClient, target, compareTo, ct).ConfigureAwait(false);
            var changes = await AdoPullRequestIterationChangePager.LoadAllAsync(
                    (top, skip, token) => gitClient.GetPullRequestIterationChangesAsync(
                        target.ProviderProjectKey,
                        target.RepositoryId,
                        target.Number,
                        iteration,
                        top,
                        skip,
                        compareToIteration,
                        cancellationToken: token),
                    ct)
                .ConfigureAwait(false);
            return new PullRequestViewChanges(
                new PullRequestViewRevision(latest.HeadSha, latest.BaseSha, iteration),
                changes.Select(ToChangedFile).OfType<PullRequestViewChangedFile>().ToList(),
                []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the changes of the pull request.");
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
        EnsureTarget(target);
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

        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var baseContent = file.ChangeType == ChangeType.Add
                ? PullRequestViewFileContent.None
                : await ReadContentAsync(gitClient, target, file.OriginalPath ?? file.Path, baseCommit, ct).ConfigureAwait(false);
            var headContent = file.ChangeType == ChangeType.Delete
                ? PullRequestViewFileContent.None
                : await ReadContentAsync(gitClient, target, file.Path, revision.HeadSha, ct).ConfigureAwait(false);
            return PullRequestViewDiffs.FromContent(file, baseContent, headContent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the content of the file.");
        }
    }

    // A folder has no diff. A renamed file carries its old path in the source server item, and in the original path
    // when Azure DevOps leaves the source server item empty. The Git objects of both sides give the diff version. The
    // changes of a pull request and of a commit have the same shape.
    private static PullRequestViewChangedFile? ToChangedFile(GitChange change)
    {
        if (AdoPrFetcher.CreateSummaryFromChange(change) is not { } summary)
        {
            return null;
        }

        var oldPath = string.IsNullOrWhiteSpace(change.SourceServerItem) ? change.OriginalPath : change.SourceServerItem;
        var originalPath = summary.ChangeType == ChangeType.Rename && !string.IsNullOrWhiteSpace(oldPath)
            ? AdoPrFetcher.ToRepoRelativePath(oldPath)
            : null;
        return new PullRequestViewChangedFile(
            summary.Path,
            originalPath,
            summary.ChangeType,
            DiffVersion: PullRequestViewDiffVersions.FromObjects(summary.ChangeType, change.Item?.OriginalObjectId, change.Item?.ObjectId));
    }

    // The newest iteration whose head commit is the comparison commit. Every push creates an iteration, so the head commit
    // of a reviewed revision has one.
    private static async Task<int> FindIterationAsync(GitHttpClient gitClient, PullRequestViewTarget target, string compareTo, CancellationToken ct)
    {
        var iterations = await gitClient.GetPullRequestIterationsAsync(
                target.ProviderProjectKey,
                target.RepositoryId,
                target.Number,
                false,
                null,
                ct)
            .ConfigureAwait(false);
        return iterations
                   .Where(candidate => string.Equals(candidate.SourceRefCommit?.CommitId, compareTo, StringComparison.OrdinalIgnoreCase))
                   .Select(candidate => candidate.Id)
                   .Max()
               ?? throw new PullRequestViewReadException(
                   PullRequestViewReadFailure.Failed, "Azure DevOps lists no iteration of the pull request at the commit of the comparison.");
    }

    // The content endpoint streams the file, so the read stops at the size limit of a diff. A file that Azure DevOps does
    // not find at the commit, or an answer without content, leaves the content unknown, and the diff is unavailable.
    private static async Task<PullRequestViewFileContent> ReadContentAsync(
        GitHttpClient gitClient,
        PullRequestViewTarget target,
        string path,
        string commit,
        CancellationToken ct)
    {
        Stream? stream;
        try
        {
            stream = await gitClient.GetItemContentAsync(
                    target.ProviderProjectKey,
                    target.RepositoryId,
                    "/" + path.TrimStart('/'),
                    null, // scopePath
                    null, // recursionLevel
                    null, // includeContentMetadata
                    null, // latestProcessedChange
                    null, // download
                    new GitVersionDescriptor { VersionType = GitVersionType.Commit, Version = commit },
                    true, // includeContent
                    null, // resolveLfs
                    null, // sanitize
                    null, // userState
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return PullRequestViewFileContent.Unavailable($"Azure DevOps does not find the file {path} at commit {commit}.");
        }

        if (stream is null)
        {
            return PullRequestViewFileContent.Unavailable(MissingContent);
        }

        await using (stream)
        {
            return await PullRequestViewFileContent.ReadAsync(stream, ct).ConfigureAwait(false);
        }
    }
}
