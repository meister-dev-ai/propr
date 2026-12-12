// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>
///     Lists the pull requests of a Forgejo repository in every state for the pull request index, and reads the
///     combined commit status of the head and the reviewer votes of one pull request.
/// </summary>
internal sealed class ForgejoPullRequestIndexProvider(
    ForgejoConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory) : IPullRequestIndexProvider
{
    // Forgejo caps a page at 50 items unless the instance raises MAX_RESPONSE_ITEMS.
    private const int PageSize = 50;

    public ScmProvider Provider => ScmProvider.Forgejo;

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
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                repository.Host,
                $"/repos/{ForgejoCodeReviewQueryService.BuildRepositoryPath(repository)}/pulls",
                $"state={(query.OpenOnly ? "open" : "all")}&sort=recentupdate&limit={PageSize}&page={page}"),
            authentication.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("ForgejoProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response);

        var payload = await ReviewDiscoveryPaging.ReadAsync<JsonElement>(response, ct).ConfigureAwait(false);
        var next = ReviewDiscoveryPaging.Next(
            response,
            request.RequestUri!,
            page,
            payload.Count,
            total: ReviewDiscoveryPaging.Total(response, "X-Total-Count"),
            continuation: query.Continuation,
            pageSize: PageSize);
        var items = payload.Select(ToItem).ToList().AsReadOnly();

        // Forgejo has no filter by update time, so the listing stops at the first page that reaches back past the
        // watermark. The open listing reads every open pull request and has no watermark.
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
        var client = httpClientFactory.CreateClient("ForgejoProvider");
        var repositoryPath = $"/repos/{ForgejoCodeReviewQueryService.BuildRepositoryPath(repository)}";

        async Task<JsonElement> ReadAsync(string path, CancellationToken readCt)
        {
            using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                ForgejoConnectionVerifier.BuildApiUri(repository.Host, path),
                authentication.Connection.Secret);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readCt).ConfigureAwait(false);
            EnsureSuccess(response);
            return await ReviewOverviewReadSession.ReadJsonAsync(response, readCt).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("The provider could not return pull request metadata.");
        }

        async Task<ProviderRestPager.RestPage<T>> ReadPageAsync<T>(
            string path, Func<JsonElement, JsonElement?> select, int page, int size, CancellationToken pageCt)
        {
            using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                ForgejoConnectionVerifier.BuildApiUri(repository.Host, path, $"limit={size}&page={page}"),
                authentication.Connection.Secret);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, pageCt).ConfigureAwait(false);
            EnsureSuccess(response);
            var root = await ReviewOverviewReadSession.ReadJsonAsync(response, pageCt).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("The provider could not return pull request metadata.");
            IReadOnlyList<T> items = select(root) switch
            {
                null or { ValueKind: JsonValueKind.Null } => [],
                { ValueKind: JsonValueKind.Array } array => array.Deserialize<IReadOnlyList<T>>() ?? [],
                _ => throw new InvalidOperationException("The provider could not return pull request metadata."),
            };
            return new(items, TotalCount: ForgejoPaginationHeaders.ReadForgejoTotalCount(response));
        }

        var pull = (await ReadAsync($"{repositoryPath}/pulls/{pullRequest.Number.ToString(CultureInfo.InvariantCulture)}", ct)
                       .ConfigureAwait(false))
                   .Deserialize<ForgejoCodeReviewQueryService.ForgejoPullRequestResponse>()
                   ?? throw new InvalidOperationException("The provider could not return pull request metadata.");
        var reviews = await ProviderRestPager.LoadAllAsync<ForgejoReviewResponse>(
                (page, size, pageCt) => ReadPageAsync<ForgejoReviewResponse>(
                    $"{repositoryPath}/pulls/{pullRequest.Number.ToString(CultureInfo.InvariantCulture)}/reviews",
                    root => root,
                    page,
                    size,
                    pageCt),
                review => review.Id.ToString(CultureInfo.InvariantCulture),
                "pull request reviews",
                ct,
                PageSize)
            .ConfigureAwait(false);

        // The index stores the build status for the listed head. A push between the listing and this read moves the head
        // of the fresh pull request, and the next refresh lists the new head and reads its status.
        var headSha = string.IsNullOrWhiteSpace(pullRequest.HeadSha) ? pull.Head?.Sha : pullRequest.HeadSha;
        IReadOnlyList<ForgejoCommitStatusResponse> statuses = [];
        if (!string.IsNullOrWhiteSpace(headSha))
        {
            statuses = await ProviderRestPager.LoadAllAsync<ForgejoCommitStatusResponse>(
                    (page, size, pageCt) => ReadPageAsync<ForgejoCommitStatusResponse>(
                        $"{repositoryPath}/commits/{Uri.EscapeDataString(headSha)}/status",
                        root => ReviewOverviewReadSession.Property(root, "statuses"),
                        page,
                        size,
                        pageCt),
                    status => status.Id.ToString(CultureInfo.InvariantCulture),
                    "commit statuses",
                    ct,
                    PageSize)
                .ConfigureAwait(false);
        }

        return new(
            AggregateStatus(statuses.Select(status => status.Status)),
            BuildReviewers(pull.RequestedReviewers, reviews));
    }

    /// <summary>Combines the latest commit status of every context into the build status of the head.</summary>
    /// <remarks>
    ///     A warning is a finished check that did not succeed, so it counts as a failure. A skipped check counts as
    ///     neither success nor failure.
    /// </remarks>
    internal static PullRequestBuildStatus AggregateStatus(IEnumerable<string?> states)
    {
        var pending = false;
        var succeeded = false;
        foreach (var state in states)
        {
            switch (state?.Trim().ToLowerInvariant())
            {
                case "failure" or "error" or "warning":
                    return PullRequestBuildStatus.Failed;
                case "pending":
                    pending = true;
                    break;
                case "success":
                    succeeded = true;
                    break;
            }
        }

        return pending ? PullRequestBuildStatus.Pending
            : succeeded ? PullRequestBuildStatus.Succeeded
            : PullRequestBuildStatus.None;
    }

    /// <summary>Lists the requested reviewers and the authors of submitted reviews with their latest decisive vote.</summary>
    /// <remarks>
    ///     A comment review lists its author without changing the author's vote. A dismissed review lists its author
    ///     and does not count as a vote. A stale review keeps its vote, because Forgejo marks a review stale when the
    ///     head moves after the review and withdraws it only by dismissal. Pending reviews are drafts that only their author sees, and
    ///     REQUEST_REVIEW entries record review requests, which the requested reviewers of the pull request already
    ///     list; neither is a review. Team review requests carry no user and are left out.
    /// </remarks>
    private static IReadOnlyList<PullRequestIndexReviewer> BuildReviewers(
        IReadOnlyList<ForgejoCodeReviewQueryService.ForgejoUserResponse>? requestedReviewers,
        IReadOnlyList<ForgejoReviewResponse> reviews)
    {
        var order = new List<string>();
        var reviewers = new Dictionary<string, (PullRequestIndexPerson Person, PullRequestVote Vote)>(StringComparer.OrdinalIgnoreCase);

        void List(PullRequestIndexPerson person)
        {
            if (reviewers.TryAdd(person.Login, (person, PullRequestVote.None)))
            {
                order.Add(person.Login);
            }
        }

        foreach (var person in (requestedReviewers ?? []).Select(Person).OfType<PullRequestIndexPerson>())
        {
            List(person);
        }

        var submitted = reviews
            .Where(review => review.State?.Trim().ToUpperInvariant() is not ("PENDING" or "REQUEST_REVIEW"))
            .OrderBy(review => review.SubmittedAt)
            .ThenBy(review => review.Id);
        foreach (var review in submitted)
        {
            if (Person(review.User) is not { } person)
            {
                continue;
            }

            List(person);
            if (review.Dismissed)
            {
                continue;
            }

            var vote = review.State?.Trim().ToUpperInvariant() switch
            {
                "APPROVED" => PullRequestVote.Approved,
                "REQUEST_CHANGES" => PullRequestVote.ChangesRequested,
                _ => (PullRequestVote?)null,
            };
            if (vote is { } decisive)
            {
                reviewers[person.Login] = (reviewers[person.Login].Person, decisive);
            }
        }

        return order.Select(login => new PullRequestIndexReviewer(reviewers[login].Person, reviewers[login].Vote, false))
            .ToList()
            .AsReadOnly();
    }

    private static PullRequestIndexItem ToItem(JsonElement element)
    {
        // The shared pull request record carries the fields that the state mapping and the revision read; the change
        // times are read from the same element into a second record.
        var payload = element.Deserialize<ForgejoCodeReviewQueryService.ForgejoPullRequestResponse>()
                      ?? throw new InvalidOperationException("The provider returned an invalid discovery page.");
        var times = element.Deserialize<ForgejoPullRequestTimesResponse>()
                    ?? throw new InvalidOperationException("The provider returned an invalid discovery page.");
        if (payload.Id <= 0 || payload.Number <= 0)
        {
            throw new InvalidOperationException("The provider returned an invalid discovery identity.");
        }

        var state = ForgejoCodeReviewQueryService.MapState(payload);
        return new(
            payload.Number,
            payload.Id.ToString(CultureInfo.InvariantCulture),
            payload.Title ?? $"Pull Request #{payload.Number}",
            state,
            Person(payload.User),
            Required(times.CreatedAt),
            Required(times.UpdatedAt),
            state switch
            {
                CodeReviewState.Merged => (payload.MergedAt ?? times.ClosedAt)?.ToUniversalTime(),
                CodeReviewState.Closed => times.ClosedAt?.ToUniversalTime(),
                _ => null,
            },
            payload.Head?.Name,
            payload.Base?.Ref,
            payload.Head?.Sha,
            null,
            payload.HtmlUrl,
            null);
    }

    private static PullRequestIndexPerson? Person(ForgejoCodeReviewQueryService.ForgejoUserResponse? user)
    {
        if (string.IsNullOrWhiteSpace(user?.Login))
        {
            return null;
        }

        var login = user.Login.Trim();
        return new(login, ReviewOverviewPresentation.AuthorName(user.FullName, login) ?? login);
    }

    private static DateTimeOffset Required(DateTimeOffset? value) =>
        value?.ToUniversalTime() ?? throw new InvalidOperationException("The provider returned a pull request without its change times.");

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        ForgejoReadFailures.ThrowIfDeniedOrThrottled(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo pull request index request failed with status {(int)response.StatusCode}.");
        }
    }

    /// <summary>The change times of a pull request.</summary>
    internal sealed record ForgejoPullRequestTimesResponse(
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt,
        [property: JsonPropertyName("closed_at")]
        DateTimeOffset? ClosedAt);

    /// <summary>One review of a pull request.</summary>
    internal sealed record ForgejoReviewResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("user")] ForgejoCodeReviewQueryService.ForgejoUserResponse? User,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("dismissed")]
        bool Dismissed,
        [property: JsonPropertyName("submitted_at")]
        DateTimeOffset? SubmittedAt);

    /// <summary>The latest commit status of one context.</summary>
    internal sealed record ForgejoCommitStatusResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("status")] string? Status);
}
