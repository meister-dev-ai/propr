// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The action writer cases on GitHub.</summary>
public sealed class GitHubPullRequestActionWriterConformanceTests : PullRequestActionWriterConformanceTests
{
    // GitHub changes the draft state through its GraphQL API only.
    private static readonly ActionWrite[] Mutations = [ActionWrite.Publish, ActionWrite.ConvertToDraft];

    private readonly GitHubPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    private protected override IReadOnlyCollection<ActionWrite> OfferedVotes { get; } = [ActionWrite.Approve, ActionWrite.RequestChanges];

    /// <inheritdoc />
    private protected override bool TakesTheTextOfAVote => true;

    /// <inheritdoc />
    protected override IPullRequestActionWriter CreateSubject() => this._platform.CreateActionWriter();

    /// <inheritdoc />
    private protected override IReadOnlyList<MissingAnswer> MissingAnswers =>
    [
        new(
            Cases(Mutations, PlatformAnswer.ChangedState),
            "The mutation of the writer asks for the draft state and the title only, so its answer does not hold the state of the pull request."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
    [
        new(
            Cases([ActionWrite.Merge], PlatformAnswer.Conflict),
            WriteOutcome.Failed(PullRequestWriteFailure.MergeBlocked),
            "GitHub answers a conflict with the status and the kind of message of every other blocked merge. The readiness of the pull request shows the conflict."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        new(
            Cases(Mutations, PlatformAnswer.RateLimit),
            WriteOutcome.Failed(PullRequestWriteFailure.Throttled),
            "The writer reads the limit from the error of the GraphQL API and not the time of the reset from the headers. The user reads the default of one minute."),
        new(
            Cases(this.OfferedVotes, PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer takes the success status as the confirmation and does not read the vote in the answer. " +
            "The PR view reads the pull request again afterwards and shows the recorded vote."),
        new(
            Cases([ActionWrite.Merge], PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer does not read the field merged of the answer. GitHub documents only answers with true for a success status, so the effect is not known to occur."),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(ActionWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (ActionWrite.Approve, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = 80, state = "APPROVED" }),
        (ActionWrite.RequestChanges, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = 80, state = "CHANGES_REQUESTED" }),
        (ActionWrite.Approve or ActionWrite.RequestChanges, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { id = 80, state = "PENDING" }),
        (_, PlatformAnswer.OwnPullRequest) => ScriptedPlatform.Json(
            new { message = "Unprocessable Entity", errors = new[] { "Can not approve your own pull request" } }, HttpStatusCode.UnprocessableEntity),
        (ActionWrite.Merge, PlatformAnswer.Done) => ScriptedPlatform.Json(new { merged = true, message = "Pull Request successfully merged" }),
        (ActionWrite.Merge, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { merged = false }),
        (ActionWrite.Merge, PlatformAnswer.ChangedRevision) => Message(409, "Head branch was modified. Review and try the merge again."),
        (ActionWrite.Merge, PlatformAnswer.BlockedByPolicy) => Message(405, "At least 1 approving review is required by reviewers with write access."),
        (ActionWrite.Merge, PlatformAnswer.Conflict) => Message(405, "Pull Request is not mergeable"),
        (ActionWrite.Merge, PlatformAnswer.ChangedState) => Message(405, "Pull Request is still a draft"),
        (ActionWrite.Close, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "closed", merged = false }),
        (ActionWrite.Close, PlatformAnswer.ChangedState) => ScriptedPlatform.Json(new { state = "closed", merged = true }),
        (ActionWrite.Reopen, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "open", merged = false }),
        (ActionWrite.Reopen, PlatformAnswer.ChangedState) => ScriptedPlatform.Json(
            new { message = "Validation Failed", errors = new[] { new { message = "state cannot be changed. The pull request cannot be reopened." } } },
            HttpStatusCode.UnprocessableEntity),
        (ActionWrite.Close or ActionWrite.Reopen, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }),
        (ActionWrite.Publish, PlatformAnswer.Done or PlatformAnswer.NoConfirmation) =>
            DraftState("markPullRequestReadyForReview", answer == PlatformAnswer.NoConfirmation),
        (ActionWrite.ConvertToDraft, PlatformAnswer.Done or PlatformAnswer.NoConfirmation) =>
            DraftState("convertPullRequestToDraft", answer == PlatformAnswer.Done),
        _ => Mutations.Contains(write) ? this._platform.RefuseMutation(answer) : this._platform.Refuse(answer),
    };

    private static HttpResponseMessage Message(int status, string message) => ScriptedPlatform.Json(new { message }, (HttpStatusCode)status);

    private static HttpResponseMessage DraftState(string mutation, bool isDraft) =>
        GitHubPlatform.Mutated(mutation, new { pullRequest = new { isDraft, title = ScriptedPlatform.AnsweredTitle } });
}
