// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

/// <summary>
///     Casts the votes of a user on a GitHub pull request, merges, closes and reopens it, marks it as ready for review and
///     converts it to a draft, with the user's personal token.
/// </summary>
/// <remarks>
///     <para>
///         A vote is a submitted review with the event <c>APPROVE</c> or <c>REQUEST_CHANGES</c>, attached to the head commit
///         that the user saw through <c>commit_id</c>. GitHub requires a text for a change request. GitHub deletes only
///         pending reviews, and a dismissal needs a message and, on a protected branch, an administrator, so ProPR offers
///         no reset.
///     </para>
///     <para>
///         A merge goes to the synchronous merge endpoint with the head commit that the user saw in <c>sha</c>; GitHub
///         answers 409 when the head moved, and 405 when a rule, a review, a check or a conflict blocks the merge or the
///         repository does not allow the method. The first line of the message becomes the title of the merge commit and
///         the rest its message. GitHub deletes the source branch only when the repository setting
///         <c>delete_branch_on_merge</c> is on, so the writer deletes the branch itself after the merge when the user asked
///         for it. The name of the branch comes from the readiness that ProPR read with the connection before the merge, so
///         the deletion needs no read of the pull request with the personal token.
///     </para>
///     <para>
///         GitHub has no deletion of a branch that checks its commit, and a push can arrive between the merge and the
///         deletion. The writer therefore reads the branch first and deletes it only when it still points at the merged
///         head; otherwise the branch stays with a note. GitHub answers 422 for a branch that no longer exists and for a
///         deletion that it refuses, such as of a protected branch, so after a 422 the writer reads the branch again and
///         reports no note only when the branch is gone. A failed deletion, and a cancellation of the request after the
///         merge, leave the merge a success with a note.
///     </para>
///     <para>
///         A close and a reopening update the state of the pull request to <c>closed</c> or <c>open</c>, and the answer
///         holds the pull request with its new state. GitHub answers 422 when the state cannot change, for example for a
///         merged pull request or a pull request whose head repository was deleted, and names the reason in the errors of
///         the answer.
///     </para>
///     <para>
///         GitHub changes the draft state only through the GraphQL mutations <c>markPullRequestReadyForReview</c> and
///         <c>convertPullRequestToDraft</c>, which address the pull request by its node id. The node id comes from the
///         readiness that ProPR read with the connection. GitHub answers a refused mutation with 200 and an entry in the
///         errors of the answer, so the writer takes <c>isDraft</c> of the pull request in the answer as the confirmation.
///         The draft state does not change the title, and the writer returns the title of the answer.
///     </para>
/// </remarks>
internal sealed class GitHubPullRequestActionWriter(GitHubConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestActionWriter
{
    private const string ProviderName = "GitHub";

    private const string VoteAdvice =
        "Approving and requesting changes need a token with Pull requests read and write on the repository, or the repo scope on a classic token.";

    private const string MergeAdvice =
        "Merging needs a token with Contents read and write on the repository, or the repo scope on a classic token, and an account that may merge into the target branch.";

    private const string StateAdvice =
        "Closing and reopening need a token with Pull requests read and write on the repository, or the repo scope on a classic token.";

    private const string DraftAdvice =
        "Publishing and converting to a draft need a token with Pull requests read and write on the repository, or the repo scope on a classic token.";

    private const string ReadyMutation =
        "mutation MarkReady($id: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $id }) { pullRequest { isDraft title } } }";

    private const string DraftMutation =
        "mutation ConvertToDraft($id: ID!) { convertPullRequestToDraft(input: { pullRequestId: $id }) { pullRequest { isDraft title } } }";

    private readonly GitHubPullRequestCommentWriter _comments = new(connectionVerifier, httpClientFactory);

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.GitHub;

    /// <inheritdoc />
    public PullRequestActionCapabilities Capabilities { get; } = new([PullRequestVotes.Approve, PullRequestVotes.RequestChanges], PullRequestActions.All);

    /// <inheritdoc />
    public async Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vote);
        var reviewEvent = vote.Vote switch
        {
            PullRequestVotes.Approve => "APPROVE",
            PullRequestVotes.RequestChanges => "REQUEST_CHANGES",
            _ => throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, "GitHub has no such vote."),
        };
        var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                async () =>
                {
                    using var request = await session.Personal.CreateAuthenticatedRequestAsync(
                            GitHubConnectionVerifier.BuildApiUri(
                                session.Host, $"/repos/{session.RepositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}/reviews"),
                            HttpMethod.Post,
                            ct)
                        .ConfigureAwait(false);
                    request.Content = JsonContent.Create(new Review(reviewEvent, vote.Text, vote.HeadSha));
                    return await httpClientFactory.CreateClient(GitHubCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                },
                ProviderName,
                ct)
            .ConfigureAwait(false);

        // GitHub answers a review of the author with 422 and an error such as "Can not approve your own pull request".
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity &&
            (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Contains("your own pull request", StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.OwnPullRequest, "GitHub does not let authors review their own pull requests.", providerStatus: 422);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "submit the review", VoteAdvice);
    }

    /// <inheritdoc />
    public async Task<PullRequestMergeResult> MergeAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestMergeWrite merge,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(merge);
        var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var mergePath = $"/repos/{session.RepositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}/merge";
        var (title, message) = SplitMessage(merge.Message);
        using (var response = await this.SendAsync(session, HttpMethod.Put, mergePath, new Merge(merge.HeadSha, merge.Strategy, title, message), ct)
                   .ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                await ThrowMergeRefusedAsync(response, ct).ConfigureAwait(false);
            }
        }

        if (!merge.DeleteSourceBranch || merge.RepositoryDeletesSourceBranch)
        {
            return PullRequestMergeResult.Merged;
        }

        if (merge.SourceBranch is not { Length: > 0 } branch)
        {
            return new PullRequestMergeResult(
                false, "GitHub merged the pull request, but ProPR did not know its source branch, so the branch was not deleted.");
        }

        try
        {
            return new PullRequestMergeResult(false, await this.DeleteSourceBranchAsync(session, branch, merge.HeadSha, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PullRequestMergeResult(
                false, $"GitHub merged the pull request, but the request ended before ProPR confirmed the deletion of the branch {branch}.");
        }
    }

    /// <inheritdoc />
    public Task CloseAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStateAsync(target, credential, "closed", "close the pull request", ct);

    /// <inheritdoc />
    public Task ReopenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStateAsync(target, credential, "open", "reopen the pull request", ct);

    /// <inheritdoc />
    public async Task<string?> SetDraftAsync(
        PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestDraftWrite draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(draft);
        var (mutation, field, action) = draft.Draft
            ? (DraftMutation, "convertPullRequestToDraft", "convert the pull request to a draft")
            : (ReadyMutation, "markPullRequestReadyForReview", "publish the pull request");
        if (draft.NodeId is not { Length: > 0 } nodeId)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Unavailable, $"ProPR did not read the node id of the pull request from GitHub, so it cannot {action}.");
        }

        var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                async () =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, GitHubConnectionVerifier.BuildGraphQlUri(session.Host))
                    {
                        Content = JsonContent.Create(new { query = mutation, variables = new { id = nodeId } }),
                    };
                    await session.Personal.AuthorizeRequestAsync(request, ct).ConfigureAwait(false);
                    return await httpClientFactory.CreateClient(GitHubCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                },
                ProviderName,
                ct)
            .ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, DraftAdvice);
        MutationAnswer? answer;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<MutationAnswer>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            answer = null;
        }

        if (answer?.Errors is { Count: > 0 } errors)
        {
            throw MutationRefused(errors, action);
        }

        var pullRequest = PullRequestOf(answer?.Data, field);
        if (IsDraftOf(pullRequest) != draft.Draft)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitHub did not confirm that it would {action}.");
        }

        return pullRequest is { } answered && answered.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
            ? title.GetString()
            : null;
    }

    // GitHub names the kind of a refused mutation in the type of the error and refuses a draft in a repository without
    // drafts with a message.
    private static PullRequestWriteException MutationRefused(IReadOnlyList<GraphQlError> errors, string action)
    {
        bool HasType(string type) => errors.Any(error => string.Equals(error.Type, type, StringComparison.OrdinalIgnoreCase));
        if (HasType("RATE_LIMITED"))
        {
            return new PullRequestWriteException(PullRequestWriteFailure.Throttled, "GitHub limited the requests of the token's account.");
        }

        if (HasType("FORBIDDEN"))
        {
            return new PullRequestWriteException(PullRequestWriteFailure.TokenPermission, $"GitHub refused to {action} with your token. {DraftAdvice}");
        }

        if (errors.Any(error => error.Message?.Contains("not supported", StringComparison.OrdinalIgnoreCase) == true))
        {
            return new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, "GitHub offers no drafts in this repository.");
        }

        return HasType("NOT_FOUND")
            ? new PullRequestWriteException(PullRequestWriteFailure.NotFound, "GitHub did not find the pull request.")
            : new PullRequestWriteException(PullRequestWriteFailure.Rejected, $"GitHub refused to {action}.");
    }

    // The pull request in the payload of a draft mutation, or null when the answer holds none.
    private static JsonElement? PullRequestOf(JsonElement? data, string field) =>
        data is { ValueKind: JsonValueKind.Object } root &&
        root.TryGetProperty(field, out var payload) && payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("pullRequest", out var pullRequest) && pullRequest.ValueKind == JsonValueKind.Object
            ? pullRequest
            : null;

    // The draft state of the pull request in the payload of a draft mutation, or null when the answer does not show it.
    private static bool? IsDraftOf(JsonElement? pullRequest) =>
        pullRequest is { } answered &&
        answered.TryGetProperty("isDraft", out var isDraft) && isDraft.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? isDraft.GetBoolean()
            : null;

    private async Task SetStateAsync(PullRequestViewTarget target, ProviderWriteCredential credential, string state, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await this.SendAsync(
                session, HttpMethod.Patch, $"/repos/{session.RepositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}",
                new StateUpdate(state), ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var reason = await ReadValidationMessageAsync(response, ct).ConfigureAwait(false);
            throw new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged,
                reason is null ? $"GitHub refused to {action}." : $"GitHub refused to {action}: {reason}",
                providerStatus: 422);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, StateAdvice);
        PullRequestStateAnswer? answer;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<PullRequestStateAnswer>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            answer = null;
        }

        if (answer?.Merged == true)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.StateChanged, "GitHub reports the pull request as merged.");
        }

        if (!string.Equals(answer?.State, state, StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"GitHub did not confirm that it would {action}.");
        }
    }

    // GitHub names the reason of a failed validation in the messages of its errors; the message of the answer is usually
    // "Validation Failed".
    private static async Task<string?> ReadValidationMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var reasons = root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                ? errors.EnumerateArray()
                    .Select(error => error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) &&
                                     message.ValueKind == JsonValueKind.String
                        ? message.GetString()?.Trim()
                        : null)
                    .OfType<string>()
                    .Where(message => message.Length > 0)
                    .ToList()
                : [];
            var text = reasons.Count > 0
                ? string.Join(" ", reasons)
                : root.TryGetProperty("message", out var summary) && summary.ValueKind == JsonValueKind.String
                    ? summary.GetString()?.Trim()
                    : null;
            return string.IsNullOrEmpty(text) ? null : text.Length <= 500 ? text : text[..500] + "…";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // GitHub answers 405 for every reason that blocks the merge and names the reason in its message. A message about the
    // merge methods of the repository refuses the strategy, and a message about a draft refuses the state.
    private static async Task ThrowMergeRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.MethodNotAllowed or HttpStatusCode.UnprocessableEntity:
                var text = await PullRequestWriteFailures.ReadMessageAsync(response, ct).ConfigureAwait(false);
                if (text is not null && text.Contains("not allowed on this repository", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PullRequestWriteException(
                        PullRequestWriteFailure.StrategyNotAllowed, $"GitHub refused the merge method: {text}", providerStatus: status);
                }

                if (text is not null && text.Contains("draft", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PullRequestWriteException(
                        PullRequestWriteFailure.StateChanged, "GitHub does not merge a draft pull request. Mark it as ready for review first.",
                        providerStatus: status);
                }

                throw new PullRequestWriteException(
                    PullRequestWriteFailure.MergeBlocked,
                    text is null ? "GitHub refused the merge." : $"GitHub refused the merge: {text}",
                    providerStatus: status);
            case HttpStatusCode.Conflict:
                var conflict = await PullRequestWriteFailures.ReadMessageAsync(response, ct).ConfigureAwait(false);
                if (conflict is not null && conflict.Contains("Base branch", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PullRequestWriteException(
                        PullRequestWriteFailure.Rejected, "GitHub reports a change of the target branch during the merge. Try the merge again.",
                        providerStatus: status);
                }

                throw new PullRequestWriteException(
                    PullRequestWriteFailure.RevisionChanged, "GitHub reports new commits on the source branch.", providerStatus: status);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "merge the pull request", MergeAdvice);
    }

    // Deletes the source branch of a merged pull request when it still points at the merged head, and returns a note when
    // the branch stays.
    private async Task<string?> DeleteSourceBranchAsync(
        GitHubPullRequestCommentWriter.Session session,
        string branch,
        string mergedHead,
        CancellationToken ct)
    {
        var escaped = string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));
        var before = await this.ReadBranchAsync(session, escaped, ct).ConfigureAwait(false);
        if (before.Exists is null)
        {
            return $"GitHub merged the pull request, but ProPR could not read the branch {branch}, so it did not delete it.";
        }

        if (before.Exists == false)
        {
            return null;
        }

        if (!string.Equals(before.Sha, mergedHead, StringComparison.OrdinalIgnoreCase))
        {
            return $"GitHub merged the pull request. The branch {branch} received commits after the merged head, so ProPR did not delete it.";
        }

        int status;
        try
        {
            using var deleted = await this.SendAsync(session, HttpMethod.Delete, $"/repos/{session.RepositoryPath}/git/refs/heads/{escaped}", null, ct)
                .ConfigureAwait(false);
            if (deleted.IsSuccessStatusCode)
            {
                return null;
            }

            status = (int)deleted.StatusCode;
        }
        catch (PullRequestWriteException)
        {
            return $"GitHub merged the pull request, but ProPR received no answer to the deletion of the branch {branch}.";
        }

        if (status == (int)HttpStatusCode.UnprocessableEntity &&
            (await this.ReadBranchAsync(session, escaped, ct).ConfigureAwait(false)).Exists == false)
        {
            return null;
        }

        return $"GitHub merged the pull request but did not delete the branch {branch} (HTTP {status.ToString(CultureInfo.InvariantCulture)}).";
    }

    // The commit of a branch of the repository: Exists is false when GitHub does not know the branch and null when the
    // read failed.
    private async Task<(bool? Exists, string? Sha)> ReadBranchAsync(GitHubPullRequestCommentWriter.Session session, string escapedBranch, CancellationToken ct)
    {
        try
        {
            using var read = await this.SendAsync(session, HttpMethod.Get, $"/repos/{session.RepositoryPath}/git/ref/heads/{escapedBranch}", null, ct)
                .ConfigureAwait(false);
            if (read.StatusCode == HttpStatusCode.NotFound)
            {
                return (false, null);
            }

            if (!read.IsSuccessStatusCode)
            {
                return (null, null);
            }

            return (await read.Content.ReadFromJsonAsync<GitReference>(ct).ConfigureAwait(false))?.Object?.Sha is { Length: > 0 } sha
                ? (true, sha)
                : (null, null);
        }
        catch (Exception exception) when (exception is PullRequestWriteException or JsonException)
        {
            return (null, null);
        }
    }

    private Task<HttpResponseMessage> SendAsync(
        GitHubPullRequestCommentWriter.Session session, HttpMethod method, string path, object? body, CancellationToken ct) =>
        PullRequestWriteFailures.SendAsync(
            async () =>
            {
                using var request = await session.Personal.CreateAuthenticatedRequestAsync(GitHubConnectionVerifier.BuildApiUri(session.Host, path), method, ct)
                    .ConfigureAwait(false);
                if (body is not null)
                {
                    request.Content = JsonContent.Create(body, body.GetType());
                }

                return await httpClientFactory.CreateClient(GitHubCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
            },
            ProviderName,
            ct);

    // GitHub takes the title and the message of the merge commit apart: the first line is the title.
    private static (string? Title, string? Message) SplitMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var lines = text.Trim().Split('\n', 2);
        var rest = lines.Length > 1 ? lines[1].Trim() : null;
        return (lines[0].Trim(), string.IsNullOrEmpty(rest) ? null : rest);
    }

    private sealed record Merge(
        [property: JsonPropertyName("sha")] string Sha,
        [property: JsonPropertyName("merge_method")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? MergeMethod,
        [property: JsonPropertyName("commit_title")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitTitle,
        [property: JsonPropertyName("commit_message")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitMessage);

    private sealed record StateUpdate([property: JsonPropertyName("state")] string State);

    private sealed record PullRequestStateAnswer(
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("merged")] bool? Merged);

    private sealed record MutationAnswer(
        [property: JsonPropertyName("data")] JsonElement? Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<GraphQlError>? Errors);

    private sealed record GraphQlError(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("message")]
        string? Message);

    private sealed record GitReference([property: JsonPropertyName("object")] GitObject? Object);

    private sealed record GitObject([property: JsonPropertyName("sha")] string? Sha);

    private sealed record Review(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("body")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Body,
        [property: JsonPropertyName("commit_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitId);
}
