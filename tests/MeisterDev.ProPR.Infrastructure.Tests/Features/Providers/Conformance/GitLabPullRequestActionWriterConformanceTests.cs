// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The action writer cases on GitLab.</summary>
public sealed class GitLabPullRequestActionWriterConformanceTests : PullRequestActionWriterConformanceTests
{
    // GitLab has no REST operation for these writes.
    private static readonly IReadOnlyDictionary<ActionWrite, string> Mutations = new Dictionary<ActionWrite, string>
    {
        [ActionWrite.RequestChanges] = "mergeRequestRequestChanges",
        [ActionWrite.ResetChangeRequest] = "mergeRequestDestroyRequestedChanges",
        [ActionWrite.Publish] = "mergeRequestSetDraft",
        [ActionWrite.ConvertToDraft] = "mergeRequestSetDraft",
    };

    private readonly GitLabPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    private protected override IReadOnlyCollection<ActionWrite> OfferedVotes { get; } =
        [ActionWrite.Approve, ActionWrite.RequestChanges, ActionWrite.ResetApproval, ActionWrite.ResetChangeRequest];

    /// <inheritdoc />
    /// <remarks>An approval and a change request of GitLab hold no text.</remarks>
    private protected override bool TakesTheTextOfAVote => false;

    /// <inheritdoc />
    protected override IPullRequestActionWriter CreateSubject() => this._platform.CreateActionWriter();

    /// <inheritdoc />
    private protected override IReadOnlyList<MissingAnswer> MissingAnswers =>
    [
        new(
            Cases([ActionWrite.Publish, ActionWrite.ConvertToDraft], PlatformAnswer.ChangedState),
            "The mutation of the writer asks for the draft state and the title only, so its answer does not hold the state of the merge request."),
        new(
            Cases([ActionWrite.RequestChanges], PlatformAnswer.OwnPullRequest),
            "ProPR offers the author a change request on GitLab. GitLab refuses only the approval of an author."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
    [
        new(
            Cases(this.OfferedWrites, PlatformAnswer.RefusedToken),
            WriteOutcome.Failed(PullRequestWriteFailure.TokenPermission),
            "GitLab answers a missing permission for these writes with 401, and it accepted the token in the check of the account before the write."),
        new(
            Cases(Mutations.Keys, PlatformAnswer.MissingObject),
            WriteOutcome.Failed(PullRequestWriteFailure.TokenPermission),
            "The GraphQL API gives one error for a missing merge request and a missing permission."),
        new(
            Cases([ActionWrite.ResetApproval], PlatformAnswer.MissingObject),
            WriteOutcome.Failed(PullRequestWriteFailure.StateChanged),
            "GitLab answers with 404 when the account has no approval to withdraw."),
        new(
            Cases([ActionWrite.Merge], PlatformAnswer.Conflict, PlatformAnswer.ChangedState),
            WriteOutcome.Failed(PullRequestWriteFailure.MergeBlocked),
            "GitLab gives one answer for every merge request that it cannot merge. The readiness of the merge request shows the reason."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        new(
            Cases([ActionWrite.Approve, ActionWrite.ResetApproval], PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer takes the success status as the confirmation and does not read the vote in the answer. " +
            "The PR view reads the pull request again afterwards and shows the recorded vote."),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(ActionWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (_, PlatformAnswer.Done or PlatformAnswer.RefusedRequest or PlatformAnswer.MissingPermission or PlatformAnswer.MissingObject)
            when Mutations.TryGetValue(write, out var mutation) =>
            answer == PlatformAnswer.Done
                ? GitLabPlatform.Mutated(mutation, DraftPayload(write == ActionWrite.ConvertToDraft))
                : this._platform.RefuseMutation(mutation, answer),
        (ActionWrite.RequestChanges or ActionWrite.ResetChangeRequest, PlatformAnswer.NoConfirmation) => GitLabPlatform.Mutated(Mutations[write], null),
        (ActionWrite.Publish or ActionWrite.ConvertToDraft, PlatformAnswer.NoConfirmation) =>
            GitLabPlatform.Mutated(Mutations[write], DraftPayload(write == ActionWrite.Publish)),

        // GitLab answers a missing permission for these writes with 401 and the text of a refused token, and it refuses the
        // approval of an author in the same way.
        (_, PlatformAnswer.MissingPermission or PlatformAnswer.OwnPullRequest) => this._platform.Refuse(PlatformAnswer.RefusedToken),
        (ActionWrite.Approve, PlatformAnswer.Done) or (ActionWrite.ResetApproval, PlatformAnswer.NoConfirmation) =>
            ScriptedPlatform.Json(new { approved_by = new[] { new { user = new { username = "alice" } } } }, HttpStatusCode.Created),
        (ActionWrite.ResetApproval, PlatformAnswer.Done) or (ActionWrite.Approve, PlatformAnswer.NoConfirmation) =>
            ScriptedPlatform.Json(new { approved_by = Array.Empty<object>() }, HttpStatusCode.Created),
        (ActionWrite.Merge, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "merged" }),
        (ActionWrite.Merge, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { state = "opened" }),
        (ActionWrite.Merge, PlatformAnswer.ChangedRevision) => Message(409, "SHA does not match HEAD of source branch: " + ScriptedPlatform.Base),
        (ActionWrite.Merge, PlatformAnswer.BlockedByPolicy or PlatformAnswer.ChangedState) => Message(405, "405 Method Not Allowed"),
        (ActionWrite.Merge, PlatformAnswer.Conflict) => Message(422, "Branch cannot be merged"),
        (ActionWrite.Close, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "closed" }),
        (ActionWrite.Reopen, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "opened" }),
        (ActionWrite.Close or ActionWrite.Reopen, PlatformAnswer.ChangedState) => ScriptedPlatform.Json(new { state = "merged" }),
        (ActionWrite.Close or ActionWrite.Reopen, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }),
        _ => this._platform.Refuse(answer),
    };

    private static HttpResponseMessage Message(int status, string message) => ScriptedPlatform.Json(new { message }, (HttpStatusCode)status);

    private static object DraftPayload(bool draft) =>
        new { mergeRequest = new { draft, title = ScriptedPlatform.AnsweredTitle }, errors = Array.Empty<string>() };
}
