// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <summary>
///     The GitHub requests that write comments and thread resolutions on a pull request. The reply publisher and the
///     status writer of the review pipeline send them with the client connection and, for comments, a body that carries
///     the AI marker; the comment writer of the PR view sends them with a user's personal token and the text of the user.
/// </summary>
internal static class GitHubCommentTransport
{
    /// <summary>The name of the HTTP client of the GitHub adapters.</summary>
    internal const string HttpClientName = "GitHubProvider";

    private const string ReplyMutation =
        "mutation AddReviewThreadReply($threadId: ID!, $body: String!) { addPullRequestReviewThreadReply(input: { pullRequestReviewThreadId: $threadId, body: $body }) { comment { id databaseId } } }";

    private const string ResolveMutation =
        "mutation ResolveReviewThread($threadId: ID!) { resolveReviewThread(input: { threadId: $threadId }) { thread { id isResolved } } }";

    private const string UnresolveMutation =
        "mutation UnresolveReviewThread($threadId: ID!) { unresolveReviewThread(input: { threadId: $threadId }) { thread { id isResolved } } }";

    /// <summary>Answers a review thread, addressed by its GraphQL node id.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="threadId">The node id of the review thread.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> SendThreadReplyAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string threadId,
        string body,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GitHubConnectionVerifier.BuildGraphQlUri(host))
        {
            Content = JsonContent.Create(new { query = ReplyMutation, variables = new { threadId, body } }),
        };
        await context.AuthorizeRequestAsync(request, ct).ConfigureAwait(false);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Resolves or reopens a review thread, addressed by its GraphQL node id.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="threadId">The node id of the review thread.</param>
    /// <param name="resolve">True to resolve the thread, false to reopen it.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> SendResolutionAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string threadId,
        bool resolve,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GitHubConnectionVerifier.BuildGraphQlUri(host))
        {
            Content = JsonContent.Create(new { query = resolve ? ResolveMutation : UnresolveMutation, variables = new { threadId } }),
        };
        await context.AuthorizeRequestAsync(request, ct).ConfigureAwait(false);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Starts a review thread on lines of a file of the pull request at the given commit.</summary>
    /// <remarks>
    ///     The REST route names the commit, so the thread stays at that commit when the head moves. <c>line</c> is the
    ///     last line of a range, <c>side</c> is <c>RIGHT</c> for the new side and <c>LEFT</c> for the old side, and a
    ///     range adds <c>start_line</c> and <c>start_side</c>. GitHub answers 422 for a line outside the diff.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="comment">The comment with its position.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostReviewCommentAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int number,
        LineReviewComment comment,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/comments"),
                HttpMethod.Post,
                ct)
            .ConfigureAwait(false);
        request.Content = JsonContent.Create(comment);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Posts a comment in the conversation of the pull request, which GitHub keeps as an issue comment because the
    ///     conversation of a pull request is its issue timeline.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostIssueCommentAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int number,
        string body,
        CancellationToken ct)
    {
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments"),
                HttpMethod.Post,
                ct)
            .ConfigureAwait(false);
        request.Content = JsonContent.Create(new { body });
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces the text of an issue comment, a review comment or the summary of a submitted review.</summary>
    /// <remarks>
    ///     An issue comment changes through <c>PATCH /issues/comments/{id}</c>, a review comment through
    ///     <c>PATCH /pulls/comments/{id}</c>, and a review summary through <c>PUT /pulls/{number}/reviews/{id}</c>.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="kind">The kind of the comment.</param>
    /// <param name="id">The database id of the comment, or of the review for a review summary.</param>
    /// <param name="body">The new text.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> EditCommentAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        int number,
        CommentKind kind,
        long id,
        string body,
        CancellationToken ct)
    {
        var (route, method) = kind switch
        {
            CommentKind.ReviewSummary => ($"/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews/{id.ToString(CultureInfo.InvariantCulture)}",
                HttpMethod.Put),
            CommentKind.ReviewComment => ($"/pulls/comments/{id.ToString(CultureInfo.InvariantCulture)}", HttpMethod.Patch),
            _ => ($"/issues/comments/{id.ToString(CultureInfo.InvariantCulture)}", HttpMethod.Patch),
        };
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}{route}"), method, ct)
            .ConfigureAwait(false);
        request.Content = JsonContent.Create(new { body });
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes an issue comment or a review comment; GitHub deletes no submitted review.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the request.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="repositoryPath">The owner and name of the repository.</param>
    /// <param name="kind">The kind of the comment, an issue comment or a review comment.</param>
    /// <param name="id">The database id of the comment.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> DeleteCommentAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryPath,
        CommentKind kind,
        long id,
        CancellationToken ct)
    {
        var route = kind == CommentKind.ReviewComment
            ? $"/pulls/comments/{id.ToString(CultureInfo.InvariantCulture)}"
            : $"/issues/comments/{id.ToString(CultureInfo.InvariantCulture)}";
        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"/repos/{repositoryPath}{route}"),
                HttpMethod.Delete,
                ct)
            .ConfigureAwait(false);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Turns a stored repository identifier into the <c>owner/name</c> pair the REST API is addressed by, and looks the
    ///     repository up when the identifier is the numeric id of GitHub.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="context">The verified credential that authorizes the lookup.</param>
    /// <param name="host">The GitHub host.</param>
    /// <param name="repositoryId">The stored identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">The lookup failed or returned no name.</exception>
    internal static async Task<string> ResolveRepositoryPathAsync(
        IHttpClientFactory httpClientFactory,
        GitHubConnectionVerifier.GitHubConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        CancellationToken ct)
    {
        if (ProviderRepositoryPath.LooksLikeOwnerAndName(repositoryId))
        {
            return repositoryId.Trim();
        }

        using var request = await context.CreateAuthenticatedRequestAsync(
                GitHubConnectionVerifier.BuildApiUri(host, $"/repositories/{Uri.EscapeDataString(repositoryId)}"),
                ct: ct)
            .ConfigureAwait(false);
        using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub repository lookup for {repositoryId} failed with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<RepositoryLookupResponse>(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload?.FullName))
        {
            throw new InvalidOperationException($"GitHub repository lookup for {repositoryId} returned no repository name.");
        }

        return payload.FullName.Trim();
    }

    private sealed record RepositoryLookupResponse(
        [property: JsonPropertyName("full_name")]
        string? FullName);

    /// <summary>The body of a review comment on lines, as the REST route of GitHub takes it.</summary>
    /// <param name="Body">The text.</param>
    /// <param name="CommitId">The commit that the line numbers refer to.</param>
    /// <param name="Path">The path of the file at the head.</param>
    /// <param name="Line">The line, and for a range its last line.</param>
    /// <param name="Side"><c>RIGHT</c> for the new side, <c>LEFT</c> for the old side.</param>
    /// <param name="StartLine">The first line of a range, or null.</param>
    /// <param name="StartSide">The side of the first line of a range, or null.</param>
    internal sealed record LineReviewComment(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("commit_id")]
        string CommitId,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("line")] int Line,
        [property: JsonPropertyName("side")] string Side,
        [property: JsonPropertyName("start_line")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? StartLine = null,
        [property: JsonPropertyName("start_side")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? StartSide = null);

    /// <summary>The kinds of comment that GitHub addresses through different routes.</summary>
    internal enum CommentKind
    {
        /// <summary>A comment in the conversation of the pull request, which GitHub keeps on its issue.</summary>
        IssueComment = 0,

        /// <summary>A comment in a review thread.</summary>
        ReviewComment = 1,

        /// <summary>The summary that a reviewer wrote when submitting a review.</summary>
        ReviewSummary = 2,
    }
}
