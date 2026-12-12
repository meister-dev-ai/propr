// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>
///     Lists the merge requests of a GitLab project in every state for the pull request index, and reads the pipeline
///     state and the reviewer votes of one merge request.
/// </summary>
internal sealed class GitLabPullRequestIndexProvider(
    GitLabConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IPullRequestIndexProvider
{
    private const int PageSize = 100;

    public ScmProvider Provider => ScmProvider.GitLab;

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

        var page = ReviewDiscoveryPaging.PageNumber(query.Continuation);
        var authentication = await connectionVerifier.VerifyAsync(clientId, repository.Host, context, ct).ConfigureAwait(false);

        // GitLab filters by updated_after on the server, so the last page ends at the watermark and the paging headers
        // stop the listing there. The open listing reads every open merge request and has no watermark.
        var filter = query.OpenOnly
            ? "state=opened"
            : "state=all&updated_after=" + Uri.EscapeDataString(
                query.UpdatedSince.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(
                repository.Host,
                $"{ProjectPath(repository)}/merge_requests",
                $"{filter}&order_by=updated_at&sort=desc&per_page={PageSize}&page={page}"),
            authentication.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response);

        var payload = await ReviewDiscoveryPaging.ReadAsync<GitLabIndexMergeRequestResponse>(response, ct).ConfigureAwait(false);
        var next = ReviewDiscoveryPaging.Next(
            response,
            request.RequestUri!,
            page,
            payload.Count,
            numberedHeader: true,
            total: ReviewDiscoveryPaging.Total(response, "X-Total"),
            continuation: query.Continuation);
        if (payload.Any(item => item.Id <= 0 || item.Iid <= 0))
        {
            throw new InvalidOperationException("The provider returned an invalid discovery identity.");
        }

        var items = payload.Select(ToItem).ToList().AsReadOnly();
        var passedWatermark = !query.OpenOnly && items.Count > 0 && items.Min(item => item.UpdatedAt) < query.UpdatedSince;
        return new(items, passedWatermark ? null : next);
    }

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

        var authentication = await connectionVerifier.VerifyAsync(clientId, repository.Host, context, ct).ConfigureAwait(false);
        var client = httpClientFactory.CreateClient("GitLabProvider");
        var mergeRequestPath = $"{ProjectPath(repository)}/merge_requests/{pullRequest.Number.ToString(CultureInfo.InvariantCulture)}";

        async Task<T?> ReadAsync<T>(string path, bool missingIsEmpty)
            where T : class
        {
            using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                GitLabConnectionVerifier.BuildApiUri(repository.Host, path),
                authentication.Connection.Secret);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (missingIsEmpty && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            EnsureSuccess(response);
            var root = await ReviewOverviewReadSession.ReadJsonAsync(response, ct).ConfigureAwait(false);
            return root?.Deserialize<T>() ?? throw new InvalidOperationException("The provider could not return pull request metadata.");
        }

        var mergeRequest = (await ReadAsync<GitLabIndexMergeRequestResponse>(mergeRequestPath, false).ConfigureAwait(false))!;

        // The reviewers endpoint carries the review state of each assigned reviewer; GitLab instances without it answer
        // 404, and the assigned reviewers of the merge request take its place without a state.
        var reviewerStates = await ReadAsync<IReadOnlyList<GitLabReviewerStateResponse>>($"{mergeRequestPath}/reviewers", true)
            .ConfigureAwait(false);

        // A member can approve without being an assigned reviewer, so the approvals are read in every case. Instances
        // that do not offer the approvals endpoint answer 404 and contribute no approvals.
        var approvals = await ReadAsync<GitLabApprovalsResponse>($"{mergeRequestPath}/approvals", true).ConfigureAwait(false);

        // The head pipeline belongs to the current head of the merge request. When a push moved the head after the
        // listing, the pipeline does not belong to the listed head, and the read reports no build for it. The next
        // refresh lists the new head and reads its pipeline.
        var headMoved = pullRequest.HeadSha is not null && !string.Equals(mergeRequest.Sha, pullRequest.HeadSha, StringComparison.Ordinal);
        return new(
            headMoved ? PullRequestBuildStatus.None : MapPipelineStatus(mergeRequest.HeadPipeline?.Status),
            BuildReviewers(reviewerStates, mergeRequest.Reviewers, approvals));
    }

    /// <summary>Maps the state of a merge request, with the draft flag of an open merge request, to the index state.</summary>
    internal static CodeReviewState MapState(GitLabIndexMergeRequestResponse payload) =>
        payload.State?.Trim().ToLowerInvariant() switch
        {
            // GitLab reports locked while it merges a merge request. The merge request is still open: the merge
            // changes its update time, so the next refresh reads it as merged, or as opened again when the merge fails.
            // Older GitLab versions report work_in_progress, which later versions replaced with draft.
            "opened" or "locked" when payload.Draft || payload.WorkInProgress => CodeReviewState.Draft,
            "locked" => CodeReviewState.Open,
            _ => GitLabCodeReviewQueryService.MapState(payload.State),
        };

    /// <summary>Maps the status of the head pipeline of a merge request to the combined build status.</summary>
    /// <remarks>
    ///     A pipeline that waits for a manual job or a schedule counts as pending, because it has not finished. A
    ///     skipped pipeline ran no job and counts as no build.
    /// </remarks>
    internal static PullRequestBuildStatus MapPipelineStatus(string? status) =>
        status?.Trim().ToLowerInvariant() switch
        {
            "success" => PullRequestBuildStatus.Succeeded,
            "failed" or "canceled" or "canceling" => PullRequestBuildStatus.Failed,
            "created" or "waiting_for_resource" or "preparing" or "waiting_for_callback" or "pending" or "running"
                or "scheduled" or "manual" => PullRequestBuildStatus.Pending,
            _ => PullRequestBuildStatus.None,
        };

    private static IReadOnlyList<PullRequestIndexReviewer> BuildReviewers(
        IReadOnlyList<GitLabReviewerStateResponse>? reviewerStates,
        IReadOnlyList<GitLabCodeReviewQueryService.GitLabReviewerResponse>? assignedReviewers,
        GitLabApprovalsResponse? approvals)
    {
        var approvers = (approvals?.ApprovedBy ?? [])
            .Select(entry => Person(entry.User))
            .OfType<PullRequestIndexPerson>()
            .ToList();
        var approved = approvers.Select(person => person.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = reviewerStates is not null
            ? reviewerStates.Select(entry => (User: entry.User, State: entry.State))
            : (assignedReviewers ?? []).Select(user => (User: (GitLabCodeReviewQueryService.GitLabReviewerResponse?)user, State: (string?)null));

        var reviewers = new List<PullRequestIndexReviewer>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (user, state) in candidates)
        {
            if (Person(user) is { } person && listed.Add(person.Login))
            {
                reviewers.Add(new(person, Vote(state, approved.Contains(person.Login)), false));
            }
        }

        foreach (var approver in approvers.Where(person => listed.Add(person.Login)))
        {
            reviewers.Add(new(approver, PullRequestVote.Approved, false));
        }

        return reviewers.AsReadOnly();
    }

    /// <remarks>
    ///     GitLab sets the reviewer state on every review, so the state records the latest review of the reviewer: a
    ///     request for changes outranks an approval that the approvals list still carries, and a later comment-only
    ///     review leaves an approval in the approvals list.
    /// </remarks>
    private static PullRequestVote Vote(string? state, bool approved) =>
        state?.Trim().ToLowerInvariant() switch
        {
            "requested_changes" => PullRequestVote.ChangesRequested,
            "approved" => PullRequestVote.Approved,
            _ => approved ? PullRequestVote.Approved : PullRequestVote.None,
        };

    private static PullRequestIndexItem ToItem(GitLabIndexMergeRequestResponse payload)
    {
        var state = MapState(payload);
        return new(
            payload.Iid,
            payload.Id.ToString(CultureInfo.InvariantCulture),
            payload.Title ?? $"Merge Request !{payload.Iid}",
            state,
            Person(payload.Author),
            Required(payload.CreatedAt),
            Required(payload.UpdatedAt),
            state switch
            {
                CodeReviewState.Merged => (payload.MergedAt ?? payload.ClosedAt)?.ToUniversalTime(),
                CodeReviewState.Closed => payload.ClosedAt?.ToUniversalTime(),
                _ => null,
            },
            payload.SourceBranch,
            payload.TargetBranch,
            payload.Sha,
            null,
            payload.WebUrl,
            null);
    }

    private static PullRequestIndexPerson? Person(GitLabCodeReviewQueryService.GitLabReviewerResponse? user)
    {
        if (string.IsNullOrWhiteSpace(user?.Username))
        {
            return null;
        }

        var login = user.Username.Trim();
        return new(login, ReviewOverviewPresentation.AuthorName(user.Name, login) ?? login);
    }

    private static DateTimeOffset Required(DateTimeOffset? value) =>
        value?.ToUniversalTime() ?? throw new InvalidOperationException("The provider returned a pull request without its change times.");

    private static string ProjectPath(RepositoryRef repository) =>
        $"/projects/{Uri.EscapeDataString(repository.ExternalRepositoryId)}";

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        GitLabReadFailures.ThrowIfDeniedOrThrottled(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitLab pull request index request failed with status {(int)response.StatusCode}.");
        }
    }

    /// <summary>A merge request as the list and the single merge request endpoint return it.</summary>
    internal sealed record GitLabIndexMergeRequestResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("iid")] int Iid,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("work_in_progress")]
        bool WorkInProgress,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt,
        [property: JsonPropertyName("merged_at")]
        DateTimeOffset? MergedAt,
        [property: JsonPropertyName("closed_at")]
        DateTimeOffset? ClosedAt,
        [property: JsonPropertyName("author")] GitLabCodeReviewQueryService.GitLabReviewerResponse? Author,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("source_branch")]
        string? SourceBranch,
        [property: JsonPropertyName("target_branch")]
        string? TargetBranch,
        [property: JsonPropertyName("web_url")]
        string? WebUrl,
        [property: JsonPropertyName("reviewers")]
        IReadOnlyList<GitLabCodeReviewQueryService.GitLabReviewerResponse>? Reviewers = null,
        [property: JsonPropertyName("head_pipeline")]
        GitLabPipelineResponse? HeadPipeline = null);

    /// <summary>The head pipeline of a merge request.</summary>
    internal sealed record GitLabPipelineResponse([property: JsonPropertyName("status")] string? Status);

    /// <summary>An assigned reviewer of a merge request with the state of the reviewer's latest review.</summary>
    internal sealed record GitLabReviewerStateResponse(
        [property: JsonPropertyName("user")] GitLabCodeReviewQueryService.GitLabReviewerResponse? User,
        [property: JsonPropertyName("state")] string? State);

    /// <summary>The approvals of a merge request.</summary>
    internal sealed record GitLabApprovalsResponse(
        [property: JsonPropertyName("approved_by")]
        IReadOnlyList<GitLabApprovalResponse>? ApprovedBy);

    /// <summary>One approval of a merge request.</summary>
    internal sealed record GitLabApprovalResponse([property: JsonPropertyName("user")] GitLabCodeReviewQueryService.GitLabReviewerResponse? User);
}
