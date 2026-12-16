// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <summary>Lists the pull requests of a GitHub repository in every state and reads their reviews and checks.</summary>
/// <remarks>
///     <para>
///         The REST list of pull requests carries neither votes nor build results. <see cref="GetDetailsAsync" /> therefore
///         reads the reviews, the requested reviewers, the combined commit status and the check runs of the head commit
///         of one pull request.
///     </para>
///     <para>
///         Responses are deserialized as a stream into the few fields the index uses, not through the bounded reader of
///         <see cref="ReviewDiscoveryPaging" />. GitHub embeds the head and base repositories and the description in every
///         list item, and every check run carries its full output text. A page of 100 pull requests of a busy repository
///         measures 2 to 2.5 MB, more than that reader accepts.
///     </para>
/// </remarks>
internal sealed class GitHubPullRequestIndexProvider(
    GitHubConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IPullRequestIndexProvider
{
    private const int PageSize = ProviderRestPager.PageSize;

    // One refresh reads the list and the details of many pull requests of the same repository through one scoped
    // instance. The verification reads the connection and, for a token, the account from GitHub, so it runs once per
    // connection and scope in that instance.
    private readonly Dictionary<(Guid ClientId, ProviderHostRef Host, ReviewDiscoveryContext Context), GitHubConnectionVerifier.GitHubConnectionContext>
        _verified = [];

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitHub;

    /// <inheritdoc />
    public async Task<PullRequestIndexPage> ListPullRequestsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(query);

        // The continuation is the bare page number. The discovery continuation also counts the items seen so far and
        // refuses more than 10,000, which the first full index of a large repository exceeds.
        var page = ReviewDiscoveryPaging.PageNumber(query.Continuation);
        var authentication = await this.VerifyAsync(clientId, repository.Host, context, ct).ConfigureAwait(false);
        using var request = await authentication.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(
                    repository.Host,
                    $"/repos/{BuildRepositoryPath(repository)}/pulls",
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"state={(query.OpenOnly ? "open" : "all")}&sort=updated&direction=desc&per_page={PageSize}&page={page}")),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        EnsureSuccess(response, "pull request listing");

        var payload = await ReadAsync<IReadOnlyList<GitHubPullRequestResponse>>(response, ct).ConfigureAwait(false);
        if (payload.Count > PageSize)
        {
            throw new InvalidOperationException("GitHub returned more pull requests than the page size allows.");
        }

        var items = payload.Select(ToItem).ToList().AsReadOnly();

        // The Link header decides whether another page follows, also after a short page. Without the header a full
        // page means that another page may follow. The list is sorted by update time, so a page whose oldest pull
        // request is older than the watermark ends the read.
        var hasMore = GitHubPaginationHeaders.ReadGitHubHasMore(response) ?? items.Count == PageSize;
        var continuation = hasMore && items.Count > 0 &&
                           (query.OpenOnly || items.Min(item => item.UpdatedAt) >= query.UpdatedSince)
            ? (page + 1).ToString(CultureInfo.InvariantCulture)
            : null;
        return new PullRequestIndexPage(items, continuation);
    }

    /// <inheritdoc />
    public async Task<PullRequestIndexDetails> GetDetailsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexItem pullRequest,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pullRequest);

        var authentication = await this.VerifyAsync(clientId, repository.Host, context, ct).ConfigureAwait(false);
        var repositoryPath = $"/repos/{BuildRepositoryPath(repository)}";
        var number = pullRequest.Number.ToString(CultureInfo.InvariantCulture);

        var reviews = await ProviderRestPager.LoadAllAsync(
                (page, pageSize, pageCt) => this.GetReviewPageAsync(
                    authentication,
                    repository.Host,
                    $"{repositoryPath}/pulls/{number}/reviews",
                    page,
                    pageSize,
                    pageCt),
                review => review.Id.ToString(CultureInfo.InvariantCulture),
                $"GitHub's review listing for pull request {number}",
                ct)
            .ConfigureAwait(false);
        var requested = await this.GetRequestedReviewersAsync(
                authentication,
                repository.Host,
                $"{repositoryPath}/pulls/{number}/requested_reviewers",
                ct)
            .ConfigureAwait(false);

        var buildStatus = PullRequestBuildStatus.None;
        if (!string.IsNullOrWhiteSpace(pullRequest.HeadSha))
        {
            var commitPath = $"{repositoryPath}/commits/{Uri.EscapeDataString(pullRequest.HeadSha)}";
            var commitStatus = await this.GetCommitStatusAsync(authentication, repository.Host, $"{commitPath}/status", ct)
                .ConfigureAwait(false);
            var checkRuns = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.GetCheckRunPageAsync(
                        authentication,
                        repository.Host,
                        $"{commitPath}/check-runs",
                        page,
                        pageSize,
                        pageCt),
                    run => run.Id.ToString(CultureInfo.InvariantCulture),
                    $"GitHub's check run listing for pull request {number}",
                    ct)
                .ConfigureAwait(false);
            buildStatus = Combine(checkRuns.Select(MapCheckRun).Append(commitStatus));
        }

        return new PullRequestIndexDetails(buildStatus, BuildReviewers(repository, pullRequest, requested, reviews));
    }

    private async Task<GitHubConnectionVerifier.GitHubConnectionContext> VerifyAsync(
        Guid clientId,
        ProviderHostRef host,
        ReviewDiscoveryContext context,
        CancellationToken ct)
    {
        if (!this._verified.TryGetValue((clientId, host, context), out var authentication))
        {
            authentication = await connectionVerifier.VerifyAsync(clientId, host, context, ct).ConfigureAwait(false);
            this._verified[(clientId, host, context)] = authentication;
        }

        return authentication;
    }

    private async Task<ProviderRestPager.RestPage<GitHubReviewResponse>> GetReviewPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext authentication,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        using var request = await authentication.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, path, BuildPageQuery(page, pageSize)),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        EnsureSuccess(response, "review listing");
        var reviews = await ReadAsync<IReadOnlyList<GitHubReviewResponse>>(response, ct).ConfigureAwait(false);
        return new ProviderRestPager.RestPage<GitHubReviewResponse>(reviews, GitHubPaginationHeaders.ReadGitHubHasMore(response));
    }

    private async Task<GitHubRequestedReviewersResponse> GetRequestedReviewersAsync(
        GitHubConnectionVerifier.GitHubConnectionContext authentication,
        ProviderHostRef host,
        string path,
        CancellationToken ct)
    {
        using var request = await authentication.CreateAuthenticatedRequestAsync(GitHubConnectionVerifier.BuildApiUri(host, path), ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        EnsureSuccess(response, "requested reviewer lookup");
        return await ReadAsync<GitHubRequestedReviewersResponse>(response, ct).ConfigureAwait(false);
    }

    private async Task<PullRequestBuildStatus> GetCommitStatusAsync(
        GitHubConnectionVerifier.GitHubConnectionContext authentication,
        ProviderHostRef host,
        string path,
        CancellationToken ct)
    {
        using var request = await authentication.CreateAuthenticatedRequestAsync(GitHubConnectionVerifier.BuildApiUri(host, path), ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        if (IsWithheldBuildSource(response))
        {
            return PullRequestBuildStatus.None;
        }

        EnsureSuccess(response, "commit status lookup");
        var status = await ReadAsync<GitHubCombinedStatusResponse>(response, ct).ConfigureAwait(false);

        // GitHub reports the combined state as pending when no status exists, so the count decides between none and pending.
        if (status.TotalCount == 0)
        {
            return PullRequestBuildStatus.None;
        }

        return status.State switch
        {
            "failure" or "error" => PullRequestBuildStatus.Failed,
            "pending" => PullRequestBuildStatus.Pending,
            "success" => PullRequestBuildStatus.Succeeded,
            _ => PullRequestBuildStatus.None,
        };
    }

    private async Task<ProviderRestPager.RestPage<GitHubCheckRunResponse>> GetCheckRunPageAsync(
        GitHubConnectionVerifier.GitHubConnectionContext authentication,
        ProviderHostRef host,
        string path,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        // Without a filter GitHub returns the latest run of every check, so a successful re-run replaces a failed run.
        using var request = await authentication.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, path, BuildPageQuery(page, pageSize)),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await this.SendAsync(request, ct).ConfigureAwait(false);
        if (IsWithheldBuildSource(response))
        {
            return new ProviderRestPager.RestPage<GitHubCheckRunResponse>([], false);
        }

        EnsureSuccess(response, "check run listing");
        var payload = await ReadAsync<GitHubCheckRunsResponse>(response, ct).ConfigureAwait(false);
        return new ProviderRestPager.RestPage<GitHubCheckRunResponse>(
            payload.CheckRuns ?? [],
            GitHubPaginationHeaders.ReadGitHubHasMore(response),
            payload.TotalCount);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        return await httpClientFactory.CreateClient("GitHubProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Reports whether GitHub withholds the commit statuses or the check runs of a readable pull request.</summary>
    /// <remarks>
    ///     A GitHub App reads commit statuses only with the Commit statuses permission and check runs only with the Checks
    ///     permission, and a fine-grained token needs the same permissions. Without them GitHub answers 403 or 404. These
    ///     reads run after the review listing of the same repository succeeded, so such an answer means a missing
    ///     permission and not a lost repository, and the build status is combined from the source that remains.
    /// </remarks>
    private static bool IsWithheldBuildSource(HttpResponseMessage response)
    {
        if (GitHubReadFailures.IsThrottled(response))
        {
            throw new ProviderThrottledException();
        }

        return response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        GitHubReadFailures.ThrowIfDeniedOrThrottled(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub {operation} failed with status {(int)response.StatusCode}.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("GitHub returned an empty response.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("GitHub returned a response that could not be read.", exception);
        }
    }

    private static string BuildPageQuery(int page, int pageSize) =>
        string.Create(CultureInfo.InvariantCulture, $"per_page={pageSize}&page={page}");

    private static string BuildRepositoryPath(RepositoryRef repository)
    {
        var repositoryName = repository.ProjectPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(repositoryName))
        {
            repositoryName = repository.ExternalRepositoryId;
        }

        return $"{Uri.EscapeDataString(repository.OwnerOrNamespace)}/{Uri.EscapeDataString(repositoryName)}";
    }

    private static PullRequestIndexItem ToItem(GitHubPullRequestResponse payload)
    {
        if (payload.Id <= 0 || payload.Number <= 0 || payload.CreatedAt is not { } createdAt || payload.UpdatedAt is not { } updatedAt)
        {
            throw new InvalidOperationException("GitHub returned a pull request without an identity or timestamps.");
        }

        var state = MapState(payload);
        return new PullRequestIndexItem(
            payload.Number,
            payload.Id.ToString(CultureInfo.InvariantCulture),
            payload.Title ?? $"Pull Request #{payload.Number}",
            state,
            ToPerson(payload.User?.Login),
            createdAt,
            updatedAt,
            state switch
            {
                CodeReviewState.Merged => payload.MergedAt,
                CodeReviewState.Closed => payload.ClosedAt,
                _ => null,
            },
            payload.Head?.Ref,
            payload.Base?.Ref,
            payload.Head?.Sha,
            null,
            payload.HtmlUrl,
            null);
    }

    private static CodeReviewState MapState(GitHubPullRequestResponse payload)
    {
        if (payload.MergedAt is not null)
        {
            return CodeReviewState.Merged;
        }

        if (!string.Equals(payload.State, "open", StringComparison.OrdinalIgnoreCase))
        {
            return CodeReviewState.Closed;
        }

        return payload.Draft ? CodeReviewState.Draft : CodeReviewState.Open;
    }

    // The pull request and review payloads carry the login and no display name, so the login is the display name too.
    private static PullRequestIndexPerson? ToPerson(string? login) =>
        string.IsNullOrWhiteSpace(login) ? null : new PullRequestIndexPerson(login.Trim(), login.Trim());

    private static IReadOnlyList<PullRequestIndexReviewer> BuildReviewers(
        RepositoryRef repository,
        PullRequestIndexItem pullRequest,
        GitHubRequestedReviewersResponse requested,
        IReadOnlyList<GitHubReviewResponse> reviews)
    {
        var reviewers = new List<PullRequestIndexReviewer>();
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int Position(PullRequestIndexPerson person)
        {
            if (!positions.TryGetValue(person.Login, out var position))
            {
                position = reviewers.Count;
                positions.Add(person.Login, position);
                reviewers.Add(new PullRequestIndexReviewer(person, PullRequestVote.None, false));
            }

            return position;
        }

        // GitHub removes a reviewer from the requested reviewers when the reviewer submits a review, so the requested
        // reviewers are the ones still waiting, and the reviews below add everybody who already answered.
        foreach (var user in requested.Users ?? [])
        {
            if (ToPerson(user.Login) is { } person)
            {
                Position(person);
            }
        }

        foreach (var team in requested.Teams ?? [])
        {
            if (!string.IsNullOrWhiteSpace(team.Slug))
            {
                // A team can only be requested on a repository of its own organization; the login follows the
                // organization/team notation of GitHub mentions and code owners.
                var login = $"{repository.OwnerOrNamespace}/{team.Slug.Trim()}";
                Position(new PullRequestIndexPerson(login, string.IsNullOrWhiteSpace(team.Name) ? login : team.Name.Trim()));
            }
        }

        // GitHub lists the reviews in chronological order. A plain comment leaves an earlier approval or change request
        // in place, and a dismissal withdraws it. A pending review has no submission time and is visible only to its
        // own author, so it is skipped. GitHub records the author's replies in review threads as comment reviews, so
        // the reviews of the author are skipped as well.
        foreach (var review in reviews)
        {
            if (review.SubmittedAt is null || ToPerson(review.User?.Login) is not { } person ||
                string.Equals(person.Login, pullRequest.Author?.Login, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var position = Position(person);
            PullRequestVote? vote = review.State switch
            {
                "APPROVED" => PullRequestVote.Approved,
                "CHANGES_REQUESTED" => PullRequestVote.ChangesRequested,
                "DISMISSED" => PullRequestVote.None,
                _ => null,
            };
            if (vote is { } value)
            {
                reviewers[position] = reviewers[position] with { Vote = value };
            }
        }

        return reviewers.AsReadOnly();
    }

    private static PullRequestBuildStatus MapCheckRun(GitHubCheckRunResponse run)
    {
        // Every status before completed (queued, in progress, waiting, requested, pending) means the check still runs.
        if (!string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return PullRequestBuildStatus.Pending;
        }

        return run.Conclusion switch
        {
            "success" => PullRequestBuildStatus.Succeeded,
            "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure" => PullRequestBuildStatus.Failed,

            // Neutral, skipped and stale checks, and a completed check without a conclusion, count as neither.
            _ => PullRequestBuildStatus.None,
        };
    }

    private static PullRequestBuildStatus Combine(IEnumerable<PullRequestBuildStatus> states)
    {
        var all = states.ToHashSet();
        if (all.Contains(PullRequestBuildStatus.Failed))
        {
            return PullRequestBuildStatus.Failed;
        }

        if (all.Contains(PullRequestBuildStatus.Pending))
        {
            return PullRequestBuildStatus.Pending;
        }

        return all.Contains(PullRequestBuildStatus.Succeeded) ? PullRequestBuildStatus.Succeeded : PullRequestBuildStatus.None;
    }

    private sealed record GitHubPullRequestResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("html_url")]
        string? HtmlUrl,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt,
        [property: JsonPropertyName("closed_at")]
        DateTimeOffset? ClosedAt,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("user")] GitHubUserResponse? User,
        [property: JsonPropertyName("head")] GitHubRefResponse? Head,
        [property: JsonPropertyName("base")] GitHubRefResponse? Base);

    private sealed record GitHubRefResponse(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha);

    private sealed record GitHubUserResponse([property: JsonPropertyName("login")] string? Login);

    private sealed record GitHubTeamResponse(
        [property: JsonPropertyName("slug")] string? Slug,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record GitHubRequestedReviewersResponse(
        [property: JsonPropertyName("users")] IReadOnlyList<GitHubUserResponse>? Users,
        [property: JsonPropertyName("teams")] IReadOnlyList<GitHubTeamResponse>? Teams);

    private sealed record GitHubReviewResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] GitHubUserResponse? User,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("submitted_at")]
        DateTimeOffset? SubmittedAt);

    private sealed record GitHubCombinedStatusResponse(
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("total_count")]
        int TotalCount);

    private sealed record GitHubCheckRunsResponse(
        [property: JsonPropertyName("total_count")]
        int? TotalCount,
        [property: JsonPropertyName("check_runs")]
        IReadOnlyList<GitHubCheckRunResponse>? CheckRuns);

    private sealed record GitHubCheckRunResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("conclusion")]
        string? Conclusion);
}
