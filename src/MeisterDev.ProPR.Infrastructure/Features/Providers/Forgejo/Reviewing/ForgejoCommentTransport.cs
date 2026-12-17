// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>
///     The Forgejo requests that write comments on a pull request. The reply publisher of the review pipeline sends them
///     with the client connection and a body that carries the AI marker; the comment writer of the PR view sends them with
///     a user's personal token and the text of the user.
/// </summary>
internal static class ForgejoCommentTransport
{
    /// <summary>The name of the HTTP client of the Forgejo adapters.</summary>
    internal const string HttpClientName = "ForgejoProvider";

    /// <summary>Submits a review with a body and no comments, which Forgejo shows as one entry of the timeline.</summary>
    /// <remarks>
    ///     The event is COMMENT, because the body is no verdict on the change. The route needs the repository write access
    ///     that publishing a review needs, and no access to the issues of the repository.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostReviewBodyAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        int number,
        string body,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews"),
            token,
            HttpMethod.Post);
        request.Content = JsonContent.Create(new { body, @event = "COMMENT" });
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Submits a review without a body and with one comment on a line of a file.</summary>
    /// <remarks>
    ///     Forgejo takes the line number of the file, not a position in the diff: <c>new_position</c> for a line on the
    ///     new side and <c>old_position</c> for a line on the old side, with the other value 0, because Forgejo prefers
    ///     the old line when both are set. Without a commit, Forgejo places the comment at the head of the pull request.
    ///     The review has no entry of its own in the conversation, because it has no body.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="comment">The comment with its line.</param>
    /// <param name="commitId">The commit that the line refers to, or null for the head of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostLineReviewAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        int number,
        LineReviewComment comment,
        string? commitId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews"),
            token,
            HttpMethod.Post);
        request.Content = JsonContent.Create(new LineReview(string.Empty, commitId, "COMMENT", [comment]));
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the comments of a review, which Forgejo returns in one answer.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="reviewId">The review.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> ReadReviewCommentsAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        int number,
        long reviewId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews/{reviewId.ToString(CultureInfo.InvariantCulture)}/comments"),
            token);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Posts a comment on the timeline of the pull request, which Forgejo treats as an issue comment.</summary>
    /// <remarks>The route needs a token that may write the issues of the repository.</remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostIssueCommentAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        int number,
        string body,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments"),
            token,
            HttpMethod.Post);
        request.Content = JsonContent.Create(new { body });
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces the text of an issue comment or a review comment.</summary>
    /// <remarks>
    ///     Forgejo edits both kinds through the route of issue comments, which needs a token that may write the issues of
    ///     the repository. It answers 200 with the comment, and 204 without a change for a kind of comment that holds no
    ///     text.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="commentId">The comment.</param>
    /// <param name="body">The new text.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> EditCommentAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        long commentId,
        string body,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/issues/comments/{commentId.ToString(CultureInfo.InvariantCulture)}"),
            token,
            HttpMethod.Patch);
        request.Content = JsonContent.Create(new { body });
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes an issue comment.</summary>
    /// <remarks>
    ///     Forgejo answers 204 also for a review comment, which this route leaves in place, so a review comment is deleted
    ///     through <see cref="DeleteReviewCommentAsync" />.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="commentId">The issue comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> DeleteIssueCommentAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        long commentId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/issues/comments/{commentId.ToString(CultureInfo.InvariantCulture)}"),
            token,
            HttpMethod.Delete);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a review comment through the review that holds it.</summary>
    /// <remarks>The route needs the repository write access that publishing a review needs.</remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="reviewId">The review of the comment.</param>
    /// <param name="commentId">The review comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> DeleteReviewCommentAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryPath,
        int number,
        long reviewId,
        long commentId,
        CancellationToken ct)
    {
        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(
                host,
                $"/repos/{repositoryPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews/{reviewId.ToString(CultureInfo.InvariantCulture)}/comments/{commentId.ToString(CultureInfo.InvariantCulture)}"),
            token,
            HttpMethod.Delete);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Turns a stored repository identifier into the <c>owner/name</c> pair the API is addressed by, and looks the
    ///     repository up when the identifier is the numeric id of Forgejo.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the lookup.</param>
    /// <param name="repositoryId">The stored identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The lookup failed or returned no name.</exception>
    internal static async Task<string> ResolveRepositoryPathAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryId,
        CancellationToken ct) =>
        await FindRepositoryPathAsync(httpClientFactory, host, token, repositoryId, ct).ConfigureAwait(false) ??
        throw new InvalidOperationException($"Forgejo repository lookup for {repositoryId} failed with status {(int)HttpStatusCode.NotFound}.");

    /// <summary>Returns the path as <see cref="ResolveRepositoryPathAsync" /> does, or null when Forgejo has no repository with the id.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The Forgejo host.</param>
    /// <param name="token">The token that authorizes the lookup.</param>
    /// <param name="repositoryId">The stored identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The lookup failed or returned no name.</exception>
    internal static async Task<string?> FindRepositoryPathAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string repositoryId,
        CancellationToken ct)
    {
        if (ProviderRepositoryPath.LooksLikeOwnerAndName(repositoryId))
        {
            return repositoryId.Trim();
        }

        using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
            ForgejoConnectionVerifier.BuildApiUri(host, $"/repositories/{Uri.EscapeDataString(repositoryId)}"),
            token);
        using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Forgejo repository lookup for {repositoryId} failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<RepositoryResponse>(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload?.FullName))
        {
            throw new InvalidOperationException($"Forgejo repository lookup for {repositoryId} returned no repository name.");
        }

        return payload.FullName.Trim();
    }

    /// <summary>A comment on a line of a file in a new review.</summary>
    /// <param name="Body">The text.</param>
    /// <param name="Path">The path of the file at the head.</param>
    /// <param name="NewPosition">The line on the new side, or 0.</param>
    /// <param name="OldPosition">The line on the old side, or 0.</param>
    internal sealed record LineReviewComment(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("new_position")]
        int NewPosition,
        [property: JsonPropertyName("old_position")]
        int OldPosition);

    private sealed record LineReview(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("commit_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitId,
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("comments")]
        IReadOnlyList<LineReviewComment> Comments);

    private sealed record RepositoryResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);
}
