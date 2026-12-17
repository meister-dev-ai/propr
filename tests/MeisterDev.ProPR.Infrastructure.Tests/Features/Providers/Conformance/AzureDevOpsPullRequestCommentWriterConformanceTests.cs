// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The comment writer cases on Azure DevOps.</summary>
public sealed class AzureDevOpsPullRequestCommentWriterConformanceTests : PullRequestCommentWriterConformanceTests
{
    private const int CreatedThread = 12;

    private readonly AzureDevOpsPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    protected override IPullRequestCommentWriter CreateSubject() => this._platform.CreateCommentWriter();

    /// <inheritdoc />
    private protected override string ThreadKeyOf(CommentWrite write) => write is CommentWrite.PostGeneral or CommentWrite.PostOnLine
        ? $"{CreatedThread}"
        : this.Platform.Thread(PullRequestViewThreadKind.File).ThreadId;

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
        AzureDevOpsClientLibrary.DesignDifferences(answer => Cases(this.OfferedWrites, answer));

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        .. AzureDevOpsClientLibrary.KnownDeviations(answer => Cases(this.OfferedWrites, answer)),
        new(
            Cases([CommentWrite.Resolve, CommentWrite.Reopen], PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer does not read the status of the thread in the answer. The user sees the former status after the next read of the conversation."),
        KindIsNotChecked(
            EditCase(PullRequestViewThreadKind.ReviewSummary), EditCase(PullRequestViewThreadKind.Activity),
            DeletionCase(PullRequestViewThreadKind.ReviewSummary), DeletionCase(PullRequestViewThreadKind.Activity)),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(CommentWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (CommentWrite.PostGeneral or CommentWrite.PostOnLine, PlatformAnswer.Done) =>
            ScriptedPlatform.Json(new { id = CreatedThread, status = "active", comments = new[] { new { id = ScriptedPlatform.CreatedId } } }),
        (CommentWrite.Resolve, PlatformAnswer.Done) or (CommentWrite.Reopen, PlatformAnswer.NoConfirmation) =>
            ScriptedPlatform.Json(new { id = 11, status = "fixed" }),
        (CommentWrite.Reopen, PlatformAnswer.Done) or (CommentWrite.Resolve, PlatformAnswer.NoConfirmation) =>
            ScriptedPlatform.Json(new { id = 11, status = "active" }),
        (CommentWrite.DeleteInGeneralThread or CommentWrite.DeleteInFileThread, PlatformAnswer.Done) => new HttpResponseMessage(HttpStatusCode.OK),
        (_, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = ScriptedPlatform.CreatedId }),
        (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }),
        _ => this._platform.Refuse(answer),
    };
}
