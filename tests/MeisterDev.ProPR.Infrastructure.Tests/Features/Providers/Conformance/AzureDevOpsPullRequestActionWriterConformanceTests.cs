// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The action writer cases on Azure DevOps.</summary>
public sealed class AzureDevOpsPullRequestActionWriterConformanceTests : PullRequestActionWriterConformanceTests
{
    private readonly AzureDevOpsPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    private protected override IReadOnlyCollection<ActionWrite> OfferedVotes { get; } =
        [ActionWrite.Approve, ActionWrite.ApproveWithSuggestions, ActionWrite.WaitForAuthor, ActionWrite.Reject, ActionWrite.ResetApproval];

    /// <inheritdoc />
    /// <remarks>A vote of Azure DevOps is a number in the list of the reviewers.</remarks>
    private protected override bool TakesTheTextOfAVote => false;

    /// <inheritdoc />
    /// <remarks>A vote of Azure DevOps applies to the pull request, and the request has no field for a commit.</remarks>
    private protected override bool TakesTheCommitOfAVote => false;

    /// <inheritdoc />
    private protected override bool BypassesPolicies => true;

    /// <inheritdoc />
    protected override IPullRequestActionWriter CreateSubject() => this._platform.CreateActionWriter();

    /// <inheritdoc />
    private protected override IReadOnlyList<MissingAnswer> MissingAnswers =>
    [
        new(
            Cases([ActionWrite.Approve], PlatformAnswer.OwnPullRequest),
            "Azure DevOps records the vote of an author. A branch policy decides whether the vote counts."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
    [
        .. AzureDevOpsClientLibrary.DesignDifferences(answer => Cases(this.OfferedWrites, answer)),
        new(
            Cases([ActionWrite.Merge], PlatformAnswer.NoConfirmation),
            WriteOutcome.Done with { Queued = true },
            "Azure DevOps accepts a completion and carries it out later, so an answer without the merge reports a queued completion."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        .. AzureDevOpsClientLibrary.KnownDeviations(answer => Cases(this.OfferedWrites, answer)),
        new(
            Cases(this.OfferedVotes, PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer takes the success status as the confirmation and does not read the vote in the answer. " +
            "The PR view reads the pull request again afterwards and shows the recorded vote."),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(ActionWrite write, PlatformAnswer answer)
    {
        // Azure DevOps queues a completion and carries it out afterwards, so the next read shows the result.
        this._platform.PullRequest = answer == PlatformAnswer.Done ? AdoRecordedCompletion.Completed : AdoRecordedCompletion.CompletionQueued;
        return (write, answer) switch
        {
            (ActionWrite.Approve, PlatformAnswer.Done) or (ActionWrite.ResetApproval, PlatformAnswer.NoConfirmation) => Vote(10),
            (ActionWrite.ApproveWithSuggestions, PlatformAnswer.Done) => Vote(5),
            (ActionWrite.WaitForAuthor, PlatformAnswer.Done) => Vote(-5),
            (ActionWrite.Reject, PlatformAnswer.Done) => Vote(-10),
            (ActionWrite.ResetApproval, PlatformAnswer.Done) or (< ActionWrite.Merge, PlatformAnswer.NoConfirmation) => Vote(0),
            (ActionWrite.Merge, PlatformAnswer.Done or PlatformAnswer.NoConfirmation) => AzureDevOpsPlatform.Document(AdoRecordedCompletion.CompletionQueued),
            (ActionWrite.Merge, PlatformAnswer.ChangedRevision) =>
                AzureDevOpsPlatform.Document(AdoRecordedCompletion.StaleSourceCommit, HttpStatusCode.Conflict),
            (ActionWrite.Merge, PlatformAnswer.BlockedByPolicy) => ScriptedPlatform.Json(new { status = "active", mergeStatus = "rejectedByPolicy" }),
            (ActionWrite.Merge, PlatformAnswer.Conflict) => ScriptedPlatform.Json(new { status = "active", mergeStatus = "conflicts" }),
            (ActionWrite.Merge, PlatformAnswer.ChangedState) =>
                AzureDevOpsPlatform.Document(AdoRecordedCompletion.DraftCannotComplete, HttpStatusCode.InternalServerError),
            (ActionWrite.Close, PlatformAnswer.Done) => AzureDevOpsPlatform.Document(AdoRecordedStateChanges.Abandoned),
            (ActionWrite.Reopen, PlatformAnswer.Done) => AzureDevOpsPlatform.Document(AdoRecordedStateChanges.Reactivated),
            (ActionWrite.Publish or ActionWrite.ConvertToDraft, PlatformAnswer.Done) =>
                ScriptedPlatform.Json(new { status = "active", isDraft = write == ActionWrite.ConvertToDraft, title = ScriptedPlatform.AnsweredTitle }),
            (_, PlatformAnswer.ChangedState) => ScriptedPlatform.Json(new { status = "completed" }),
            (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { pullRequestId = 7 }),
            _ => this._platform.Refuse(answer),
        };
    }

    private static HttpResponseMessage Vote(int vote) => ScriptedPlatform.Json(new { id = "a1a1a1a1-0000-4000-8000-000000000001", vote });
}
