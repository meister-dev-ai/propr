// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

// GitHub lists the commits of a pull request oldest first and at most 250 of them, so the reader reverses the list. A
// list that reaches 250 commits counts as truncated, because GitHub gives no sign of further commits; a pull request with
// exactly 250 commits is reported as truncated as well.
internal sealed partial class GitHubPullRequestViewReader
{
    private const int MaxListedCommits = 250;

    /// <inheritdoc />
    public async Task<PullRequestViewRevisions> ReadRevisionsAsync(PullRequestViewTarget target, CancellationToken ct)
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
            return new PullRequestViewRevisions(
                commits.Reverse()
                    .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha))
                    .Select(commit => new PullRequestViewRevisionEntry(
                        commit.Sha!,
                        null,
                        PullRequestViewRevisionPager.Title(commit.Commit?.Message),
                        commit.Commit?.Author?.Name,
                        commit.Commit?.Committer?.Date ?? commit.Commit?.Author?.Date))
                    .ToList(),
                truncated || commits.Count >= MaxListedCommits);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "GitHub could not read the commits of the pull request.");
        }
    }

    private sealed record CommitResponse(
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("commit")] CommitDetailResponse? Commit,
        [property: JsonPropertyName("parents")]
        IReadOnlyList<CommitParentResponse>? Parents = null);

    private sealed record CommitParentResponse([property: JsonPropertyName("sha")] string? Sha);

    private sealed record CommitDetailResponse(
        [property: JsonPropertyName("message")]
        string? Message,
        [property: JsonPropertyName("author")] CommitPersonResponse? Author,
        [property: JsonPropertyName("committer")]
        CommitPersonResponse? Committer);

    private sealed record CommitPersonResponse(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("date")] DateTimeOffset? Date);
}
