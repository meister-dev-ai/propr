// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>
///     The GitLab requests that write discussions, notes and resolutions on a merge request. The reply publisher and the
///     status writer of the review pipeline send them with the client connection and, for notes, a body that carries the
///     AI marker; the comment writer of the PR view sends them with a user's personal token and the text of the user.
/// </summary>
/// <remarks>
///     The body travels form-encoded, not in the query string of GitLab's own examples, so the text stays out of the
///     request line and out of every proxy and access log.
/// </remarks>
internal static class GitLabCommentTransport
{
    /// <summary>The name of the HTTP client of the GitLab adapters.</summary>
    internal const string HttpClientName = "GitLabProvider";

    /// <summary>Starts a discussion without a diff position on the merge request.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostDiscussionAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        string body,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{MergeRequestPath(projectId, number)}/discussions"),
            token,
            HttpMethod.Post);
        request.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("body", body)]);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Starts a discussion on a line of a file of the merge request.</summary>
    /// <remarks>
    ///     The position names the base, start and head commits of the diff and both paths of the file. A line on the new
    ///     side carries <c>new_line</c>, a line on the old side <c>old_line</c>, and a context line both. The body travels
    ///     as JSON, because the position is a nested object.
    /// </remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="position">The position of the discussion.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostPositionedDiscussionAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        string body,
        TextPosition position,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{MergeRequestPath(projectId, number)}/discussions"),
            token,
            HttpMethod.Post);
        request.Content = JsonContent.Create(new PositionedDiscussion(body, position));
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the merge request, whose <c>diff_refs</c> hold the commits of its current diff.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> ReadMergeRequestAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, MergeRequestPath(projectId, number)), token);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Posts a note into a discussion of the merge request.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="discussionId">The discussion.</param>
    /// <param name="body">The finished body.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> PostNoteAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        string discussionId,
        string body,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{MergeRequestPath(projectId, number)}/discussions/{Uri.EscapeDataString(discussionId)}/notes"),
            token,
            HttpMethod.Post);
        request.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("body", body)]);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Resolves or reopens a discussion of the merge request; GitLab applies the state to the whole thread.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="discussionId">The discussion.</param>
    /// <param name="resolved">True to resolve the discussion, false to reopen it.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> SetResolvedAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        string discussionId,
        bool resolved,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(
                host,
                $"{MergeRequestPath(projectId, number)}/discussions/{Uri.EscapeDataString(discussionId)}",
                resolved ? "resolved=true" : "resolved=false"),
            token,
            HttpMethod.Put);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces the text of a note of the merge request.</summary>
    /// <remarks>The notes route addresses a note of any discussion of the merge request by its id.</remarks>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="noteId">The note.</param>
    /// <param name="body">The new text.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> EditNoteAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        long noteId,
        string body,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{MergeRequestPath(projectId, number)}/notes/{noteId.ToString(CultureInfo.InvariantCulture)}"),
            token,
            HttpMethod.Put);
        request.Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("body", body)]);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a note of the merge request; GitLab removes a discussion with its last note.</summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="host">The GitLab host.</param>
    /// <param name="token">The token that authorizes the request.</param>
    /// <param name="projectId">The numeric id or the path of the project.</param>
    /// <param name="number">The internal id of the merge request.</param>
    /// <param name="noteId">The note.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HttpResponseMessage> DeleteNoteAsync(
        IHttpClientFactory httpClientFactory,
        ProviderHostRef host,
        string token,
        string projectId,
        int number,
        long noteId,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{MergeRequestPath(projectId, number)}/notes/{noteId.ToString(CultureInfo.InvariantCulture)}"),
            token,
            HttpMethod.Delete);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
    }

    private static string MergeRequestPath(string projectId, int number) =>
        $"/projects/{Uri.EscapeDataString(projectId.Trim())}/merge_requests/{number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The position of a discussion on a line of a file, as GitLab takes it.</summary>
    /// <param name="BaseSha">The base commit of the diff.</param>
    /// <param name="StartSha">The start commit of the diff.</param>
    /// <param name="HeadSha">The head commit of the diff.</param>
    /// <param name="OldPath">The path of the file at the base.</param>
    /// <param name="NewPath">The path of the file at the head.</param>
    /// <param name="OldLine">The line on the old side, or null.</param>
    /// <param name="NewLine">The line on the new side, or null.</param>
    internal sealed record TextPosition(
        [property: JsonPropertyName("base_sha")]
        string BaseSha,
        [property: JsonPropertyName("start_sha")]
        string StartSha,
        [property: JsonPropertyName("head_sha")]
        string HeadSha,
        [property: JsonPropertyName("old_path")]
        string OldPath,
        [property: JsonPropertyName("new_path")]
        string NewPath,
        [property: JsonPropertyName("old_line")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? OldLine,
        [property: JsonPropertyName("new_line")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? NewLine)
    {
        /// <summary>Always <c>text</c>, the position of a line of a text file.</summary>
        [JsonPropertyName("position_type")]
        public string PositionType => "text";
    }

    private sealed record PositionedDiscussion(
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("position")]
        TextPosition Position);
}
