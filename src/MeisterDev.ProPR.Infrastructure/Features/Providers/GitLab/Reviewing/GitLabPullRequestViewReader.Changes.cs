// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

// The change listing of a GitLab merge request holds a diff per file and the revision it belongs to, so one read
// returns the diffs of every file. GitLab does not page the listing: past the diff limits of the host it leaves files
// out and sets an overflow flag, and it can mark the diff of a single file as too large or collapsed and leave it empty.
// GitLab lists no line counts, so the reader counts the lines in each diff.
internal sealed partial class GitLabPullRequestViewReader
{
    private const string TooLarge = "GitLab reports the diff of this file as too large and does not return it.";
    private const string Collapsed = "GitLab collapsed the diff of this file because the merge request exceeds the diff limits of the host.";
    private const string MissingDiff = "GitLab returns no diff for this file.";

    /// <inheritdoc />
    public async Task<PullRequestViewChanges> ReadChangesAsync(PullRequestViewTarget target, string? compareTo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            PullRequestViewRevision revision;
            IReadOnlyList<ChangeResponse> entries;
            if (compareTo is null)
            {
                var listing = await this.ReadChangeListingAsync(connection, host, target, ct).ConfigureAwait(false);
                revision = new PullRequestViewRevision(listing.DiffRefs?.HeadSha ?? listing.Sha, listing.DiffRefs?.BaseSha);
                entries = listing.Changes ?? [];
            }
            else
            {
                var mergeRequest = await this.ReadMergeRequestAsync(connection, host, target, ct).ConfigureAwait(false);
                revision = new PullRequestViewRevision(mergeRequest.DiffRefs?.HeadSha ?? mergeRequest.Sha, mergeRequest.DiffRefs?.BaseSha);
                entries = await this.ReadComparisonAsync(connection, host, target, compareTo, revision, ct).ConfigureAwait(false);
            }

            return Changes(revision, entries);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>GitLab has no diff of one file, so the reader reads the listing again and takes the diff of the file.</remarks>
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
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The merge request has new commits. Load its changes again.");
        }

        return changes.Diffs.FirstOrDefault(diff => string.Equals(diff.Path, file.Path, StringComparison.Ordinal))
               ?? PullRequestViewDiffs.Unavailable(file, "GitLab no longer lists this file in the changes of the merge request.");
    }

    private static PullRequestViewChanges Changes(PullRequestViewRevision revision, IReadOnlyList<ChangeResponse> entries)
    {
        var diffs = entries.Select(ToDiff).ToList();
        return new PullRequestViewChanges(
            revision,
            entries.Zip(diffs)
                .Select(pair => new PullRequestViewChangedFile(
                    pair.Second.Path,
                    pair.Second.OriginalPath,
                    pair.Second.ChangeType,
                    pair.Second.Additions,
                    pair.Second.Deletions,
                    pair.First is { TooLarge: true } or { Collapsed: true } ? null : PullRequestViewDiffVersions.FromPatch(null, pair.First.Diff)))
                .ToList(),
            diffs);
    }

    // The line counts of a file come from its diff, and a diff that GitLab left out has none.
    private static PullRequestViewFileDiff ToDiff(ChangeResponse entry)
    {
        var path = entry.NewPath ?? entry.OldPath ?? string.Empty;
        var changeType = entry switch
        {
            { NewFile: true } => ChangeType.Add,
            { DeletedFile: true } => ChangeType.Delete,
            { RenamedFile: true } => ChangeType.Rename,
            _ => ChangeType.Edit,
        };
        var file = new PullRequestViewChangedFile(path, changeType == ChangeType.Rename ? entry.OldPath : null, changeType);
        return entry switch
        {
            { TooLarge: true } => PullRequestViewDiffs.Unavailable(file, TooLarge),
            { Collapsed: true } => PullRequestViewDiffs.Unavailable(file, Collapsed),
            _ => PullRequestViewDiffs.FromPatch(file, entry.Diff, MissingDiff),
        };
    }

    private async Task<ChangeListingResponse> ReadChangeListingAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        var number = target.Number.ToString(CultureInfo.InvariantCulture);
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{ProjectPath(target)}/merge_requests/{number}/changes"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the changes of the merge request");
        var listing = await response.Content.ReadFromJsonAsync<ChangeListingResponse>(ct).ConfigureAwait(false)
                      ?? throw new PullRequestViewReadException(
                          PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the changes of the merge request.");
        if (AnswersForAnotherProject(target.RepositoryId, listing.ProjectId))
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.NotFound,
                "GitLab answered for another project than the requested one. The project may have been renamed or moved.");
        }

        if (listing.Overflow)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed,
                $"GitLab returned only part of the changes of merge request !{number}, because they exceed the diff limits of the host.");
        }

        return listing;
    }

    // The comparison names both commits, so a push during the read does not change it. GitLab compares from the merge base
    // of the two commits unless straight is set, and after a rebase or a force push the merge base is older than the
    // reviewed head, so the reader asks for the direct comparison of the two commits.
    private async Task<IReadOnlyList<ChangeResponse>> ReadComparisonAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        string compareTo,
        PullRequestViewRevision revision,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision.HeadSha))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab returned the merge request without a head commit.");
        }

        return await this.ReadComparedDiffsAsync(connection, host, target, compareTo, revision.HeadSha, ct).ConfigureAwait(false);
    }

    // The direct comparison of two commits, with a diff per file.
    private async Task<IReadOnlyList<ChangeResponse>> ReadComparedDiffsAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        string from,
        string to,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(
                host,
                $"{ProjectPath(target)}/repository/compare",
                $"from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}&straight=true"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the comparison of two commits");
        var comparison = await response.Content.ReadFromJsonAsync<CompareResponse>(ct).ConfigureAwait(false)
                         ?? throw new PullRequestViewReadException(
                             PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the comparison of two commits.");
        if (comparison.CompareTimeout)
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab did not finish the comparison of the two commits in time.");
        }

        return comparison.Diffs ?? [];
    }

    private sealed record ChangeListingResponse(
        [property: JsonPropertyName("project_id")]
        long? ProjectId,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("diff_refs")]
        DiffRefsResponse? DiffRefs,
        [property: JsonPropertyName("changes")]
        IReadOnlyList<ChangeResponse>? Changes,
        [property: JsonPropertyName("overflow")]
        bool Overflow);

    private sealed record CompareResponse(
        [property: JsonPropertyName("diffs")] IReadOnlyList<ChangeResponse>? Diffs,
        [property: JsonPropertyName("compare_timeout")]
        bool CompareTimeout);

    private sealed record ChangeResponse(
        [property: JsonPropertyName("old_path")]
        string? OldPath,
        [property: JsonPropertyName("new_path")]
        string? NewPath,
        [property: JsonPropertyName("diff")] string? Diff,
        [property: JsonPropertyName("new_file")]
        bool NewFile,
        [property: JsonPropertyName("deleted_file")]
        bool DeletedFile,
        [property: JsonPropertyName("renamed_file")]
        bool RenamedFile,
        [property: JsonPropertyName("too_large")]
        bool? TooLarge,
        [property: JsonPropertyName("collapsed")]
        bool? Collapsed);
}
