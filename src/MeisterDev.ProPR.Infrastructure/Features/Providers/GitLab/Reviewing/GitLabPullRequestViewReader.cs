// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.ProviderSupport;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Support;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>Reads a GitLab merge request live for the PR view, with the credentials of the connection named in the target.</summary>
/// <remarks>
///     The reader verifies the named connection on every read. The verification refuses a connection that is inactive,
///     that belongs to another client or provider family, or whose host differs from the host of the target.
/// </remarks>
internal sealed partial class GitLabPullRequestViewReader(
    GitLabConnectionVerifier connectionVerifier,
    IHttpClientFactory httpClientFactory,
    GitLabLinkedItemProvider linkedItems) : IPullRequestViewReader
{
    // GitLab serves at most 100 entries on one page.
    private const int PageSize = 100;

    public ScmProvider Provider => ScmProvider.GitLab;

    public async Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);
        try
        {
            var mergeRequest = await this.ReadMergeRequestAsync(connection, host, target, ct).ConfigureAwait(false);

            // A failed or throttled page of the closed issues fails the overview, so an incomplete list never counts as the
            // issues of the merge request.
            var linked = await linkedItems.ReadLinkedItemsAsync(connection, host, target.RepositoryId, target.Number, ct)
                .ConfigureAwait(false);
            return new PullRequestViewLiveOverview(
                string.IsNullOrWhiteSpace(mergeRequest.Title)
                    ? $"Merge Request !{target.Number.ToString(CultureInfo.InvariantCulture)}"
                    : mergeRequest.Title,
                string.IsNullOrWhiteSpace(mergeRequest.Description) ? null : mergeRequest.Description,
                MapState(mergeRequest.State, mergeRequest.Draft || mergeRequest.WorkInProgress),
                Person(mergeRequest.Author),
                mergeRequest.SourceBranch,
                mergeRequest.TargetBranch,
                mergeRequest.WebUrl,
                new PullRequestViewRevision(mergeRequest.DiffRefs?.HeadSha ?? mergeRequest.Sha, mergeRequest.DiffRefs?.BaseSha),
                linked.Select(item => new PullRequestViewLinkedItem(item.ProviderKey, item.ItemType, item.Title, item.State, item.Url))
                    .ToList()
                    .AsReadOnly());
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    public async Task<PullRequestViewConversation> ReadConversationAsync(
        PullRequestViewTarget target,
        ThreadOwnershipResolver ownership,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ownership);

        var (connection, host) = await this.ConnectAsync(target, ct).ConfigureAwait(false);

        // GitLab names an author by username, and the verification of the connection returns the username the
        // connection authenticates as. ProPR's comments are recognized by that username where no provenance is recorded.
        ownership.ContributeIdentity(new ThreadOwnerIdentity(Login: connection.AuthenticatedUsername));
        try
        {
            // The discussions of a merge request hold every note: general comments, diff threads and system notes.
            var discussions = await ProviderRestPager.LoadAllAsync(
                    (page, pageSize, pageCt) => this.ReadDiscussionPageAsync(connection, host, target, page, pageSize, pageCt),
                    IdentifyDiscussion,
                    $"GitLab's discussion listing for merge request {target.Number.ToString(CultureInfo.InvariantCulture)}",
                    ct,
                    PageSize,
                    PullRequestViewPaging.MaxPages,
                    requireComplete: true)
                .ConfigureAwait(false);
            var threads = discussions
                .Select(ToThread)
                .OfType<PullRequestViewThread>()
                .ToList();
            return PullRequestViewOwnership.Mark(threads, ownership);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw Translate(ex);
        }
    }

    /// <summary>Maps the state of a merge request to the state of the PR view.</summary>
    /// <remarks>
    ///     GitLab reports locked while it merges a merge request, and the merge request is still open then. Every state
    ///     other than opened, locked and merged counts as closed.
    /// </remarks>
    internal static CodeReviewState MapState(string? state, bool draft) =>
        state?.Trim().ToLowerInvariant() switch
        {
            "opened" or "locked" => draft ? CodeReviewState.Draft : CodeReviewState.Open,
            "merged" => CodeReviewState.Merged,
            _ => CodeReviewState.Closed,
        };

    private async Task<(GitLabConnectionVerifier.GitLabConnectionContext Connection, ProviderHostRef Host)> ConnectAsync(
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        if (target.Provider != ScmProvider.GitLab ||
            !Uri.TryCreate(target.HostBaseUrl?.Trim(), UriKind.Absolute, out _))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Refused, "The source control connection does not serve this GitLab host.");
        }

        var host = new ProviderHostRef(ScmProvider.GitLab, target.HostBaseUrl);
        try
        {
            var connection = await connectionVerifier
                .VerifyAsync(new ConnectionDiscoveryContext(target.ClientId, target.ConnectionId, host), ct)
                .ConfigureAwait(false);
            return (connection, host);
        }
        catch (InvalidOperationException ex)
        {
            // The verification raises this when the connection is unavailable for the client and the host, when GitLab
            // does not accept its credentials, and, as a typed failure, when GitLab limits the rate or answers with an
            // error.
            var failure = PullRequestViewVerificationFailures.Classify(ex);
            throw new PullRequestViewReadException(
                failure,
                failure switch
                {
                    PullRequestViewReadFailure.Throttled => "GitLab limited the rate of requests.",
                    PullRequestViewReadFailure.Refused =>
                        "The source control connection is not available for this GitLab host, or GitLab did not accept its credentials.",
                    _ => "The source control connection could not be verified with GitLab.",
                },
                ex);
        }
        catch (Exception ex) when (IsUntranslated(ex, ct))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The source control connection could not be verified with GitLab.", ex);
        }
    }

    private async Task<MergeRequestResponse> ReadMergeRequestAsync(
        GitLabConnectionVerifier.GitLabConnectionContext connection,
        ProviderHostRef host,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
            GitLabConnectionVerifier.BuildApiUri(host, $"{ProjectPath(target)}/merge_requests/{target.Number.ToString(CultureInfo.InvariantCulture)}"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the merge request");
        var mergeRequest = await response.Content.ReadFromJsonAsync<MergeRequestResponse>(ct).ConfigureAwait(false)
                           ?? throw new PullRequestViewReadException(
                               PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the merge request.");

        if (AnswersForAnotherProject(target.RepositoryId, mergeRequest.ProjectId))
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.NotFound,
                "GitLab answered for another project than the requested one. The project may have been renamed or moved.");
        }

        return mergeRequest;
    }

    private async Task<ProviderRestPager.RestPage<DiscussionResponse>> ReadDiscussionPageAsync(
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
                $"{ProjectPath(target)}/merge_requests/{target.Number.ToString(CultureInfo.InvariantCulture)}/discussions",
                $"per_page={pageSize.ToString(CultureInfo.InvariantCulture)}&page={page.ToString(CultureInfo.InvariantCulture)}"),
            connection.Connection.Secret);
        using var response = await httpClientFactory.CreateClient("GitLabProvider")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "the discussions of the merge request");
        var discussions = await response.Content.ReadFromJsonAsync<IReadOnlyList<DiscussionResponse>>(ct).ConfigureAwait(false)
                          ?? throw new PullRequestViewReadException(
                              PullRequestViewReadFailure.Failed, "GitLab returned an empty answer for the discussions of the merge request.");
        return new ProviderRestPager.RestPage<DiscussionResponse>(discussions, GitLabPaginationHeaders.ReadGitLabHasMore(response));
    }

    // An individual note is a single comment on the merge request: GitLab writes system notes, such as a push or a change
    // of state, as individual notes. A discussion with a diff position is anchored to a file, and every other discussion
    // is a general thread.
    private static PullRequestViewThread? ToThread(DiscussionResponse discussion)
    {
        var notes = discussion.Notes ?? [];
        if (notes.Count == 0)
        {
            return null;
        }

        var providerThreadId = string.IsNullOrWhiteSpace(discussion.Id) ? null : discussion.Id;
        var threadId = providerThreadId ?? $"note-{notes[0].Id.ToString(CultureInfo.InvariantCulture)}";
        var comments = notes.Select(ToComment).ToList().AsReadOnly();
        var updatedAt = notes.Max(note => note.UpdatedAt ?? note.CreatedAt);
        if (discussion.IndividualNote)
        {
            var kind = notes[0].System ? PullRequestViewThreadKind.Activity : PullRequestViewThreadKind.General;
            return new PullRequestViewThread(threadId, providerThreadId, kind, null, null, null, updatedAt, comments);
        }

        var status = Status(notes);
        var position = notes.Select(note => note.Position).FirstOrDefault(candidate => candidate is not null);
        var path = string.IsNullOrWhiteSpace(position?.NewPath) ? position?.OldPath : position.NewPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return new PullRequestViewThread(threadId, providerThreadId, PullRequestViewThreadKind.General, null, null, status, updatedAt, comments);
        }

        // A position with a new line is on the new side, also for a context line, which carries both lines. A range gives
        // its last line in the position and its first line in line_range.
        var oldSide = position!.NewLine is null;
        var last = oldSide ? position.OldLine : position.NewLine;
        var first = oldSide ? position.LineRange?.Start?.OldLine : position.LineRange?.Start?.NewLine;
        return new PullRequestViewThread(
            threadId,
            providerThreadId,
            PullRequestViewThreadKind.File,
            path,
            oldSide ? null : last,
            status,
            updatedAt,
            comments,
            OldLine: oldSide ? last : null,
            StartLine: first is { } start && start < last ? start : null);
    }

    // GitLab marks every resolvable note of a resolved discussion as resolved. A discussion without a resolvable note has
    // no status.
    private static string? Status(IReadOnlyList<NoteResponse> notes) =>
        notes.Any(note => note.Resolved) ? "Fixed" : notes.Any(note => note.Resolvable) ? "Active" : null;

    private static PullRequestViewComment ToComment(NoteResponse note)
    {
        var login = string.IsNullOrWhiteSpace(note.Author?.Username) ? null : note.Author.Username.Trim();
        return new PullRequestViewComment(
            note.Id.ToString(CultureInfo.InvariantCulture),
            login,
            ReviewOverviewPresentation.AuthorName(note.Author?.Name, login) ?? login ?? "Unknown",
            ProviderSnapshotCommentIdentity.FromLogin(login),
            note.System,
            note.CreatedAt,
            note.UpdatedAt is { } updated && note.CreatedAt is { } created && updated > created ? updated : null,
            note.Body ?? string.Empty);
    }

    private static PullRequestIndexPerson? Person(AuthorResponse? author)
    {
        if (string.IsNullOrWhiteSpace(author?.Username))
        {
            return null;
        }

        var login = author.Username.Trim();
        return new PullRequestIndexPerson(login, ReviewOverviewPresentation.AuthorName(author.Name, login) ?? login);
    }

    // A discussion is named by its own id. Its note ids are the fallback, so discussions without an id stay distinct.
    private static string IdentifyDiscussion(DiscussionResponse discussion) =>
        string.IsNullOrWhiteSpace(discussion.Id)
            ? string.Join(',', (discussion.Notes ?? []).Select(note => note.Id.ToString(CultureInfo.InvariantCulture)))
            : discussion.Id;

    // The answer must belong to the requested project. The PR view addresses a project by its numeric identifier, and an
    // answer with another project identifier counts as not found, as on the providers that address a repository by a path
    // that a rename can give to another repository. A path in place of the identifier has nothing to compare.
    private static bool AnswersForAnotherProject(string requested, long? answered)
    {
        var addressed = requested.Trim();
        return answered is > 0 &&
               addressed.Length > 0 &&
               addressed.All(char.IsAsciiDigit) &&
               !string.Equals(addressed, answered.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static string ProjectPath(PullRequestViewTarget target) => $"/projects/{Uri.EscapeDataString(target.RepositoryId.Trim())}";

    private static void EnsureSuccess(HttpResponseMessage response, string subject)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (GitLabReadFailures.IsThrottled(response))
        {
            throw new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "GitLab limited the rate of requests.");
        }

        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, $"GitLab does not know {subject}."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new PullRequestViewReadException(
                PullRequestViewReadFailure.Refused, $"GitLab refused {subject} to the source control connection."),
            _ => new PullRequestViewReadException(
                PullRequestViewReadFailure.Failed,
                $"GitLab answered the request for {subject} with status {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}."),
        };
    }

    // A failure that the reader did not raise itself, other than the cancellation of the caller.
    private static bool IsUntranslated(Exception ex, CancellationToken ct) =>
        ex is not PullRequestViewReadException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    // The messages describe the failed step and contain no text of the answer. A JSON error can quote the answer, so it is
    // not kept as the inner exception. A failed answer that a helper reports with its status, such as a page of the closed
    // issues, maps to the same failure as in EnsureSuccess.
    private static PullRequestViewReadException Translate(Exception ex) =>
        ex switch
        {
            ProviderThrottledException => new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "GitLab limited the rate of requests.", ex),
            JsonException => new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "GitLab returned an answer that could not be read."),
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } => new PullRequestViewReadException(
                PullRequestViewReadFailure.NotFound, "GitLab did not find the requested resource.", ex),
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => new PullRequestViewReadException(
                PullRequestViewReadFailure.Refused, "GitLab refused the request of the source control connection.", ex),
            _ => new PullRequestViewReadException(PullRequestViewReadFailure.Failed, "The read from GitLab failed.", ex),
        };

    private sealed record MergeRequestResponse(
        [property: JsonPropertyName("project_id")]
        long? ProjectId,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("description")]
        string? Description,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("work_in_progress")]
        bool WorkInProgress,
        [property: JsonPropertyName("author")] AuthorResponse? Author,
        [property: JsonPropertyName("source_branch")]
        string? SourceBranch,
        [property: JsonPropertyName("target_branch")]
        string? TargetBranch,
        [property: JsonPropertyName("web_url")]
        string? WebUrl,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("diff_refs")]
        DiffRefsResponse? DiffRefs)
    {
        /// <summary>Whether GitLab can merge the merge request now, or the first reason why not.</summary>
        [JsonPropertyName("detailed_merge_status")]
        public string? DetailedMergeStatus { get; init; }

        /// <summary>The project that holds the source branch.</summary>
        [JsonPropertyName("source_project_id")]
        public long? SourceProjectId { get; init; }

        /// <summary>The project that holds the target branch.</summary>
        [JsonPropertyName("target_project_id")]
        public long? TargetProjectId { get; init; }

        /// <summary>
        ///     The option "Delete source branch" of the merge request. GitLab sets it from the parameter
        ///     <c>remove_source_branch</c> of the merge request, and from the project setting
        ///     <c>remove_source_branch_after_merge</c> when the merge request is created without it.
        /// </summary>
        [JsonPropertyName("force_remove_source_branch")]
        public bool? ForceRemoveSourceBranch { get; init; }

        /// <summary>The deletion that a merge or an automatic merge of the merge request requested, or null before one.</summary>
        [JsonPropertyName("should_remove_source_branch")]
        public bool? ShouldRemoveSourceBranch { get; init; }
    }

    private sealed record DiffRefsResponse(
        [property: JsonPropertyName("base_sha")]
        string? BaseSha,
        [property: JsonPropertyName("head_sha")]
        string? HeadSha);

    private sealed record AuthorResponse(
        [property: JsonPropertyName("username")]
        string? Username,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record DiscussionResponse(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("individual_note")]
        bool IndividualNote,
        [property: JsonPropertyName("notes")] IReadOnlyList<NoteResponse>? Notes);

    private sealed record NoteResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("author")] AuthorResponse? Author,
        [property: JsonPropertyName("created_at")]
        DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("updated_at")]
        DateTimeOffset? UpdatedAt,
        [property: JsonPropertyName("system")] bool System,
        [property: JsonPropertyName("resolvable")]
        bool Resolvable,
        [property: JsonPropertyName("resolved")]
        bool Resolved,
        [property: JsonPropertyName("position")]
        PositionResponse? Position);

    private sealed record PositionResponse(
        [property: JsonPropertyName("new_path")]
        string? NewPath,
        [property: JsonPropertyName("old_path")]
        string? OldPath,
        [property: JsonPropertyName("new_line")]
        int? NewLine,
        [property: JsonPropertyName("old_line")]
        int? OldLine = null,
        [property: JsonPropertyName("line_range")]
        LineRangeResponse? LineRange = null);

    private sealed record LineRangeResponse([property: JsonPropertyName("start")] LinePointResponse? Start);

    private sealed record LinePointResponse(
        [property: JsonPropertyName("old_line")]
        int? OldLine,
        [property: JsonPropertyName("new_line")]
        int? NewLine);
}
