// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The comment writer cases on Forgejo.</summary>
public sealed class ForgejoPullRequestCommentWriterConformanceTests : PullRequestCommentWriterConformanceTests
{
    private readonly ForgejoPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    private protected override bool QuotesInGeneralThreads => true;

    /// <inheritdoc />
    protected override IPullRequestCommentWriter CreateSubject() => this._platform.CreateCommentWriter();

    /// <inheritdoc />
    /// <remarks>Forgejo resolves and reopens a conversation in its web interface only.</remarks>
    private protected override bool Offers(CommentWrite write) => write is not (CommentWrite.Resolve or CommentWrite.Reopen);

    /// <inheritdoc />
    /// <remarks>
    ///     An issue comment is a thread of its own. Forgejo has no thread object for the comments on a line, so the next read of the
    ///     conversation groups them and gives the key of a new thread.
    /// </remarks>
    private protected override string? ThreadKeyOf(CommentWrite write) => write switch
    {
        CommentWrite.PostGeneral or CommentWrite.ReplyInGeneralThread => $"comment-{ScriptedPlatform.CreatedId}",
        CommentWrite.ReplyInFileThread => this.Platform.Thread(PullRequestViewThreadKind.File).ThreadId,
        _ => null,
    };

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences =>
    [
        new(
            Cases([CommentWrite.ReplyInFileThread], PlatformAnswer.RefusedRequest),
            WriteOutcome.Failed(PullRequestWriteFailure.AnchorRefused),
            "A reply in a thread on a line is a new comment on the same line, so Forgejo can refuse the line as it does for a new thread."),
    ];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        KindIsNotChecked(EditCase(PullRequestViewThreadKind.Activity)),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(CommentWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        // A comment on a line is part of a review. The answer holds the review, and the writer reads the comment of the review.
        (CommentWrite.PostOnLine or CommentWrite.ReplyInFileThread, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = ForgejoPlatform.ReviewId }),
        (CommentWrite.DeleteInGeneralThread or CommentWrite.DeleteInFileThread, PlatformAnswer.Done) => new HttpResponseMessage(HttpStatusCode.NoContent),
        (_, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = ScriptedPlatform.CreatedId }, HttpStatusCode.Created),
        (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }, HttpStatusCode.Created),
        _ => this._platform.Refuse(answer),
    };
}
