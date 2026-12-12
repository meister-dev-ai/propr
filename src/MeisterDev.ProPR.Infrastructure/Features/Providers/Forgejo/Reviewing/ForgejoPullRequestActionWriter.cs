// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>
///     Casts the votes of a user on a Forgejo pull request, merges, closes and reopens it, marks it as ready and as a draft,
///     with the user's personal token.
/// </summary>
/// <remarks>
///     <para>
///         A vote is a review with the event <c>APPROVED</c> or <c>REQUEST_CHANGES</c> at the head commit that the user
///         saw. Forgejo accepts an older commit and stores the review as stale, so the head check of ProPR before the write
///         is the guard against a push. Forgejo requires a text for a change request and refuses every vote of the author
///         with 422. Forgejo withdraws a vote only by deleting the review, which also deletes its comments on lines, so
///         ProPR offers no reset.
///     </para>
///     <para>
///         A merge sends the merge style in <c>Do</c>, the head commit that the user saw in <c>head_commit_id</c>, and
///         <c>delete_branch_after_merge</c> in every request, because the API does not apply the default of the
///         repository. Forgejo answers 409 "head out of date" when the head moved, 409 with the output of Git for conflicts,
///         and 405 when a branch protection, the work in progress state or the merge style blocks the merge. Forgejo
///         deletes the source branch after the merge in the same request and answers 403, 404 or 500 when that deletion
///         fails, so the writer reads the pull request again. It reports the merge as a merge of the user, with a note on
///         the branch, only when the pull request is merged by the account of the token. A pull request that another
///         account merged in the meantime is a changed state. When the read fails after a 403 or 404, the writer cannot
///         tell a refused merge from a failed deletion and reports the merge as unconfirmed.
///     </para>
///     <para>
///         A close and a reopening update the state of the pull request to <c>closed</c> or <c>open</c>, and the answer
///         holds the pull request with its new state. Forgejo answers 412 for a merged pull request and for a close that
///         open dependencies prevent, 409 for a reopening that another open pull request of the same branches prevents,
///         and 403 when the account neither wrote the pull request nor may write pull requests of the repository.
///     </para>
///     <para>
///         Forgejo has no draft state of its own: it treats a pull request as a draft while its title starts with one of
///         the prefixes that the instance configures, <c>WIP:</c> and <c>[WIP]</c> by default, compared without case.
///         Marking as ready removes these two prefixes from the start of the title, and marking as a draft puts
///         <c>WIP: </c> before it. A draft whose title starts with neither prefix carries a prefix that the instance
///         configured, which ProPR cannot read, so the writer refuses to mark it as ready. The answer of the change holds
///         the pull request with its draft state and its new title, which the writer returns. When the answer shows the
///         old draft state, the instance does not take the title as the writer expected, so the writer changes the title
///         back and refuses the action.
///     </para>
/// </remarks>
internal sealed partial class ForgejoPullRequestActionWriter(ForgejoConnectionVerifier connectionVerifier, IHttpClientFactory httpClientFactory)
    : IPullRequestActionWriter
{
    private const string ProviderName = "Forgejo";

    private const string VoteAdvice =
        "Approving and requesting changes need a token with the scope write:repository and an account that can review in the repository.";

    private const string MergeAdvice =
        "Merging needs a token with the scope write:repository and an account with write access to the code, or a place on the merge whitelist of a protected branch.";

    private const string StateAdvice =
        "Closing and reopening need a token with the scope write:repository and an account that wrote the pull request or may write pull requests of the repository.";

    private const string DraftAdvice =
        "Publishing and marking as draft change the title of the pull request, which needs a token with the scope write:repository and an account that wrote the pull request or may write pull requests of the repository.";

    private const string DraftPrefix = "WIP: ";

    private const string UnknownPrefix = "Publish this draft in Forgejo, because the instance uses a title prefix that ProPR does not know.";

    private readonly ForgejoPullRequestCommentWriter _comments = new(connectionVerifier, httpClientFactory);

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.Forgejo;

    /// <inheritdoc />
    public PullRequestActionCapabilities Capabilities { get; } = new([PullRequestVotes.Approve, PullRequestVotes.RequestChanges], PullRequestActions.All);

    /// <inheritdoc />
    public async Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vote);
        var reviewEvent = vote.Vote switch
        {
            PullRequestVotes.Approve => "APPROVED",
            PullRequestVotes.RequestChanges => "REQUEST_CHANGES",
            _ => throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, "Forgejo has no such vote."),
        };
        var (host, repositoryPath) = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await PullRequestWriteFailures.SendAsync(
                async () =>
                {
                    using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                        ForgejoConnectionVerifier.BuildApiUri(
                            host, $"/repos/{repositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}/reviews"),
                        credential.Token,
                        HttpMethod.Post);
                    request.Content = JsonContent.Create(new Review(reviewEvent, vote.Text, vote.HeadSha));
                    return await httpClientFactory.CreateClient(ForgejoCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                },
                ProviderName,
                ct)
            .ConfigureAwait(false);

        // Forgejo 17 answers a vote of the author with 422 "approve your own pull is not allowed" or "reject your own
        // pull is not allowed".
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity &&
            (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Contains("your own pull", StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.OwnPullRequest, "Forgejo does not let authors approve or reject their own pull requests.", providerStatus: 422);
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
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(merge);
        var (host, repositoryPath, account) = await this._comments.OpenSessionAsync(target, credential, ct).ConfigureAwait(false);
        var pullRequestPath = $"/repos/{repositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}";
        var (title, message) = SplitMessage(merge.Message);
        using var response = await this.SendAsync(
                host,
                credential,
                HttpMethod.Post,
                $"{pullRequestPath}/merge",
                new Merge(merge.Strategy ?? "merge", merge.HeadSha, title, message, merge.DeleteSourceBranch),
                ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return PullRequestMergeResult.Merged;
        }

        var status = (int)response.StatusCode;
        if (merge.DeleteSourceBranch && status is 403 or 404 or 500)
        {
            var after = await this.ReadMergedAsync(host, credential, pullRequestPath, ct).ConfigureAwait(false);
            if (after is { Merged: true })
            {
                return MergedAfterAFailedDeletion(after, account, status);
            }

            if (after is null && status is 403 or 404)
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.Unconfirmed,
                    $"Forgejo answered the merge with HTTP {status.ToString(CultureInfo.InvariantCulture)}, and ProPR could not read the pull request afterwards to tell a refused merge from a failed deletion of the branch.",
                    providerStatus: status);
            }
        }

        await ThrowMergeRefusedAsync(response, ct).ConfigureAwait(false);
        return PullRequestMergeResult.Merged;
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
        var title = draft.Draft ? DraftPrefix + draft.Title.Trim() : Published(draft.Title);
        var action = draft.Draft ? "mark the pull request as a draft" : "mark the pull request as ready";
        var (host, repositoryPath) = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var path = $"/repos/{repositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}";
        var answer = await this.SetTitleAsync(host, credential, path, title, action, ct).ConfigureAwait(false);
        // Someone can merge or close the pull request between the check of its state and the change of the title, and
        // Forgejo changes the title of such a pull request as well, so ProPR changes it back.
        var ended = answer?.Merged == true ? "merged" : string.Equals(answer?.State, "closed", StringComparison.OrdinalIgnoreCase) ? "closed" : null;
        if (ended is not null)
        {
            var message = $"Forgejo reports the pull request as {ended}.";
            try
            {
                await this.SetTitleAsync(host, credential, path, draft.Title, "change the title back", ct).ConfigureAwait(false);
            }
            catch (PullRequestWriteException)
            {
                message =
                    $"Forgejo reports the pull request as {ended}, and ProPR could not change the title back to \"{draft.Title}\". Change the title in Forgejo.";
            }

            throw new PullRequestWriteException(PullRequestWriteFailure.StateChanged, message);
        }

        if (answer?.Draft is not { } isDraft)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"Forgejo did not confirm that it would {action}.");
        }

        if (isDraft == draft.Draft)
        {
            return answer.Title;
        }

        var refusal = draft.Draft
            ? "Convert this pull request to a draft in Forgejo, because the instance does not take the title prefix WIP: as a draft."
            : UnknownPrefix;
        try
        {
            await this.SetTitleAsync(host, credential, path, draft.Title, "change the title back", ct).ConfigureAwait(false);
        }
        catch (PullRequestWriteException)
        {
            refusal = draft.Draft
                ? $"Forgejo does not take the title prefix WIP: as a draft, and ProPR could not change the title back to \"{draft.Title}\". Change the title in Forgejo."
                : $"Forgejo still treats the pull request as a draft, and ProPR could not change the title back to \"{draft.Title}\". Change the title in Forgejo.";
        }

        throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, refusal);
    }

    // The title of a draft without its leading prefixes WIP: and [WIP], compared without case. A draft without these
    // prefixes carries a prefix that ProPR does not know.
    private static string Published(string title)
    {
        var prefixes = DraftPrefixes().Match(title);
        if (!prefixes.Success)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, UnknownPrefix);
        }

        var published = title[prefixes.Length..].Trim();
        return published.Length > 0
            ? published
            : throw new PullRequestWriteException(
                PullRequestWriteFailure.ActionUnsupported, "Publish this draft in Forgejo, because its title holds no text after the prefix.");
    }

    // Changes the title of the pull request and returns the pull request of the answer, or null when the answer holds none.
    private async Task<PullRequestState?> SetTitleAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        string path,
        string title,
        string action,
        CancellationToken ct)
    {
        using var response = await this.SendAsync(host, credential, HttpMethod.Patch, path, new TitleUpdate(title), ct).ConfigureAwait(false);
        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, DraftAdvice);
        try
        {
            return await response.Content.ReadFromJsonAsync<PullRequestState>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SetStateAsync(PullRequestViewTarget target, ProviderWriteCredential credential, string state, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (host, repositoryPath) = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        using var response = await this.SendAsync(
                host,
                credential,
                HttpMethod.Patch,
                $"/repos/{repositoryPath}/pulls/{target.Number.ToString(CultureInfo.InvariantCulture)}",
                new StateUpdate(state),
                ct)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            var text = MessageOf(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var status = (int)response.StatusCode;
            throw text switch
            {
                not null when text.Contains("merged", StringComparison.OrdinalIgnoreCase) => new PullRequestWriteException(
                    PullRequestWriteFailure.StateChanged, "Forgejo does not change the state of a merged pull request.", providerStatus: status),
                not null => new PullRequestWriteException(PullRequestWriteFailure.StateChanged, $"Forgejo refused to {action}: {text}", providerStatus: status),
                _ => new PullRequestWriteException(PullRequestWriteFailure.StateChanged, $"Forgejo refused to {action}.", providerStatus: status),
            };
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, action, StateAdvice);
        PullRequestState? answer;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<PullRequestState>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            answer = null;
        }

        if (answer?.Merged == true)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.StateChanged, "Forgejo reports the pull request as merged.");
        }

        if (!string.Equals(answer?.State, state, StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"Forgejo did not confirm that it would {action}.");
        }
    }

    // A pull request that is merged after a merge answer with an error of the branch deletion. The merge counts as the
    // merge of this request only when Forgejo names the account of the token as the account that merged it.
    private static PullRequestMergeResult MergedAfterAFailedDeletion(PullRequestState merged, string account, int status)
    {
        var mergedBy = merged.MergedBy?.Login?.Trim();
        if (string.IsNullOrEmpty(mergedBy))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Unconfirmed,
                "Forgejo shows the pull request as merged but does not name the account that merged it, so ProPR cannot tell whether your merge carried it out.",
                providerStatus: status);
        }

        if (!string.Equals(mergedBy, account.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged, $"The account {mergedBy} merged the pull request in Forgejo in the meantime.", providerStatus: status);
        }

        var branch = merged.Head?.Ref is { Length: > 0 } name ? $"the branch {name}" : "the source branch";
        return new PullRequestMergeResult(
            false, $"Forgejo merged the pull request but did not delete {branch} (HTTP {status.ToString(CultureInfo.InvariantCulture)}).");
    }

    // Forgejo names the reason of a refused merge in the message of its answer.
    private static async Task ThrowMergeRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var text = MessageOf(body);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                throw text switch
                {
                    not null when text.Contains("head out of date", StringComparison.OrdinalIgnoreCase) => new PullRequestWriteException(
                        PullRequestWriteFailure.RevisionChanged, "Forgejo reports new commits on the source branch.", providerStatus: status),
                    not null when text.Contains("push out of date", StringComparison.OrdinalIgnoreCase) => new PullRequestWriteException(
                        PullRequestWriteFailure.Rejected, "Forgejo reports a change of the target branch during the merge. Try the merge again.",
                        providerStatus: status),
                    not null when text.Contains("PushRejected", StringComparison.OrdinalIgnoreCase) => new PullRequestWriteException(
                        PullRequestWriteFailure.MergeBlocked, $"Forgejo refused the merge: {text}", providerStatus: status),
                    _ => new PullRequestWriteException(
                        PullRequestWriteFailure.MergeConflict,
                        "Forgejo reports conflicts between the source and the target branch. Resolve them before you merge.",
                        providerStatus: status),
                };
            }

            if (text is null)
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.StateChanged, "Forgejo reports the pull request as already merged.", providerStatus: status);
            }

            if (text.Contains("User not allowed to merge", StringComparison.OrdinalIgnoreCase))
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.TokenPermission, $"Forgejo refused to merge the pull request with your token. {MergeAdvice}",
                    providerStatus: status);
            }

            if (text.Contains("work in progress", StringComparison.OrdinalIgnoreCase))
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.StateChanged, "Forgejo does not merge a work in progress pull request. Mark it as ready first.",
                    providerStatus: status);
            }

            if (text.Contains("merge style", StringComparison.OrdinalIgnoreCase))
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.StrategyNotAllowed, $"Forgejo refused the merge style: {text}", providerStatus: status);
            }

            var reason = DisallowedReason().Match(text) is { Success: true } match ? match.Groups["reason"].Value.Trim() : text;
            throw new PullRequestWriteException(PullRequestWriteFailure.MergeBlocked, $"Forgejo refused the merge: {reason}", providerStatus: status);
        }

        PullRequestWriteFailures.ThrowIfFailed(response, ProviderName, "merge the pull request", MergeAdvice);
    }

    // The message field of a Forgejo error answer. A conflict answer carries the output of Git without a message field.
    private static string? MessageOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("message", out var message) &&
                   message.ValueKind == JsonValueKind.String &&
                   message.GetString()?.Trim() is { Length: > 0 } text
                ? text.Length <= 500 ? text : text[..500] + "…"
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The pull request after a merge answer that can follow a merge whose branch deletion failed; null when the read fails.
    private async Task<PullRequestState?> ReadMergedAsync(ProviderHostRef host, ProviderWriteCredential credential, string path, CancellationToken ct)
    {
        try
        {
            using var response = await this.SendAsync(host, credential, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<PullRequestState>(ct).ConfigureAwait(false) : null;
        }
        catch (Exception exception) when (exception is PullRequestWriteException or JsonException)
        {
            return null;
        }
    }

    private Task<HttpResponseMessage> SendAsync(
        ProviderHostRef host,
        ProviderWriteCredential credential,
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct) =>
        PullRequestWriteFailures.SendAsync(
            async () =>
            {
                using var request = ForgejoConnectionVerifier.CreateAuthenticatedRequest(
                    ForgejoConnectionVerifier.BuildApiUri(host, path), credential.Token, method);
                if (body is not null)
                {
                    request.Content = JsonContent.Create(body, body.GetType());
                }

                return await httpClientFactory.CreateClient(ForgejoCommentTransport.HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
            },
            ProviderName,
            ct);

    // Forgejo takes the title and the message of the merge commit apart: the first line is the title.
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

    // The default prefixes of a Forgejo draft at the start of a title, repeated, with the spaces after them.
    [GeneratedRegex(@"^\s*(?:(?:WIP:|\[WIP\])\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DraftPrefixes();

    // Forgejo writes a branch protection that blocks the merge as "not allowed to merge [reason: ...]".
    [GeneratedRegex(@"\[reason:\s*(?<reason>[^\]]+)\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DisallowedReason();

    private sealed record Merge(
        [property: JsonPropertyName("Do")] string Do,
        [property: JsonPropertyName("head_commit_id")]
        string HeadCommitId,
        [property: JsonPropertyName("MergeTitleField")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? MergeTitleField,
        [property: JsonPropertyName("MergeMessageField")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? MergeMessageField,
        [property: JsonPropertyName("delete_branch_after_merge")]
        bool DeleteBranchAfterMerge);

    private sealed record PullRequestState(
        [property: JsonPropertyName("merged")] bool Merged,
        [property: JsonPropertyName("head")] PullRequestBranch? Head,
        [property: JsonPropertyName("merged_by")]
        PullRequestUser? MergedBy = null,
        [property: JsonPropertyName("state")] string? State = null,
        [property: JsonPropertyName("draft")] bool? Draft = null,
        [property: JsonPropertyName("title")] string? Title = null);

    private sealed record TitleUpdate([property: JsonPropertyName("title")] string Title);

    private sealed record StateUpdate([property: JsonPropertyName("state")] string State);

    private sealed record PullRequestUser([property: JsonPropertyName("login")] string? Login);

    private sealed record PullRequestBranch([property: JsonPropertyName("ref")] string? Ref);

    private sealed record Review(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("body")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Body,
        [property: JsonPropertyName("commit_id")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CommitId);
}
