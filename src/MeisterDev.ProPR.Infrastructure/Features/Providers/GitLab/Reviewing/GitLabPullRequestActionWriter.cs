// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing;

/// <summary>
///     Casts and withdraws the votes of a user on a GitLab merge request, merges, closes and reopens it, marks it as ready
///     and as a draft, with the user's personal token.
/// </summary>
/// <remarks>
///     <para>
///         An approval goes to the approve endpoint with the head commit that the user saw in <c>sha</c>; GitLab answers 409
///         when the head or the diff changed since that commit. A change request and its removal go through the GraphQL
///         mutations <c>mergeRequestRequestChanges</c> and <c>mergeRequestDestroyRequestedChanges</c>, which take no text.
///         A reset of an approval goes to the unapprove endpoint, and a reset of a change request removes the change
///         request.
///     </para>
///     <para>
///         GitLab answers 401 when the account may not approve, also with a valid token. The writer verified the token in
///         the same request, so it reports a 401 as a missing permission, or for the author as the rule of the project
///         against approvals by the author, and the token stays usable for comments. GitLab answers the removal of an
///         approval that does not exist with 404. A GitLab version without the change request mutations answers with a
///         GraphQL error about an unknown field.
///     </para>
///     <para>
///         A merge goes to the merge endpoint with the head commit that the user saw in <c>sha</c>, the squash setting and
///         the deletion of the source branch. GitLab answers 409 when the head moved, 405 or 422 when the merge request
///         cannot be merged now, and 401 when the account may not merge. The answer of a merge holds the merge request; when
///         its state is not yet <c>merged</c>, the writer reads it again a few times. GitLab completes an accepted merge in
///         the background, so a cancellation of the request during these reads returns the merge as queued.
///     </para>
///     <para>
///         GitLab deletes the source branch after the merge when the merge request carries its own option "Delete source
///         branch" (<c>force_remove_source_branch</c>), also when the merge sends <c>should_remove_source_branch=false</c>. A
///         merge that keeps the branch, which includes every merge request from a fork, therefore clears that option first
///         with <c>remove_source_branch=false</c>, as the merge widget of GitLab does when the merger clears its box. When
///         GitLab refuses to clear the option, or keeps it, the writer does not merge.
///     </para>
///     <para>
///         A close and a reopening update the merge request with <c>state_event</c> <c>close</c> or <c>reopen</c>. GitLab
///         answers an event that does not apply to the merge request, such as reopening a merged one, with 200 and leaves
///         the state, so the writer takes the state of the merge request in the answer as the confirmation. GitLab answers
///         401 when the account may not edit the merge request, which the writer reports as a missing permission, as for
///         a merge.
///     </para>
///     <para>
///         Marking as ready and as a draft goes through the GraphQL mutation <c>mergeRequestSetDraft</c>, whose payload
///         holds the merge request with its draft state, which the writer takes as the confirmation. GitLab marks a draft
///         by the prefix <c>Draft:</c> of the title and changes the title with the draft state, so the writer returns the
///         title of the merge request in the payload.
///     </para>
/// </remarks>
internal sealed class GitLabPullRequestActionWriter(GitLabConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestActionWriter
{
    private const string ProviderName = "GitLab";

    private const string VoteAdvice =
        "Approving and requesting changes need a token with the api scope and an account that may approve the merge request, which is the Developer role or a higher role on GitLab Free.";

    private const string RequestChangesMutation =
        "mutation RequestChanges($projectPath: ID!, $iid: String!) { mergeRequestRequestChanges(input: { projectPath: $projectPath, iid: $iid }) { errors } }";

    private const string RemoveChangeRequestMutation =
        "mutation RemoveChangeRequest($projectPath: ID!, $iid: String!) { mergeRequestDestroyRequestedChanges(input: { projectPath: $projectPath, iid: $iid }) { errors } }";

    private const string SetDraftMutation =
        "mutation SetDraft($projectPath: ID!, $iid: String!, $draft: Boolean!) { mergeRequestSetDraft(input: { projectPath: $projectPath, iid: $iid, draft: $draft }) { mergeRequest { draft title } errors } }";

    private const string DraftAdvice =
        "Publishing and marking as draft need a token with the api scope and an account that may edit the merge request, which is its author or an account with the Developer role or a higher role.";

    private const string MergeAdvice =
        "Merging needs a token with the api scope and an account that may merge into the target branch, which the setting Allowed to merge of a protected branch decides.";

    private const string StateAdvice =
        "Closing and reopening need a token with the api scope and an account that may edit the merge request, which is its author or an account with the Developer role or a higher role.";

    private const string KeepBranchAction = "clear the option Delete source branch of the merge request";

    private const string KeepBranchAdvice =
        "A merge that keeps the source branch first clears the option Delete source branch of the merge request, which needs a token with the api scope and an account that may edit the merge request.";

    private readonly GitLabPullRequestCommentWriter _comments = new(connectionVerifier, httpClientFactory);

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitLab;

    /// <inheritdoc />
    public PullRequestActionCapabilities Capabilities { get; } = new(
        [PullRequestVotes.Approve, PullRequestVotes.RequestChanges, PullRequestVotes.Reset],
        PullRequestActions.All);

    /// <inheritdoc />
    public async Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(vote);
        if (vote.Vote is not (PullRequestVotes.Approve or PullRequestVotes.RequestChanges or PullRequestVotes.Reset))
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, "GitLab has no such vote.");
        }

        var host = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        switch (vote.Vote)
        {
            case PullRequestVotes.Approve:
                await this.ApproveAsync(host, credential, target, vote, ct).ConfigureAwait(false);
                break;
            case PullRequestVotes.RequestChanges:
                await this.MutateAsync(host, credential, target, RequestChangesMutation, "mergeRequestRequestChanges", "request changes", ct)
                    .ConfigureAwait(false);
                break;
            case PullRequestVotes.Reset when vote.CurrentVote == PullRequestVotes.RequestChanges:
                await this.MutateAsync(
                        host, credential, target, RemoveChangeRequestMutation, "mergeRequestDestroyRequestedChanges", "remove the change request", ct)
                    .ConfigureAwait(false);
                break;
            default:
                await this.UnapproveAsync(host, credential, target, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>How long the writer waits before it reads a merge request again that is not yet merged. Tests shorten it.</summary>
    internal TimeSpan MergePollDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the writer reads a merge request again that the merge answer shows as not yet merged.</summary>
    internal int MergePolls { get; set; } = 3;

    /// <inheritdoc />
    public async Task<PullRequestMergeResult> MergeAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestMergeWrite merge,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(merge);
        var host = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        if (!merge.DeleteSourceBranch)
        {
            await this.KeepSourceBranchAsync(host, credential, target, ct).ConfigureAwait(false);
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("sha", merge.HeadSha),
            new("squash", merge.Squash ? "true" : "false"),
            new("should_remove_source_branch", merge.DeleteSourceBranch ? "true" : "false"),
        };
        if (merge.Message is { Length: > 0 } message)
        {
            form.Add(new(merge.Squash ? "squash_commit_message" : "merge_commit_message", message));
        }

        using var response = await this.SendAsync(host, credential, $"{MergeRequestPath(target)}/merge", form, ct, HttpMethod.Put).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw PermissionRefused("merge the merge request", MergeAdvice);
            case HttpStatusCode.Conflict:
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.RevisionChanged, "GitLab reports new commits on the source branch.", providerStatus: 409);
            case HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotAcceptable or HttpStatusCode.UnprocessableEntity:
                var text = await PullRequestWriteFailures.ReadMessageAsync(response, ct).ConfigureAwait(false);
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.MergeBlocked,
                    text is null ? "GitLab cannot merge the merge request now." : $"GitLab cannot merge the merge request now: {text}",
                    providerStatus: status);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "merge the merge request", MergeAdvice);

        // GitLab accepted the merge, so from here a cancellation of the request returns the merge as queued.
        try
        {
            var state = StateOf(await ReadMergeRequestAsync(response, ct).ConfigureAwait(false));
            for (var poll = 0; state != "merged"; poll++)
            {
                if (poll >= this.MergePolls)
                {
                    throw new PullRequestWriteException(
                        PullRequestWriteFailure.Unconfirmed,
                        "GitLab accepted the merge, but the merge request is not merged yet. Check the merge request before you merge again.");
                }

                await Task.Delay(this.MergePollDelay, ct).ConfigureAwait(false);
                state = StateOf(await this.ReadMergeRequestAsync(host, credential, target, ct).ConfigureAwait(false));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PullRequestMergeResult(true);
        }

        return PullRequestMergeResult.Merged;
    }

    /// <inheritdoc />
    public Task CloseAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStateAsync(target, credential, "close", "closed", "close the merge request", ct);

    /// <inheritdoc />
    public Task ReopenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStateAsync(target, credential, "reopen", "opened", "reopen the merge request", ct);

    /// <inheritdoc />
    public async Task<string?> SetDraftAsync(
        PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestDraftWrite draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(draft);
        var action = draft.Draft ? "mark the merge request as a draft" : "mark the merge request as ready";
        var host = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var payload = await this.MutateAsync(host, credential, target, SetDraftMutation, "mergeRequestSetDraft", action, ct, DraftAdvice, draft.Draft)
            .ConfigureAwait(false);
        var confirmed = payload.TryGetProperty("mergeRequest", out var mergeRequest) && mergeRequest.ValueKind == JsonValueKind.Object &&
                        mergeRequest.TryGetProperty("draft", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : (bool?)null;
        if (confirmed != draft.Draft)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitLab did not confirm that it would {action}.");
        }

        return mergeRequest.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null;
    }

    private async Task SetStateAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        string stateEvent,
        string expected,
        string action,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        var host = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await this.SendAsync(host, credential, MergeRequestPath(target), [new("state_event", stateEvent)], ct, HttpMethod.Put)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw PermissionRefused(action, StateAdvice);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, StateAdvice);
        var state = StateOf(await ReadMergeRequestAsync(response, ct).ConfigureAwait(false));
        if (state == expected)
        {
            return;
        }

        throw state is null
            ? new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitLab did not confirm that it would {action}.")
            : new PullRequestWriteException(PullRequestWriteFailure.StateChanged, $"GitLab reports the merge request as {state}, so it did not {action}.");
    }

    // Clears the option "Delete source branch" of the merge request before a merge that keeps the branch. A merge request
    // that shows the option as cleared needs no change; a failed read changes it all the same.
    private async Task KeepSourceBranchAsync(ProviderHostRef host, ProviderWriteCredential credential, PullRequestViewTarget target, CancellationToken ct)
    {
        if (await this.ReadMergeRequestAsync(host, credential, target, ct).ConfigureAwait(false) is { ForceRemoveSourceBranch: false })
        {
            return;
        }

        HttpResponseMessage response;
        try
        {
            response = await this.SendAsync(host, credential, MergeRequestPath(target), [new("remove_source_branch", "false")], ct, HttpMethod.Put)
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception) when (exception.Failure == PullRequestWriteFailure.Unconfirmed)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "GitLab did not confirm that it cleared the option Delete source branch of the merge request, so ProPR did not merge it. Try again.",
                innerException: exception);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw PermissionRefused(KeepBranchAction, KeepBranchAdvice);
            }

            if (status >= 500)
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.Rejected,
                    $"GitLab could not clear the option Delete source branch of the merge request (HTTP {status.ToString(CultureInfo.InvariantCulture)}), so ProPR did not merge it. Try again.",
                    providerStatus: status);
            }

            PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, KeepBranchAction, KeepBranchAdvice);
            // Only an answer that holds the option as false confirms the update; an answer without the field or with a
            // body that cannot be read leaves the option unknown, and GitLab would delete the branch if it stayed set.
            if ((await ReadMergeRequestAsync(response, ct).ConfigureAwait(false))?.ForceRemoveSourceBranch != false)
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.Rejected,
                    "GitLab did not confirm that it cleared the option Delete source branch of the merge request, so ProPR did not merge it. Clear the option in GitLab, or merge with the deletion of the source branch.",
                    providerStatus: status);
            }
        }
    }

    // The merge request as the personal token reads it; null when the read fails.
    private async Task<MergeRequestState?> ReadMergeRequestAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        try
        {
            using var response = await PullRequestWriteFailures.SendAsync(
                    async () =>
                    {
                        using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                            GitLabConnectionVerifier.BuildApiUri(host, MergeRequestPath(target)), credential.Token);
                        return await httpClientFactory.CreateClient(GitLabCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                    },
                    ProviderName,
                    ct)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await ReadMergeRequestAsync(response, ct).ConfigureAwait(false) : null;
        }
        catch (PullRequestWriteException)
        {
            return null;
        }
    }

    private static async Task<MergeRequestState?> ReadMergeRequestAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<MergeRequestState>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The state of a merge request in lower case; a merge request that ProPR could not read counts as not yet merged.
    private static string? StateOf(MergeRequestState? mergeRequest) => mergeRequest?.State?.Trim().ToLowerInvariant();

    private async Task ApproveAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        PullRequestViewTarget target,
        PullRequestVoteWrite vote,
        CancellationToken ct)
    {
        KeyValuePair<string, string>[] form = vote.HeadSha is { Length: > 0 } head ? [new("sha", head)] : [];
        using var response = await this.SendAsync(host, credential, $"{MergeRequestPath(target)}/approve", form, ct).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized when vote.IsAuthor:
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.OwnPullRequest, "This GitLab project does not let authors approve their own merge requests.", providerStatus: 401);
            case HttpStatusCode.Unauthorized:
                throw PermissionRefused("approve the merge request");
            case HttpStatusCode.Conflict:
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.RevisionChanged, "GitLab reports changes after the commit that you approved.", providerStatus: 409);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "approve the merge request", VoteAdvice);
    }

    private async Task UnapproveAsync(ProviderHostRef host, ProviderWriteCredential credential, PullRequestViewTarget target, CancellationToken ct)
    {
        using var response = await this.SendAsync(host, credential, $"{MergeRequestPath(target)}/unapprove", [], ct).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw PermissionRefused("revoke the approval");
            case HttpStatusCode.NotFound:
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.StateChanged, "GitLab holds no approval of your account on this merge request.", providerStatus: 404);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "revoke the approval", VoteAdvice);
    }

    // Sends a GraphQL mutation on the merge request with the personal token and returns its payload. The draft state, when
    // given, goes into the variable draft.
    private async Task<JsonElement> MutateAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        PullRequestViewTarget target,
        string mutation,
        string field,
        string action,
        CancellationToken ct,
        string advice = VoteAdvice,
        bool? draft = null)
    {
        var projectPath = await this.ProjectPathAsync(host, credential, target, ct).ConfigureAwait(false);
        var iid = target.Number.ToString(CultureInfo.InvariantCulture);
        var variables = draft is { } value ? (object)new { projectPath, iid, draft = value } : new { projectPath, iid };
        using var response = await PullRequestWriteFailures.SendAsync(
                async () =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUri(host));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
                    request.Content = JsonContent.Create(new { query = mutation, variables });
                    return await httpClientFactory.CreateClient(GitLabCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                },
                ProviderName,
                ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw PermissionRefused(action, advice);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, advice);
        GraphQlResponse? answer;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<GraphQlResponse>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            answer = null;
        }

        var messages = answer?.Errors?.Select(error => error.Message ?? string.Empty).ToList() ?? [];
        if (messages.Any(message => message.Contains("doesn't exist on type", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, $"This GitLab version has no API to {action}. Do it in GitLab.");
        }

        if (messages.Any(message => message.Contains("permission", StringComparison.OrdinalIgnoreCase)))
        {
            throw PermissionRefused(action, advice);
        }

        if (messages.Count > 0)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, $"GitLab refused to {action}.");
        }

        if (answer?.Data is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty(field, out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitLab did not confirm that it would {action}.");
        }

        // A payload confirms the mutation through its errors array, which is empty when GitLab applied it.
        if (!payload.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitLab did not confirm that it would {action}.");
        }

        if (errors.GetArrayLength() > 0)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, $"GitLab refused to {action}.");
        }

        return payload;
    }

    // The GraphQL mutations take the full path of the project. A target that names the project by its numeric id gets
    // the path from the project endpoint.
    private async Task<string> ProjectPathAsync(ProviderHostRef host, ProviderWriteCredential credential, PullRequestViewTarget target, CancellationToken ct)
    {
        var projectId = target.RepositoryId.Trim();
        if (projectId.Contains('/', StringComparison.Ordinal))
        {
            return projectId;
        }

        using var response = await PullRequestWriteFailures.SendAsync(
                async () =>
                {
                    using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                        GitLabConnectionVerifier.BuildApiUri(host, $"/projects/{Uri.EscapeDataString(projectId)}"), credential.Token);
                    return await httpClientFactory.CreateClient(GitLabCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                },
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "read the project", VoteAdvice);
        ProjectResponse? project;
        try
        {
            project = await response.Content.ReadFromJsonAsync<ProjectResponse>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            project = null;
        }

        return project?.PathWithNamespace is { Length: > 0 } path
            ? path
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "GitLab returned no path for the project of the merge request.");
    }

    private Task<HttpResponseMessage> SendAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        string path,
        IEnumerable<KeyValuePair<string, string>> form,
        CancellationToken ct,
        HttpMethod? method = null) =>
        PullRequestWriteFailures.SendAsync(
            async () =>
            {
                using var request = GitLabConnectionVerifier.CreateAuthenticatedRequest(
                    GitLabConnectionVerifier.BuildApiUri(host, path), credential.Token, method ?? HttpMethod.Post);
                request.Content = new FormUrlEncodedContent(form);
                return await httpClientFactory.CreateClient(GitLabCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
            },
            ProviderName,
            ct);

    private static PullRequestWriteException PermissionRefused(string action, string advice = VoteAdvice) =>
        new(PullRequestWriteFailure.TokenPermission, $"GitLab refused to {action} with your token (HTTP 401). {advice}", providerStatus: 401);

    private static string MergeRequestPath(PullRequestViewTarget target) =>
        $"/projects/{Uri.EscapeDataString(target.RepositoryId.Trim())}/merge_requests/{target.Number.ToString(CultureInfo.InvariantCulture)}";

    // The GraphQL endpoint at the root of the host, next to the REST API.
    private static Uri GraphQlUri(ProviderHostRef host)
    {
        var baseUri = new Uri(host.HostBaseUrl);
        return new UriBuilder(baseUri) { Path = $"{baseUri.AbsolutePath.TrimEnd('/')}/api/graphql", Query = string.Empty }.Uri;
    }

    private sealed record GraphQlResponse(
        [property: JsonPropertyName("data")] JsonElement? Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<GraphQlError>? Errors);

    private sealed record GraphQlError(
        [property: JsonPropertyName("message")]
        string? Message);

    private sealed record ProjectResponse(
        [property: JsonPropertyName("path_with_namespace")]
        string? PathWithNamespace);

    private sealed record MergeRequestState(
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("force_remove_source_branch")]
        bool? ForceRemoveSourceBranch);
}
