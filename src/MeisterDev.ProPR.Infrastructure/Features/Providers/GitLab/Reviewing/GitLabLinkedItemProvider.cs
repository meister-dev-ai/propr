// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>
///     Retrieves the GitLab issues a merge request closes, plus on-demand issue detail / discussion
///     lookups. Fails soft: any error yields an empty result.
/// </summary>
/// <remarks>
///     <para>
///         An issue of the project of the merge request has its internal identifier as key, such as <c>3</c>. A merge
///         request can also close an issue of another project, whose internal identifier can repeat one of the own
///         project, so such an issue has the full GitLab reference as key, such as <c>team/other#3</c>, or the numeric
///         project identifier and the internal identifier, such as <c>202#3</c>, when GitLab returns no reference. The
///         detail, discussion and related-link lookups read an issue with such a key in the project of the key.
///     </para>
///     <para>
///         The review tools pass keys that the model chooses, and the connection can reach issues of many projects. A
///         lookup therefore reads an issue of another project only when its key is one of the issues that this merge
///         request closes, or a related link of one of them. Any other key of another project is refused like an unknown
///         issue, so content of a merge request cannot make ProPR read an unrelated issue into a review. An issue of the
///         project of the merge request is read by its internal identifier as before.
///     </para>
/// </remarks>
internal sealed partial class GitLabLinkedItemProvider(
    GitLabConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory,
    ILogger<GitLabLinkedItemProvider> logger) : ILinkedItemProvider
{
    public ScmProvider Provider => ScmProvider.GitLab;

    public async Task<IReadOnlyList<LinkedItem>> DiscoverLinkedItemsAsync(
        Guid clientId,
        PullRequest pullRequest,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (context, host) = await this.ResolveAsync(clientId, pullRequest, cancellationToken);
            return await this.ReadClosedIssuesAsync(context, host, pullRequest.RepositoryId, pullRequest.PullRequestId, cancellationToken);
        }
        catch (Exception ex)
        {
            LogDiscoveryFailed(logger, pullRequest.PullRequestId, ex);
            return [];
        }
    }

    /// <summary>
    ///     Reads every issue a merge request closes with the credentials of a connection that the caller verified, and
    ///     does not fail soft: the live overview of the PR view reports a failed read, and never shows an incomplete list
    ///     as the issues of the merge request.
    /// </summary>
    /// <param name="context">The verified connection.</param>
    /// <param name="host">The host of the connection.</param>
    /// <param name="repositoryId">The GitLab project identifier or its path.</param>
    /// <param name="pullRequestId">The internal identifier of the merge request in the project.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ProviderThrottledException">GitLab limited the rate of requests.</exception>
    /// <exception cref="HttpRequestException">GitLab answered a page with an error, or the request failed.</exception>
    internal Task<IReadOnlyList<LinkedItem>> ReadLinkedItemsAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        int pullRequestId,
        CancellationToken cancellationToken) =>
        this.ReadClosedIssuesAsync(context, host, repositoryId, pullRequestId, cancellationToken);

    public async Task<LinkedItemDetails?> GetItemDetailsAsync(
        Guid clientId,
        PullRequest pullRequest,
        string providerKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (context, host) = await this.ResolveAsync(clientId, pullRequest, cancellationToken);
            if (!await this.MayReadAsync(context, host, pullRequest, providerKey, cancellationToken))
            {
                return null;
            }

            var issue = await this.GetIssueAsync(context, host, pullRequest.RepositoryId, providerKey, cancellationToken);
            if (issue is null)
            {
                return null;
            }

            var fields = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(issue.State))
            {
                fields["State"] = issue.State;
            }

            if (issue.Labels is { Count: > 0 })
            {
                fields["Labels"] = string.Join(", ", issue.Labels);
            }

            return new LinkedItemDetails(
                providerKey,
                "Issue",
                issue.Title ?? $"Issue #{providerKey}",
                issue.Description,
                issue.State,
                fields,
                []);
        }
        catch (Exception ex)
        {
            LogItemFailed(logger, providerKey, ex);
            return null;
        }
    }

    public async Task<IReadOnlyList<LinkedItemComment>> GetItemDiscussionAsync(
        Guid clientId,
        PullRequest pullRequest,
        string providerKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (context, host) = await this.ResolveAsync(clientId, pullRequest, cancellationToken);
            if (!await this.MayReadAsync(context, host, pullRequest, providerKey, cancellationToken))
            {
                return [];
            }

            var (project, iid) = Locate(pullRequest.RepositoryId, providerKey);

            using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                GitLabConnectionVerifier.BuildApiUri(
                    host,
                    $"/projects/{Uri.EscapeDataString(project)}/issues/{Uri.EscapeDataString(iid)}/notes",
                    "per_page=100"),
                context.Connection.Secret);
            using var response = await httpClientFactory.CreateClient("GitLabProvider").SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var notes = await response.Content.ReadFromJsonAsync<IReadOnlyList<IssueNote>>(cancellationToken) ?? [];
            return notes
                .Where(n => !n.System)
                .Select(n => new LinkedItemComment(n.Author?.Username ?? "Unknown", n.CreatedAt, n.Body ?? string.Empty))
                .ToList()
                .AsReadOnly();
        }
        catch (Exception ex)
        {
            LogDiscussionFailed(logger, providerKey, ex);
            return [];
        }
    }

    public async Task<LinkedItem?> ResolveRelatedLinkAsync(
        Guid clientId,
        PullRequest pullRequest,
        string relatedTargetKey,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (context, host) = await this.ResolveAsync(clientId, pullRequest, cancellationToken);
            if (!await this.MayReadAsync(context, host, pullRequest, relatedTargetKey, cancellationToken))
            {
                return null;
            }

            var issue = await this.GetIssueAsync(context, host, pullRequest.RepositoryId, relatedTargetKey, cancellationToken);
            return issue is null ? null : MapSummary(issue, pullRequest.RepositoryId);
        }
        catch (Exception ex)
        {
            LogItemFailed(logger, relatedTargetKey, ex);
            return null;
        }
    }

    private static LinkedItem MapSummary(IssueResponse issue, string repositoryId)
    {
        return new LinkedItem(
            KeyOf(issue, repositoryId),
            "Issue",
            issue.Title ?? $"Issue #{issue.Iid}",
            issue.Description,
            issue.WebUrl,
            [],
            issue.State);
    }

    // Reads every page of the closed issues, which GitLab pages with the next page number in X-Next-Page. A page that GitLab
    // answers with an error, and an empty page while X-Next-Page points to another page, end the read with an exception,
    // so no caller takes the issues of the earlier pages for the complete list.
    private async Task<IReadOnlyList<LinkedItem>> ReadClosedIssuesAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        int pullRequestId,
        CancellationToken ct)
    {
        var issues = await ProviderRestPager.LoadAllAsync(
            async (page, pageSize, pageCt) =>
            {
                using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                    GitLabConnectionVerifier.BuildApiUri(
                        host,
                        $"/projects/{Uri.EscapeDataString(repositoryId)}/merge_requests/{pullRequestId}/closes_issues",
                        $"per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}"),
                    context.Connection.Secret);
                using var response = await httpClientFactory.CreateClient("GitLabProvider").SendAsync(request, pageCt);
                if (GitLabReadFailures.IsThrottled(response))
                {
                    throw new ProviderThrottledException("GitLab limited the rate of requests for the issues that a merge request closes.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"GitLab answered a page of the issues that a merge request closes with status {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}.",
                        null,
                        response.StatusCode);
                }

                var items = await response.Content.ReadFromJsonAsync<IReadOnlyList<IssueResponse>>(pageCt) ??
                            throw new HttpRequestException("GitLab returned an empty answer for a page of the issues that a merge request closes.");
                return new ProviderRestPager.RestPage<IssueResponse>(items, GitLabPaginationHeaders.ReadGitLabHasMore(response));
            },
            IdentifyIssue,
            $"GitLab's closed issues of merge request {pullRequestId.ToString(CultureInfo.InvariantCulture)}",
            ct,
            requireComplete: true);

        return issues
            .Select(issue => MapSummary(issue, repositoryId))
            .ToList()
            .AsReadOnly();
    }

    // The key of an issue: its internal identifier in the project of the merge request, and otherwise its full
    // reference, or the project identifier and the internal identifier when GitLab returns no reference.
    private static string KeyOf(IssueResponse issue, string repositoryId)
    {
        var iid = issue.Iid.ToString(CultureInfo.InvariantCulture);
        if (issue.ProjectId is not { } projectId || InProject(issue, projectId, repositoryId))
        {
            return iid;
        }

        return issue.References?.Full is { Length: > 0 } full && full.EndsWith("#" + iid, StringComparison.Ordinal)
            ? full
            : $"{projectId.ToString(CultureInfo.InvariantCulture)}#{iid}";
    }

    // The project of the merge request is given by its numeric identifier or by its path. A path is compared with the
    // project of the full reference. An issue whose project cannot be compared, because GitLab returned no reference,
    // does not count as an issue of the project of the merge request, so its key keeps its numeric project identifier.
    private static bool InProject(IssueResponse issue, long projectId, string repositoryId)
    {
        var project = repositoryId.Trim().Trim('/');
        if (project.Length > 0 && project.All(char.IsAsciiDigit))
        {
            return string.Equals(project, projectId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        var full = issue.References?.Full;
        var separator = full?.LastIndexOf('#') ?? -1;
        return separator > 0 && string.Equals(full![..separator], project, StringComparison.OrdinalIgnoreCase);
    }

    // Whether a lookup may read the issue of a key. A key of the project of the merge request may always be read. A key
    // of another project may be read only when the merge request closes that issue or one of its issues links to it.
    private async Task<bool> MayReadAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context,
        ProviderHostRef host,
        PullRequest pullRequest,
        string key,
        CancellationToken ct)
    {
        var (project, _) = Locate(pullRequest.RepositoryId, key);
        if (string.Equals(project.Trim().Trim('/'), pullRequest.RepositoryId.Trim().Trim('/'), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var linked = await this.ReadClosedIssuesAsync(context, host, pullRequest.RepositoryId, pullRequest.PullRequestId, ct);
        if (linked.Any(item => string.Equals(item.ProviderKey, key, StringComparison.Ordinal) ||
                               item.RelatedLinks.Any(link => string.Equals(link.TargetKey, key, StringComparison.Ordinal))))
        {
            return true;
        }

        LogUnlinkedKeyRefused(logger, pullRequest.PullRequestId);
        return false;
    }

    // The project and the internal identifier of an issue key: a key with a project, such as team/other#3, names its
    // project, and any other key is an internal identifier in the project of the merge request.
    private static (string Project, string Iid) Locate(string repositoryId, string key)
    {
        var separator = key.LastIndexOf('#');
        return separator > 0 && separator < key.Length - 1 ? (key[..separator], key[(separator + 1)..]) : (repositoryId, key);
    }

    // A merge request can close issues of other projects, whose internal identifiers repeat, so an issue is identified by
    // its global identifier where GitLab returns one.
    private static string IdentifyIssue(IssueResponse issue) =>
        issue.Id is { } id
            ? id.ToString(CultureInfo.InvariantCulture)
            : issue.WebUrl ?? issue.Iid.ToString(CultureInfo.InvariantCulture);

    private async Task<IssueResponse?> GetIssueAsync(
        GitLabConnectionVerifier.GitLabConnectionContext context,
        ProviderHostRef host,
        string repositoryId,
        string issueKey,
        CancellationToken ct)
    {
        var (project, iid) = Locate(repositoryId, issueKey);
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"/projects/{Uri.EscapeDataString(project)}/issues/{Uri.EscapeDataString(iid)}"),
            context.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<IssueResponse>(ct)
            : null;
    }

    private async Task<(GitLabConnectionVerifier.GitLabConnectionContext Context, ProviderHostRef Host)> ResolveAsync(
        Guid clientId,
        PullRequest pullRequest,
        CancellationToken ct)
    {
        var host = new ProviderHostRef(ScmProvider.GitLab, pullRequest.OrganizationUrl);
        var context = await connectionVerifier.VerifyAsync(clientId, host, ct);
        return (context, host);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Failed to discover linked issues for MR !{PullRequestId}. Proceeding without linked-item context.")]
    private static partial void LogDiscoveryFailed(ILogger logger, int pullRequestId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Refused a lookup of an issue of another project that MR !{PullRequestId} does not close.")]
    private static partial void LogUnlinkedKeyRefused(ILogger logger, int pullRequestId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed to fetch linked issue {IssueKey}.")]
    private static partial void LogItemFailed(ILogger logger, string issueKey, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed to fetch discussion for linked issue {IssueKey}.")]
    private static partial void LogDiscussionFailed(ILogger logger, string issueKey, Exception ex);

    private sealed record IssueResponse(
        [property: JsonPropertyName("id")] long? Id,
        [property: JsonPropertyName("project_id")]
        long? ProjectId,
        [property: JsonPropertyName("references")]
        IssueReferences? References,
        [property: JsonPropertyName("iid")] int Iid,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("description")]
        string? Description,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("web_url")]
        string? WebUrl,
        [property: JsonPropertyName("labels")] IReadOnlyList<string>? Labels);

    private sealed record IssueReferences([property: JsonPropertyName("full")] string? Full);

    private sealed record IssueNote(
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("system")] bool System,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("author")] IssueNoteAuthor? Author);

    private sealed record IssueNoteAuthor(
        [property: JsonPropertyName("username")]
        string? Username);
}
