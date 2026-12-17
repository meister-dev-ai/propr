// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>The comment writer cases on GitHub.</summary>
public sealed class GitHubPullRequestCommentWriterConformanceTests : PullRequestCommentWriterConformanceTests
{
    // GitHub replies in a review thread and resolves it through its GraphQL API only.
    private static readonly CommentWrite[] Mutations = [CommentWrite.ReplyInFileThread, CommentWrite.Resolve, CommentWrite.Reopen];

    private readonly GitHubPlatform _platform = new();

    /// <inheritdoc />
    private protected override ScriptedPlatform Platform => this._platform;

    /// <inheritdoc />
    private protected override bool QuotesInGeneralThreads => true;

    /// <inheritdoc />
    protected override IPullRequestCommentWriter CreateSubject() => this._platform.CreateCommentWriter();

    /// <inheritdoc />
    /// <remarks>An issue comment is a thread of its own, and the node id of a new review thread is known after the next read.</remarks>
    private protected override string? ThreadKeyOf(CommentWrite write) => write switch
    {
        CommentWrite.PostGeneral or CommentWrite.ReplyInGeneralThread => $"comment-{ScriptedPlatform.CreatedId}",
        CommentWrite.ReplyInFileThread => this.Platform.Thread(PullRequestViewThreadKind.File).ThreadId,
        _ => null,
    };

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> DesignDifferences => [OtherStatusesResolveOrReopen];

    /// <inheritdoc />
    private protected override IReadOnlyList<OutcomeDifference> KnownDeviations =>
    [
        this.LimitAtCheckWithoutTheWait,
        new(
            Cases(Mutations, PlatformAnswer.RateLimit),
            WriteOutcome.Failed(PullRequestWriteFailure.Throttled),
            "The writer reads the limit from the error of the GraphQL API and not the time of the reset from the headers. The user reads the default of one minute."),
        UnknownStatusResolves,
        KindIsNotChecked(EditCase(PullRequestViewThreadKind.Activity), DeletionCase(PullRequestViewThreadKind.Activity)),
    ];

    /// <inheritdoc />
    private protected override HttpResponseMessage AnswerTo(CommentWrite write, PlatformAnswer answer) => (write, answer) switch
    {
        (CommentWrite.ReplyInFileThread, PlatformAnswer.Done) =>
            GitHubPlatform.Mutated("addPullRequestReviewThreadReply", new { comment = new { id = "PRRC_kwDOabc", databaseId = ScriptedPlatform.CreatedId } }),
        (CommentWrite.ReplyInFileThread, PlatformAnswer.NoConfirmation) => GitHubPlatform.Mutated("addPullRequestReviewThreadReply", null),
        (CommentWrite.Resolve, PlatformAnswer.Done) =>
            GitHubPlatform.Mutated("resolveReviewThread", new { thread = new { id = "PRRT_kwDOabc", isResolved = true } }),
        (CommentWrite.Resolve, PlatformAnswer.NoConfirmation) => GitHubPlatform.Mutated("resolveReviewThread", null),
        (CommentWrite.Reopen, PlatformAnswer.Done) =>
            GitHubPlatform.Mutated("unresolveReviewThread", new { thread = new { id = "PRRT_kwDOabc", isResolved = false } }),
        (CommentWrite.Reopen, PlatformAnswer.NoConfirmation) => GitHubPlatform.Mutated("unresolveReviewThread", null),
        (CommentWrite.DeleteInGeneralThread or CommentWrite.DeleteInFileThread, PlatformAnswer.Done) => new HttpResponseMessage(HttpStatusCode.NoContent),
        (_, PlatformAnswer.Done) => ScriptedPlatform.Json(new { id = ScriptedPlatform.CreatedId }, HttpStatusCode.Created),
        (_, PlatformAnswer.NoConfirmation) => ScriptedPlatform.Json(new { }, HttpStatusCode.Created),
        _ => Mutations.Contains(write) ? this._platform.RefuseMutation(answer) : this._platform.Refuse(answer),
    };
}
