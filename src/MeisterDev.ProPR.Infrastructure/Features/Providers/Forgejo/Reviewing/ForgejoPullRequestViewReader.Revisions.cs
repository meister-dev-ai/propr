// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

// Forgejo lists the commits of a pull request newest first. Without the parameters files and verification, Forgejo adds
// the changed files and the signature check of every commit, which the revision list does not use.
internal sealed partial class ForgejoPullRequestViewReader
{
    /// <inheritdoc />
    public async Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct)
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
            return new PullRequestViewRevisions(
                commits
                    .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha))
                    .Select(commit => new PullRequestViewRevisionEntry(
                        commit.Sha!,
                        null,
                        PullRequestViewRevisionPager.Title(commit.Commit?.Message),
                        commit.Commit?.Author?.Name,
                        commit.Commit?.Committer?.Date ?? commit.Commit?.Author?.Date ?? commit.Created))
                    .ToList(),
                truncated);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    private sealed record RevisionCommitResponse(
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("created")]
        DateTimeOffset? Created,
        [property: JsonPropertyName("commit")] RevisionCommitDetailResponse? Commit,
        [property: JsonPropertyName("parents")]
        IReadOnlyList<RevisionCommitParentResponse>? Parents = null);

    private sealed record RevisionCommitParentResponse([property: JsonPropertyName("sha")] string? Sha);

    private sealed record RevisionCommitDetailResponse(
        [property: JsonPropertyName("message")]
        string? Message,
        [property: JsonPropertyName("author")] RevisionCommitPersonResponse? Author,
        [property: JsonPropertyName("committer")]
        RevisionCommitPersonResponse? Committer);

    private sealed record RevisionCommitPersonResponse(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("date")] DateTimeOffset? Date);
}
