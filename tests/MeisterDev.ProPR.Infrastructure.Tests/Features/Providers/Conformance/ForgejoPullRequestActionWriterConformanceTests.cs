// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The action writer cases on Forgejo.</summary>
public sealed class ForgejoPullRequestActionWriterConformanceTests : PullRequestActionWriterConformanceTests
{
    private readonly ForgejoPlatform _platform = new();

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
            Cases([ActionWrite.Merge], PlatformAnswer.NoConfirmation),
            "Forgejo answers a merge with an empty body, so the success status is the only confirmation."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
    [
        new(
            Cases([ActionWrite.Publish, ActionWrite.ConvertToDraft], PlatformAnswer.ChangedState),
            new WriteOutcome(PullRequestWriteFailure.StateChanged, 2),
            "Forgejo changes the title of a merged pull request as well, so the writer sends a second request that restores the title."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        new(
            Cases(this.OfferedVotes, PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer takes the success status as the confirmation and does not read the vote in the answer. " +
            "The PR view reads the pull request again afterwards and shows the recorded vote."),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(ActionWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (ActionWrite.Approve, PlatformAnswer.Done) => Review("APPROVED"),
        (ActionWrite.RequestChanges, PlatformAnswer.Done) => Review("REQUEST_CHANGES"),
        (ActionWrite.Approve or ActionWrite.RequestChanges, PlatformAnswer.NoConfirmation) => Review("PENDING"),
        (ActionWrite.Approve, PlatformAnswer.OwnPullRequest) => Message(422, "approve your own pull is not allowed"),
        (ActionWrite.RequestChanges, PlatformAnswer.OwnPullRequest) => Message(422, "reject your own pull is not allowed"),
        (ActionWrite.Merge, PlatformAnswer.Done) => new HttpResponseMessage(HttpStatusCode.OK),
        (ActionWrite.Merge, PlatformAnswer.MissingPermission) => Message(405, "User not allowed to merge PR"),
        (ActionWrite.Merge, PlatformAnswer.ChangedRevision) => Message(409, "head out of date"),
        (ActionWrite.Merge, PlatformAnswer.BlockedByPolicy) => Message(405, "not allowed to merge [reason: Does not have enough approvals]"),
        (ActionWrite.Merge, PlatformAnswer.Conflict) => ScriptedPlatform.Json(
            new { Style = "merge", StdOut = "CONFLICT (content): Merge conflict in src/pricing.ts", StdErr = string.Empty }, HttpStatusCode.Conflict),
        (ActionWrite.Merge, PlatformAnswer.ChangedState) => Message(405, "Work in progress PRs cannot be merged"),
        (ActionWrite.Close, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "closed", merged = false }),
        (ActionWrite.Reopen, PlatformAnswer.Done) => ScriptedPlatform.Json(new { state = "open", merged = false }),
        (ActionWrite.Close or ActionWrite.Reopen, PlatformAnswer.ChangedState) =>
            Message(412, "cannot change state of this pull request, it was already merged"),
        (ActionWrite.Publish or ActionWrite.ConvertToDraft, PlatformAnswer.Done or PlatformAnswer.ChangedState) => ScriptedPlatform.Json(
            new
            {
                state = answer == PlatformAnswer.Done ? "open" : "closed",
                merged = answer == PlatformAnswer.ChangedState,
                draft = write == ActionWrite.ConvertToDraft,
                title = ScriptedPlatform.AnsweredTitle,
            }),
        (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }),
        _ => this._platform.Refuse(answer),
    };

    private static HttpResponseMessage Review(string state) => ScriptedPlatform.Json(new { id = ForgejoPlatform.ReviewId, state });

    private static HttpResponseMessage Message(int status, string message) => ScriptedPlatform.Json(new { message }, (HttpStatusCode)status);
}
