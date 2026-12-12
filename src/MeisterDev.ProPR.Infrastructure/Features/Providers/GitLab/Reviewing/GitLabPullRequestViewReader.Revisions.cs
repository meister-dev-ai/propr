// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

// GitLab lists the commits of a merge request newest first.
internal sealed partial class GitLabPullRequestViewReader
{
    /// <inheritdoc />
    public async Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var (commits, truncated) = await PullRequestViewRevisionPager.ReadAsync(
                    (page, pageSize, pageCt) => this.ReadCommitPageAsync(connection, host, target, page, pageSize, pageCt),
                    ct)
                .ConfigureAwait(false);
            return new PullRequestViewRevisions(
                commits
                    .Where(commit => !string.IsNullOrWhiteSpace(commit.Id))
                    .Select(commit => new PullRequestViewRevisionEntry(
                        commit.Id!,
                        null,
                        string.IsNullOrWhiteSpace(commit.Title) ? PullRequestViewRevisionPager.Title(commit.Message) : commit.Title.Trim(),
                        commit.AuthorName,
                        commit.CommittedDate ?? commit.CreatedAt))
                    .ToList(),
                truncated);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    private async Task<ProviderRestPager.RestPage<CommitResponse>> ReadCommitPageAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(
                host,
                $"{ProjectPath(target)}/merge_requests/{target.Number.ToString(CultureInfo.InvariantCulture)}/commits",
                $"per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the commits of the merge request");
        var commits = await response.Content.ReadFromJsonAsync<IReadOnlyList<CommitResponse>>(ct).ConfigureAwait(false)
                      ?? throw new PullRequestViewReadException(
                          PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the commits of the merge request.");
        return new ProviderRestPager.RestPage<CommitResponse>(commits, GitLabPaginationHeaders.ReadGitLabHasMore(response));
    }

    private sealed record CommitResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("message")]
        string? Message,
        [property: JsonPropertyName("author_name")]
        string? AuthorName,
        [property: JsonPropertyName("committed_date")]
        DateTimeOffset? CommittedDate,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("authored_date")]
        DateTimeOffset? AuthoredDate = null,
        [property: JsonPropertyName("parent_ids")]
        IReadOnlyList<string?>? ParentIds = null);
}
