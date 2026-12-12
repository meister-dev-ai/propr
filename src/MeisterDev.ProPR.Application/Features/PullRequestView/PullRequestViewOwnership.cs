// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.ThreadOwnership;

namespace MeisterDev.ProPR.Application.Features.PullRequestView;

/// <summary>Marks ProPR's own comments in a conversation that a reader of the PR view read live.</summary>
/// <remarks>
///     The rule is the rule of the retained threads: the first comment of a thread that is no system entry decides with
///     <see cref="ThreadOwnershipResolver.OwnsThread" />, every later comment with
///     <see cref="ThreadOwnershipResolver.OwnsComment" />, and the originating job comes from the posted-comment
///     provenance. <c>isAiAuthored</c> and <c>originatingJobId</c> therefore mean the same in the live conversation and
///     in the retained data. A reader calls this after it contributed the authenticated account of its connection to the
///     resolver.
///     <para>
///         A review summary carries the identifier of the review, and GitHub and Forgejo count reviews apart from
///         comments. The provenance holds comment identifiers, so a review could match the comment of another author with
///         the same number. The summary is therefore decided by the account alone and gets no originating job.
///     </para>
/// </remarks>
public static class PullRequestViewOwnership
{
    /// <summary>Returns the threads with ProPR's own comments marked.</summary>
    /// <param name="threads">The threads as the reader built them.</param>
    /// <param name="ownership">The resolver with the provenance of the pull request and the account of the connection.</param>
    public static PullRequestViewConversation Mark(IReadOnlyList<PullRequestViewThread> threads, ThreadOwnershipResolver ownership)
    {
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentNullException.ThrowIfNull(ownership);
        return new PullRequestViewConversation(threads.Select(thread => thread with { Comments = MarkComments(thread, ownership) }).ToList());
    }

    private static IReadOnlyList<PullRequestViewComment> MarkComments(PullRequestViewThread thread, ThreadOwnershipResolver ownership)
    {
        var marked = new List<PullRequestViewComment>(thread.Comments.Count);
        var first = true;
        foreach (var comment in thread.Comments)
        {
            if (comment.IsSystem)
            {
                marked.Add(comment);
                continue;
            }

            var commentKey = thread.Kind == PullRequestViewThreadKind.ReviewSummary ? $"review-{comment.CommentId}" : comment.CommentId;
            var reference = new ThreadCommentRef(thread.ProviderThreadId, commentKey, comment.AuthorId, comment.AuthorLogin);
            var owned = first ? ownership.OwnsThread(reference) : ownership.OwnsComment(reference);
            first = false;
            marked.Add(
                comment with
                {
                    IsAiAuthored = owned,
                    OriginatingJobId = ownership.ResolveOriginatingJobId(thread.ProviderThreadId, commentKey),
                });
        }

        return marked;
    }
}
