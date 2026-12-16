// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Resolves the threads a posting pass created whose findings the client's post configuration marks for
///     auto-resolution, and leaves an explanatory reply on each.
/// </summary>
/// <remarks>
///     Provider-neutral and best-effort: a provider without resolution support, a thread whose id or anchor the adapter
///     did not surface, and a single failed resolution never fail the review job.
/// </remarks>
public sealed partial class PostedThreadAutoResolver(
    IScmProviderRegistry providerRegistry,
    PostedReviewCommentRecorder postedComments,
    ILogger<PostedThreadAutoResolver> logger)
{
    // Reply left on a freshly posted thread that the client's post configuration marks for auto-resolution.
    internal const string AutoResolvedNote = "Auto-resolved by ProPR post configuration.";

    /// <summary>
    ///     Auto-resolves the threads this pass posted whose findings all have a severity the client selected for
    ///     auto-resolution, and adds the provider thread ids it closed to <paramref name="autoResolvedThreadIds" />.
    ///     A severity counts only when it is in the set: selecting <see cref="CommentSeverity.Error" /> alone does not
    ///     resolve a suggestion.
    /// </summary>
    /// <remarks>
    ///     The set lets the posted-finding index record that ProPR closed a thread itself. At the provider that cannot
    ///     be told apart from a reviewer's fix, and the two lead to opposite suppression decisions. Only threads whose
    ///     status update succeeded are reported, so a thread left active by a failed update is not later treated as one
    ///     ProPR closed. The caller owns the set, so the threads resolved before a stop are known when the stop ends the
    ///     publication.
    /// </remarks>
    /// <param name="job">The job that posted the threads.</param>
    /// <param name="publishResult">The findings the poster worked from.</param>
    /// <param name="diagnostics">What the poster reported as posted.</param>
    /// <param name="autoResolveSeverities">The set of severities the client selected for auto-resolution.</param>
    /// <param name="autoResolvedThreadIds">Receives the provider ids of the threads that were resolved.</param>
    /// <param name="beforeProviderWrite">The stop check that runs before each write to the provider.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task ResolveAsync(
        ReviewJob job,
        ReviewResult publishResult,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        IReadOnlyList<CommentSeverity> autoResolveSeverities,
        ISet<string> autoResolvedThreadIds,
        Func<CancellationToken, Task> beforeProviderWrite,
        CancellationToken ct)
    {
        if (diagnostics.PostedComments.Count == 0)
        {
            return;
        }

        if (autoResolveSeverities is not { Count: > 0 })
        {
            return;
        }

        var autoResolveSet = autoResolveSeverities.ToHashSet();

        // Anchor (file, line) -> the severities of every finding published there. A posted thread is auto-resolved
        // only when EVERY finding at its anchor is in the configured set, so a higher-severity finding that shares a
        // line is never resolved by mistake. Keyed case-insensitively on the path, matching how paths are compared
        // elsewhere in the review pipeline.
        var severitiesByAnchor = publishResult.Comments
            .Where(comment => !string.IsNullOrWhiteSpace(comment.FilePath) && comment.LineNumber.HasValue)
            .GroupBy(comment => BuildAnchorKey(comment.FilePath!, comment.LineNumber!.Value), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(comment => comment.Severity).ToHashSet(),
                StringComparer.OrdinalIgnoreCase);

        IReviewThreadReplyPublisher replyPublisher;
        IReviewThreadStatusWriter statusWriter;
        try
        {
            replyPublisher = providerRegistry.GetReviewThreadReplyPublisher(job.Provider);
            statusWriter = providerRegistry.GetReviewThreadStatusWriter(job.Provider);
        }
        catch (Exception ex)
        {
            // The client configured auto-resolve but this provider has no thread-resolution adapter (only Azure
            // DevOps registers one today). Log so the no-op is visible, then degrade without failing the job.
            LogAutoResolveUnsupported(logger, job.Provider, job.Id, ex);
            return;
        }

        var resolvedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var posted in diagnostics.PostedComments)
        {
            if (string.IsNullOrWhiteSpace(posted.ProviderThreadId)
                || string.IsNullOrWhiteSpace(posted.FilePath)
                || posted.Line is not > 0)
            {
                continue;
            }

            // A single created thread can surface more than one comment ref (all sharing its thread id); resolve
            // each thread at most once so the note and status update are not posted repeatedly.
            if (!resolvedThreadIds.Add(posted.ProviderThreadId))
            {
                continue;
            }

            if (!severitiesByAnchor.TryGetValue(BuildAnchorKey(posted.FilePath, posted.Line.Value), out var severities)
                || !severities.All(autoResolveSet.Contains))
            {
                continue;
            }

            var thread = new ReviewThreadRef(
                job.CodeReviewReference,
                posted.ProviderThreadId,
                posted.FilePath,
                posted.Line,
                isReviewerOwned: true);

            // The checks run outside the per-thread failure handling below, so a stop ends the publication. One check
            // runs before the resolution and one before its note. A stop stored while the resolution runs therefore
            // leaves the resolved thread without its note, because a stopped job writes nothing more to the provider.
            await beforeProviderWrite(ct);

            try
            {
                // Resolve before posting the note so a failed resolution does not produce a misleading reply.
                await statusWriter.ResolveThreadAsync(job.ClientId, thread, ct);
                autoResolvedThreadIds.Add(posted.ProviderThreadId);
            }
            catch (Exception ex)
            {
                // Never fail the job because a single thread could not be auto-resolved.
                LogAutoResolveThreadFailed(logger, posted.ProviderThreadId, job.Id, ex);
                continue;
            }

            await beforeProviderWrite(ct);

            try
            {
                var noteCommentId = await replyPublisher.ReplyAsync(job.ClientId, thread, AutoResolvedNote, ct);
                await postedComments.RecordReplyOriginAsync(job, thread.ExternalThreadId, noteCommentId, ct);
            }
            catch (Exception ex)
            {
                LogAutoResolveThreadFailed(logger, posted.ProviderThreadId, job.Id, ex);
            }
        }
    }

    // Canonical case-insensitive key for a comment's (file, line) anchor, so a posted thread ref matches the
    // published findings at the same location regardless of path casing.
    private static string BuildAnchorKey(string filePath, int line)
    {
        // Null separator can never appear in a file path, so a path ending in a space or digits can never
        // collide with the line number.
        return $"{ReviewDiffAnchors.NormalizePath(filePath)}\u0000{line.ToString(CultureInfo.InvariantCulture)}";
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Auto-resolve is configured but provider {Provider} has no thread-resolution adapter — nothing auto-resolved for job {JobId}")]
    private static partial void LogAutoResolveUnsupported(ILogger logger, ScmProvider provider, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to auto-resolve posted thread {ThreadId} for job {JobId} — publishing is unaffected")]
    private static partial void LogAutoResolveThreadFailed(ILogger logger, string threadId, Guid jobId, Exception ex);
}
