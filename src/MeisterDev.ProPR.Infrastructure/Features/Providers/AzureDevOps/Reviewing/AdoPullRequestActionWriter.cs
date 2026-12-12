// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>
///     Casts and resets the votes of a user on an Azure DevOps pull request, completes, abandons and reactivates it, publishes
///     it and marks it as a draft, with the user's personal token.
/// </summary>
/// <remarks>
///     <para>
///         A vote sets the reviewer entry of the token's identity: 10 approves, 5 approves with suggestions, -5 waits for
///         the author, -10 rejects and 0 resets the vote. The reviewer id is the identity that Azure DevOps reports for the
///         token, because a reviewer can set only the own vote, and the request adds the account as a reviewer when it is
///         not one. The vote request carries no commit, so the head check of ProPR before the write is the guard against a
///         push.
///     </para>
///     <para>
///         A completion sets the status <c>completed</c> with the head commit that the user saw in
///         <c>lastMergeSourceCommit</c>, and Azure DevOps answers 409 with TF401192 when the source branch moved since. A
///         recorded completion answered with the status <c>active</c> and the merge status <c>queued</c>, and Azure DevOps
///         completed the pull request within a second. The writer therefore reads the pull request again a few times and
///         reports a completion that is still queued after these reads as queued. Azure DevOps answers the completion of a
///         draft with HTTP 500 and the type <c>GitPullRequestDraftCannotCompleteException</c>.
///     </para>
///     <para>
///         An abandonment sets the status <c>abandoned</c> and a reactivation the status <c>active</c>. A recorded
///         abandonment answered with the status <c>abandoned</c> and the closing time, and a recorded reactivation with the
///         status <c>active</c> and the merge status <c>queued</c>, while Azure DevOps computes the merge again. The writer
///         takes the status of the answer as the confirmation.
///     </para>
///     <para>
///         Publishing and marking as a draft set <c>isDraft</c>. The documentation of the update does not name the field
///         among the fields that a caller can change, but a recorded switch to a draft and back answered with the new value
///         of <c>isDraft</c>, and the next read showed it. The writer takes <c>isDraft</c> of the answer as the
///         confirmation. Azure DevOps removed the vote of the reviewer with the switch to a draft: the answer still showed
///         the vote, and the next read showed none. The draft state does not change the title, and the writer returns the
///         title of the answer.
///     </para>
///     <para>
///         A missing permission of the account arrives as the type <c>GitNeedsPermissionException</c> with TF401027 and
///         the name of the permission. The writer reports it as a missing permission with the advice of the write, and a
///         refused bypass of branch policies with the advice for that permission.
///     </para>
/// </remarks>
internal sealed class AdoPullRequestActionWriter(
    VssConnectionFactory connectionFactory,
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository) : IPullRequestActionWriter
{
    private const string VoteAdvice =
        "Voting needs a token with the scope Code (read and write) and an account with the permission Contribute to pull requests on the repository.";

    private const string CompleteAdvice =
        "Completing needs a token with the scope Code (read and write) and an account with the permission Contribute on the repository.";

    private const string StatusAdvice =
        "Abandoning and reactivating need a token with the scope Code (read and write) and an account that may edit the pull request, such as its creator or an account with the permission Contribute on the repository.";

    private const string DraftAdvice =
        "Publishing and marking as draft need a token with the scope Code (read and write) and an account that may edit the pull request, such as its creator or an account with the permission Contribute on the repository.";

    private const string CompleteAction = "complete the pull request";

    // The error number with which Azure DevOps names a missing permission; see MissingPermissionFailure.
    private const string MissingPermission = "TF401027";

    private const string BypassAdvice =
        "Completing despite blocking branch policies also needs the permission Bypass policies when completing pull requests, which a project administrator grants.";

    private readonly AdoPullRequestCommentWriter _comments = new(connectionFactory, connectionRepository, scopeRepository);

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public PullRequestActionCapabilities Capabilities { get; } = new(
    [
        PullRequestVotes.Approve,
        PullRequestVotes.ApproveWithSuggestions,
        PullRequestVotes.WaitForAuthor,
        PullRequestVotes.Reject,
        PullRequestVotes.Reset,
    ], PullRequestActions.All, BypassesPolicies: true);

    /// <summary>
    ///     Opens the Git client of a personal token for an organization address and returns it with the identity of the
    ///     token. Tests replace it to avoid a real connection.
    /// </summary>
    internal Func<string, string, CancellationToken, Task<AdoPullRequestCommentWriter.PersonalSession>>? PersonalSessionResolver
    {
        get => this._comments.PersonalSessionResolver;
        set => this._comments.PersonalSessionResolver = value;
    }

    /// <summary>Returns the identity of the connection of the target. Tests replace it to avoid a real connection.</summary>
    internal Func<PullRequestViewTarget, CancellationToken, Task<Guid?>>? ConnectionIdentityResolver
    {
        get => this._comments.ConnectionIdentityResolver;
        set => this._comments.ConnectionIdentityResolver = value;
    }

    /// <summary>How long the writer waits before it reads a queued completion again. Tests shorten it.</summary>
    internal TimeSpan CompletionPollDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the writer reads a queued completion again before it reports the completion as queued.</summary>
    internal int CompletionPolls { get; set; } = 4;

    /// <inheritdoc />
    public async Task VoteAsync(PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestVoteWrite vote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(vote);
        var value = vote.Vote switch
        {
            PullRequestVotes.Approve => (short)10,
            PullRequestVotes.ApproveWithSuggestions => (short)5,
            PullRequestVotes.WaitForAuthor => (short)-5,
            PullRequestVotes.Reject => (short)-10,
            PullRequestVotes.Reset => (short)0,
            _ => throw new PullRequestWriteException(PullRequestWriteFailure.ActionUnsupported, "Azure DevOps has no such vote."),
        };
        using var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);

        // The session refuses a token without an identity, so the identity is known here.
        var reviewerId = session.IdentityId!.Value.ToString("D", CultureInfo.InvariantCulture);
        await AdoPullRequestCommentWriter.RunAsync(
                () => session.Client.CreatePullRequestReviewerAsync(
                    new IdentityRefWithVote { Vote = value },
                    target.ProviderProjectKey,
                    target.RepositoryId,
                    target.Number,
                    reviewerId,
                    cancellationToken: ct),
                "cast the vote",
                ct,
                VoteAdvice)
            .ConfigureAwait(false);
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
        GitPullRequestMergeStrategy? strategy = merge.Strategy switch
        {
            null => null,
            "noFastForward" => GitPullRequestMergeStrategy.NoFastForward,
            "squash" => GitPullRequestMergeStrategy.Squash,
            "rebase" => GitPullRequestMergeStrategy.Rebase,
            "rebaseMerge" => GitPullRequestMergeStrategy.RebaseMerge,
            _ => throw new PullRequestWriteException(PullRequestWriteFailure.StrategyNotAllowed, $"Azure DevOps has no merge strategy {merge.Strategy}."),
        };
        var update = new GitPullRequest
        {
            Status = PullRequestStatus.Completed,
            LastMergeSourceCommit = new GitCommitRef { CommitId = merge.HeadSha },
            CompletionOptions = new GitPullRequestCompletionOptions
            {
                MergeStrategy = strategy,
                DeleteSourceBranch = merge.DeleteSourceBranch,
                TransitionWorkItems = merge.TransitionWorkItems,
                MergeCommitMessage = merge.Message,
                BypassPolicy = merge.BypassReason is not null,
                BypassReason = merge.BypassReason,
            },
        };
        using var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        GitPullRequest answer;
        try
        {
            answer = await AdoPullRequestCommentWriter.RunAsync(
                    () => session.Client.UpdatePullRequestAsync(update, target.ProviderProjectKey, target.RepositoryId, target.Number, cancellationToken: ct),
                    CompleteAction,
                    ct,
                    merge.BypassReason is null ? CompleteAdvice : $"{CompleteAdvice} {BypassAdvice}")
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception) when (RefineCompletionFailure(exception, merge.BypassReason is not null) is { } refined)
        {
            throw refined;
        }

        for (var poll = 0;; poll++)
        {
            if (CompletionOutcome(answer) is { } outcome)
            {
                return outcome;
            }

            if (poll >= this.CompletionPolls)
            {
                return new PullRequestMergeResult(true);
            }

            // Azure DevOps accepted the completion, so a failed read, and a cancellation of the request, leave it queued
            // and do not fail the merge. The caller then records the accepted completion.
            try
            {
                await Task.Delay(this.CompletionPollDelay, ct).ConfigureAwait(false);
                answer = await session.Client.GetPullRequestAsync(target.ProviderProjectKey, target.RepositoryId, target.Number, cancellationToken: ct)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                return new PullRequestMergeResult(true);
            }
        }
    }

    /// <inheritdoc />
    public Task CloseAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStatusAsync(target, credential, PullRequestStatus.Abandoned, "abandon the pull request", ct);

    /// <inheritdoc />
    public Task ReopenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct) =>
        this.SetStatusAsync(target, credential, PullRequestStatus.Active, "reactivate the pull request", ct);

    /// <inheritdoc />
    public async Task<string?> SetDraftAsync(
        PullRequestViewTarget target, ProviderWriteCredential credential, PullRequestDraftWrite draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(draft);
        var action = draft.Draft ? "mark the pull request as a draft" : "publish the pull request";
        var answer = await this.UpdateAsync(target, credential, new GitPullRequest { IsDraft = draft.Draft }, action, DraftAdvice, ct).ConfigureAwait(false);
        if (answer?.Status is PullRequestStatus.Completed or PullRequestStatus.Abandoned)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged, $"Azure DevOps reports the pull request as {answer.Status.ToString().ToLowerInvariant()}.");
        }

        if (answer?.IsDraft != draft.Draft)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Unconfirmed, $"Azure DevOps did not confirm that it would {action}.");
        }

        return answer?.Title;
    }

    private async Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestStatus status,
        string action,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var answer = await this.UpdateAsync(target, credential, new GitPullRequest { Status = status }, action, StatusAdvice, ct).ConfigureAwait(false);
        if (answer?.Status == status)
        {
            return;
        }

        throw answer?.Status switch
        {
            PullRequestStatus.Completed => new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged, "Azure DevOps reports the pull request as completed."),
            null or PullRequestStatus.NotSet => new PullRequestWriteException(
                PullRequestWriteFailure.Unconfirmed, $"Azure DevOps did not confirm that it would {action}."),
            var other => new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged,
                $"Azure DevOps reports the pull request as {other.Value.ToString().ToLowerInvariant()} after the request to {action}."),
        };
    }

    // Sends an update of the pull request with the personal token and returns the pull request of the answer.
    private async Task<GitPullRequest?> UpdateAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        GitPullRequest update,
        string action,
        string advice,
        CancellationToken ct)
    {
        using var session = await this._comments.OpenAsync(target, credential, ct).ConfigureAwait(false);
        try
        {
            return await AdoPullRequestCommentWriter.RunAsync(
                    () => session.Client.UpdatePullRequestAsync(update, target.ProviderProjectKey, target.RepositoryId, target.Number, cancellationToken: ct),
                    action,
                    ct,
                    advice)
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception) when (MissingPermissionFailure(exception, action, advice) is { } refined)
        {
            throw refined;
        }
    }

    // The outcome of a completion as the pull request shows it, or null while Azure DevOps has not decided.
    private static PullRequestMergeResult? CompletionOutcome(GitPullRequest? pullRequest)
    {
        if (pullRequest is null)
        {
            return null;
        }

        if (pullRequest.Status == PullRequestStatus.Completed)
        {
            return PullRequestMergeResult.Merged;
        }

        if (pullRequest.Status == PullRequestStatus.Abandoned)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.StateChanged, "The pull request was abandoned in Azure DevOps.");
        }

        return pullRequest.MergeStatus switch
        {
            PullRequestAsyncStatus.Conflicts => throw new PullRequestWriteException(
                PullRequestWriteFailure.MergeConflict,
                "Azure DevOps reports conflicts between the source and the target branch. Resolve them before you complete the pull request."),
            PullRequestAsyncStatus.RejectedByPolicy => throw new PullRequestWriteException(
                PullRequestWriteFailure.MergeBlocked, "Azure DevOps refused the completion because of a branch policy."),
            // The message of the exception holds no provider text; the readiness of the pull request shows the reason of
            // Azure DevOps to a user who may read it.
            PullRequestAsyncStatus.Failure => throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "Azure DevOps could not complete the pull request. Open it in Azure DevOps to see the reason."),
            _ => null,
        };
    }

    // Azure DevOps answers a missing permission with HTTP 403 and the type GitNeedsPermissionException. The client library
    // turns the answer into an exception of that type without the HTTP status, so the shared mapping reports a refused
    // write, and the writer recognises the error number in the message to report the missing permission with its advice.
    private static PullRequestWriteException? MissingPermissionFailure(PullRequestWriteException exception, string action, string advice) =>
        exception is { Failure: PullRequestWriteFailure.Rejected, InnerException: { } inner } &&
        inner.Message.Contains(MissingPermission, StringComparison.Ordinal)
            ? new PullRequestWriteException(
                PullRequestWriteFailure.TokenPermission,
                $"Azure DevOps refused to {action} with your token. {advice}",
                providerStatus: exception.ProviderStatus ?? 403,
                innerException: inner)
            : null;

    // Azure DevOps names the reason of a refused completion in the message of its answer, also when the status is 500. A
    // refused bypass names the permission PullRequestBypassPolicy; another missing permission gets the advice of the
    // completion, with the advice of the bypass when the completion asked for one.
    private static PullRequestWriteException? RefineCompletionFailure(PullRequestWriteException exception, bool bypass)
    {
        if (exception.InnerException is not { } inner)
        {
            return null;
        }

        var message = inner.Message;
        if (message.Contains("TF401192", StringComparison.Ordinal))
        {
            return new PullRequestWriteException(
                PullRequestWriteFailure.RevisionChanged,
                "Azure DevOps reports new commits on the source branch.",
                providerStatus: exception.ProviderStatus,
                innerException: inner);
        }

        if (message.Contains("Draft pull requests cannot be completed", StringComparison.OrdinalIgnoreCase))
        {
            return new PullRequestWriteException(
                PullRequestWriteFailure.StateChanged,
                "Azure DevOps does not complete a draft pull request. Publish it before you complete it.",
                providerStatus: exception.ProviderStatus,
                innerException: inner);
        }

        if (bypass && message.Contains("PullRequestBypassPolicy", StringComparison.Ordinal))
        {
            return new PullRequestWriteException(
                PullRequestWriteFailure.TokenPermission,
                $"Azure DevOps refused the bypass of the branch policies to the account of your token. {BypassAdvice}",
                providerStatus: exception.ProviderStatus,
                innerException: inner);
        }

        return MissingPermissionFailure(exception, CompleteAction, bypass ? $"{CompleteAdvice} {BypassAdvice}" : CompleteAdvice);
    }
}
