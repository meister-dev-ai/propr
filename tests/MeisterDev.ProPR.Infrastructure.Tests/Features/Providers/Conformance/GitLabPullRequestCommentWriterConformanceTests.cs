// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The comment writer cases on GitLab.</summary>
public sealed class GitLabPullRequestCommentWriterConformanceTests : PullRequestCommentWriterConformanceTests
{
    private const string CreatedDiscussion = "1f0c4f6f0f1a4c2bb9ad3e5f3c1d7a8890ab12cd";

    private readonly GitLabPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    protected override IPullRequestCommentWriter CreateSubject() => this._platform.CreateCommentWriter();

    /// <inheritdoc />
    private protected override string ThreadKeyOf(CommentWrite write) => write is CommentWrite.PostGeneral or CommentWrite.PostOnLine
        ? CreatedDiscussion
        : this.Platform.Thread(PullRequestViewThreadKind.File).ThreadId;

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences => [OtherStatusesResolveOrReopen];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        new(
            Cases([CommentWrite.Resolve, CommentWrite.Reopen], PlatformAnswer.NoConfirmation),
            WriteOutcome.Done,
            "The writer does not read the discussion of the answer. The user sees the former status after the next read of the conversation."),
        UnknownStatusResolves,
        KindIsNotChecked(
            EditCase(PullRequestViewThreadKind.ReviewSummary), EditCase(PullRequestViewThreadKind.Activity),
            DeletionCase(PullRequestViewThreadKind.ReviewSummary), DeletionCase(PullRequestViewThreadKind.Activity)),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(CommentWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (CommentWrite.PostGeneral or CommentWrite.PostOnLine, PlatformAnswer.Done) => GitLabPlatform.Discussion(CreatedDiscussion),
        (CommentWrite.Resolve, PlatformAnswer.Done) or (CommentWrite.Reopen, PlatformAnswer.NoConfirmation) => GitLabPlatform.ExistingDiscussion(true),
        (CommentWrite.Reopen, PlatformAnswer.Done) or (CommentWrite.Resolve, PlatformAnswer.NoConfirmation) => GitLabPlatform.ExistingDiscussion(false),
        (CommentWrite.DeleteInGeneralThread or CommentWrite.DeleteInFileThread, PlatformAnswer.Done) => new HttpResponseMessage(HttpStatusCode.NoContent),
        (_, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = ScriptedPlatform.CreatedId }, HttpStatusCode.Created),
        (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }, HttpStatusCode.Created),
        _ => this._platform.Refuse(answer),
    };
}
