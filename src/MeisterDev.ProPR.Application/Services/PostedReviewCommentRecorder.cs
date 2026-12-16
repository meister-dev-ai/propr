// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Records the comments a review posted: the origin of each provider comment, and the index of the posted findings
///     that a later increment checks for repeated concerns.
/// </summary>
/// <remarks>
///     Every write is best-effort. The comments are already on the pull request when a write runs, so a failed write is
///     logged and neither undoes the comments nor fails the job. A cancellation of the token is passed on.
/// </remarks>
public sealed partial class PostedReviewCommentRecorder(
    IPostedCommentOriginStore postedCommentOriginStore,
    IPostedFindingIndex postedFindingIndex,
    ILogger<PostedReviewCommentRecorder> logger)
{
    /// <summary>
    ///     Records a mapping from each provider comment of a posting pass to the job that posted it.
    /// </summary>
    /// <remarks>
    ///     Two readers depend on the mapping. Thread retention stamps the job onto retained comments, and authorship
    ///     attribution uses it to recognise ProPR's own comments when the crawl sees them again.
    ///     <para>
    ///         It records regardless of the thread-retention opt-in, which the second reader needs. A pull-request
    ///         summary carries no finding, so nothing else identifies it as ProPR's thread: without its origin it comes
    ///         back looking like a human thread ProPR failed to raise, and the reviewer's own summary is charged against
    ///         its recall. The mapping holds ids and timestamps and no comment content, which is a narrower record than
    ///         the retained threads the opt-in governs.
    ///     </para>
    ///     <para>When no provider comment ids were captured, nothing is recorded.</para>
    /// </remarks>
    public async Task RecordCommentOriginsAsync(
        ReviewJob job,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        CancellationToken ct)
    {
        if (diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        try
        {
            var postedAt = DateTimeOffset.UtcNow;
            var entries = diagnostics.PostedComments
                .Where(comment => !string.IsNullOrWhiteSpace(comment.ProviderCommentId))
                .Select(comment => new PostedCommentOriginEntry(
                    job.ClientId,
                    job.RepositoryId,
                    job.PullRequestId,
                    comment.ProviderThreadId,
                    comment.ProviderCommentId,
                    job.Id,
                    postedAt))
                .ToList();

            if (entries.Count == 0)
            {
                return;
            }

            await postedCommentOriginStore.RecordAsync(entries, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedCommentOriginRecordingFailed(logger, job.Id, ex);
        }
    }

    /// <summary>Records the origin of a single reply that ProPR posted into an existing thread.</summary>
    /// <remarks>
    ///     A reply ProPR posts into an existing thread is as much its own comment as a finding it raised. On the crawl
    ///     path no connection and therefore no token identity exists, so the recorded origin is what identifies the
    ///     reply as ProPR's. An adapter that reported no comment id leaves the reply posted and unrecorded.
    /// </remarks>
    public async Task RecordReplyOriginAsync(
        ReviewJob job,
        string providerThreadId,
        string? providerCommentId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerCommentId))
        {
            return;
        }

        try
        {
            await postedCommentOriginStore.RecordAsync(
                [
                    new PostedCommentOriginEntry(
                        job.ClientId,
                        job.RepositoryId,
                        job.PullRequestId,
                        providerThreadId,
                        providerCommentId,
                        job.Id,
                        DateTimeOffset.UtcNow),
                ],
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedCommentOriginRecordingFailed(logger, job.Id, ex);
        }
    }

    /// <summary>
    ///     Indexes the findings this job posted, so a later increment can recognise the same concern coming back and
    ///     keep it off the pull request.
    /// </summary>
    /// <remarks>
    ///     The caller runs this once, after publishing has finished. A lookup during the next job can therefore only
    ///     see the rows of earlier jobs, so this index works across increments and never overrides the per-job
    ///     deduplication of one review's own output.
    ///     <para>
    ///         The summary thread is excluded. It is not a finding, and pairing it as one would index review prose under
    ///         a thread that never carried a concern. <paramref name="result" /> is the list the poster worked from,
    ///         because the pairing of findings to posted threads is correct only against that list.
    ///     </para>
    /// </remarks>
    public async Task IndexPostedFindingsAsync(
        ReviewJob job,
        ReviewResult result,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        IReadOnlySet<string> autoResolvedThreadIds,
        CancellationToken ct)
    {
        if (diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        try
        {
            var unclaimed = diagnostics.PostedComments
                .Where(posted => posted.ThreadKind == PostedReviewCommentKind.Inline)
                .ToList();
            var entries = new List<PostedFindingEntry>(result.Comments.Count);

            foreach (var comment in result.Comments)
            {
                var matchIndex = unclaimed.FindIndex(posted =>
                    string.Equals(posted.FilePath, comment.FilePath, StringComparison.Ordinal)
                    && posted.Line == comment.LineNumber);
                if (matchIndex < 0)
                {
                    continue;
                }

                var posted = unclaimed[matchIndex];
                unclaimed.RemoveAt(matchIndex);

                // Only a thread the provider named can be reported back as the duplicated one. Every provider
                // that creates a thread supplies its own identifier, so this excludes nothing but the case
                // where none was created at all.
                if (string.IsNullOrWhiteSpace(posted.ProviderThreadId))
                {
                    continue;
                }

                entries.Add(
                    new PostedFindingEntry(
                        job.ClientId,
                        job.RepositoryId,
                        job.PullRequestId,
                        posted.ProviderThreadId,
                        job.Id,
                        job.IterationId,
                        comment.FilePath,
                        comment.Severity,
                        comment.Message,
                        autoResolvedThreadIds.Contains(posted.ProviderThreadId ?? string.Empty)));
            }

            if (entries.Count == 0)
            {
                return;
            }

            await postedFindingIndex.RecordPostedFindingsAsync(entries, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogPostedFindingIndexingFailed(logger, job.Id, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recording posted-comment provenance failed for job {JobId} — publishing is unaffected")]
    private static partial void LogPostedCommentOriginRecordingFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Indexing the findings posted by job {JobId} failed; a later increment may repeat them")]
    private static partial void LogPostedFindingIndexingFailed(ILogger logger, Guid jobId, Exception ex);
}
