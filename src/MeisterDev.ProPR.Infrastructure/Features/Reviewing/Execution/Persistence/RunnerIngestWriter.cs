// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using System.Text.Json.Nodes;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;
using Microsoft.Extensions.Logging;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence;

/// <summary>
///     Writes an executor's batched output through the persistence an in-process review already uses.
///     <para>
///         Nothing here is a parallel path. Trace events go to the protocol recorder, per-file outcomes
///         become the same <see cref="ReviewFileResult" /> rows that make resume possible, and spend is
///         accrued by closing a protocol, which is the one route that moves tokens onto a job's totals and
///         the client's usage sample. A second way of writing any of these would drift from the first.
///     </para>
/// </summary>
public sealed partial class RunnerIngestWriter(
    IJobRepository jobs,
    IProtocolRecorder protocolRecorder,
    IRunnerJobReasoningCapturePolicy reasoningCapture,
    ILogicalModelResolver? logicalModels = null,
    ILogger<RunnerIngestWriter>? logger = null) : IRunnerIngestWriter
{
    /// <inheritdoc />
    public Task<bool> WriteModelEvidenceAsync(
        RunnerCallContext call, IReadOnlyList<RunnerFileOutcome> files,
        IReadOnlyList<ModelReviewManifest> manifests, CancellationToken ct = default) =>
        jobs.RetainRunnerModelEvidenceAsync(call, files, manifests, ct);

    /// <summary>The spooled event whose payload can carry the model's reasoning.</summary>
    private const string AiCallEventName = "protocol.ai_call";

    /// <summary>The property of a spooled AI call that carries the recorded assistant turn.</summary>
    private const string OutputSampleProperty = "outputTextSample";

    /// <summary>The property of a recorded assistant turn that carries the model's reasoning.</summary>
    private const string ReasoningProperty = "reasoning";

    /// <summary>
    ///     What replaces a sample this side cannot read into its parts. The whole sample goes, because a
    ///     payload that cannot be inspected cannot be shown to hold no reasoning.
    /// </summary>
    private const string WithheldSample = "[withheld: this tenant does not capture model reasoning]";

    /// <inheritdoc />
    public async Task WriteEventsAsync(
        Guid jobId,
        IReadOnlyList<RunnerTraceEvent> events,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return;
        }

        // The runner decided for itself what to spool, so the decision is applied again here, where the text
        // is about to be stored. Read once for the batch: every event in it belongs to the same job.
        var capturesReasoning = await reasoningCapture.CapturesReasoningAsync(jobId, ct);

        // Keep the detailed events together in the runner batch. Group completion markers carry enough
        // information to create an additional summary pass even when the start event was in an earlier batch.
        Guid? protocolId = null;
        var completedGroups = new HashSet<Guid>();

        foreach (var traceEvent in events)
        {
            ct.ThrowIfCancellationRequested();
            if (traceEvent.Name == RunnerGroupTraceMarker.EventName)
            {
                if (RunnerGroupTraceMarker.Read(traceEvent.Details) is { } group && completedGroups.Add(group.ProtocolId))
                {
                    await this.WriteGroupTraceAsync(jobId, group, ct);
                }

                continue;
            }

            protocolId ??= await protocolRecorder.BeginAsync(jobId, 1, "runner-trace", ct: ct);
            var details = capturesReasoning || traceEvent.Name != AiCallEventName
                ? traceEvent.Details
                : WithoutReasoning(traceEvent.Details);
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                traceEvent.Name,
                details,
                details,
                null,
                ct);
        }

        if (protocolId is { } batchProtocolId)
        {
            await protocolRecorder.SetCompletedAsync(batchProtocolId, "Completed", 0, 0, 0, 0, null, ct);
        }
    }

    private async Task WriteGroupTraceAsync(Guid jobId, RunnerGroupTraceMarker marker, CancellationToken ct)
    {
        try
        {
            var groupId = await protocolRecorder.BeginAsync(
                jobId, marker.AttemptNumber, marker.Group.Label, modelId: marker.ModelId, ct: ct,
                passKind: ReviewPassKind.Baseline, reason: "Runner group summary", logicalModelName: marker.LogicalModelName);
            await protocolRecorder.RecordReviewStrategyEventAsync(
                groupId, ReviewProtocolEventNames.ReviewGroupStarted,
                JsonSerializer.Serialize(new { runnerProtocolId = marker.ProtocolId }),
                JsonSerializer.Serialize(marker.Group, JsonSerializerOptions.Web), null, ct);

            // The runner-relay spend records accrue usage. The summary has zero rollup to keep that charge singular.
            await protocolRecorder.SetCompletedAsync(groupId, marker.Outcome, 0, 0, marker.IterationCount, marker.ToolCallCount, marker.FinalConfidence, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(
                "Could not record summary for runner review group {RunnerProtocolId} of job {JobId} ({FailureType})",
                marker.ProtocolId, jobId, exception.GetType().Name);
        }
    }

    /// <summary>
    ///     The spooled AI call without the model's reasoning. The token counts sit beside the sample and are
    ///     left alone, because budgets are computed from them.
    /// </summary>
    private static string? WithoutReasoning(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return details;
        }

        var root = TryParseObject(details);
        if (root is null)
        {
            // Nothing in it can be read, so nothing in it can be stored.
            return WithheldSample;
        }

        if (!root.TryGetPropertyValue(OutputSampleProperty, out var sampleNode) || sampleNode is null)
        {
            // The event carries no recorded turn, so there is nothing that could hold reasoning.
            return details;
        }

        if (sampleNode is not JsonValue sampleValue || !sampleValue.TryGetValue<string>(out var sample))
        {
            // A runner that spooled the turn as an object or any other shape this side does not read: the
            // sample cannot be shown to hold no reasoning, so the whole sample goes.
            root[OutputSampleProperty] = WithheldSample;
            return root.ToJsonString();
        }

        if (string.IsNullOrEmpty(sample))
        {
            return details;
        }

        var turn = TryParseObject(sample);
        if (turn is null)
        {
            root[OutputSampleProperty] = WithheldSample;
            return root.ToJsonString();
        }

        if (!turn.Remove(ReasoningProperty))
        {
            return details;
        }

        root[OutputSampleProperty] = turn.ToJsonString();
        return root.ToJsonString();
    }

    private static JsonObject? TryParseObject(string candidate)
    {
        try
        {
            return JsonNode.Parse(candidate) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task WriteFileResultsAsync(
        Guid jobId,
        IReadOnlyList<RunnerFileOutcome> results,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(results);

        var existing = await jobs.GetByIdWithFileResultsAsync(jobId, ct);
        var byPath = existing?.FileReviewResults.ToDictionary(r => r.FilePath, StringComparer.Ordinal)
                     ?? [];

        // A file can appear more than once in one batch: the executor reports an outcome when a file
        // finishes and again when it is revised, and both are buffered. Only the last one is written,
        // because inserting each of them violates the one-row-per-file constraint and fails the whole
        // batch, including its spend and trace.
        var lastPerPath = results
            .Where(outcome => outcome.IsComplete || outcome.IsFailed || outcome.IsExcluded
                              || outcome.ModelEvidence is null && outcome.ModelEvidenceFragment is null)
            .GroupBy(outcome => outcome.FilePath, StringComparer.Ordinal)
            .Select(group => group.Last());

        foreach (var outcome in lastPerPath)
        {
            ct.ThrowIfCancellationRequested();

            if (byPath.TryGetValue(outcome.FilePath, out var already))
            {
                if (already.IsComplete || already.IsExcluded)
                {
                    // Already checkpointed. A replayed batch must not overwrite a finished file, or a
                    // resume would lose the result it was supposed to protect.
                    continue;
                }

                // A row this job already has, not yet finished: updated in place. Adding a second row for
                // the same file is what the unique index exists to prevent. A failed row may be upgraded
                // by a retry, and the entity requires the earlier mark cleared first.
                if (already.IsFailed)
                {
                    already.ResetForRetry();
                }

                Apply(outcome, already);
                await jobs.UpdateFileResultAsync(already, ct);
                continue;
            }

            var result = new ReviewFileResult(jobId, outcome.FilePath);
            Apply(outcome, result);
            await jobs.AddFileResultAsync(result, ct);
            byPath[outcome.FilePath] = result;
        }
    }

    private static void Apply(RunnerFileOutcome outcome, ReviewFileResult result)
    {
        // Exclusion takes precedence, because an excluded file was never reviewed, and the entity refuses
        // to carry two marks. It is therefore checked first, exactly as the executor's own seeding does.
        if (outcome.IsExcluded)
        {
            result.MarkExcluded(outcome.ExclusionReason ?? "excluded");
        }
        else if (outcome.IsFailed)
        {
            result.MarkFailed(outcome.ErrorMessage ?? "The executor reported this file as failed.");
        }
        else if (outcome.IsComplete)
        {
            result.MarkCompleted(outcome.Summary ?? string.Empty, outcome.Comments ?? [], outcome.ReviewedPassKeys, outcome.WithheldFindings);
        }
    }

    /// <inheritdoc />
    public async Task WriteSpendAsync(
        Guid jobId,
        IReadOnlyList<RunnerSpendRecord> spend,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spend);
        if (spend.Count == 0)
        {
            return;
        }

        var clientId = jobs.GetById(jobId)?.ClientId;
        var physicalModelByName = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var record in spend)
        {
            ct.ThrowIfCancellationRequested();

            // Opening and closing a protocol is what accrues tokens onto the job and the client's usage
            // sample. Writing the totals directly would bypass the accrual the pricing pass reads. The
            // physical model is recorded when the logical name still resolves, because pricing is per
            // physical model: a protocol carrying only the logical name priced against nothing, and a
            // remote review's cost stayed null however much it spent.
            var protocolId = await protocolRecorder.BeginAsync(
                jobId,
                1,
                $"runner-relay:{record.LogicalModelName}",
                modelId: await this.TryResolvePhysicalModelAsync(clientId, record.LogicalModelName, physicalModelByName, ct),
                ct: ct,
                logicalModelName: record.LogicalModelName);

            // All five counters, because the pricing pass charges the input total less the two cache buckets at
            // the input rate and each bucket at its own. Recording only the headline counts would charge a
            // cached prompt at the full rate and make a remote review cost more than a local one.
            await protocolRecorder.SetCompletedAsync(
                protocolId,
                "Completed",
                record.InputTokens,
                record.OutputTokens,
                0,
                0,
                null,
                ct,
                record.CachedInputTokens,

                // Stated, because the counters came back from the runner. Left unset, a protocol carrying real
                // cache counts was stored as though nobody could tell whether caching happened, and the cache
                // reporting read it as unknown rather than as the hit it was.
                cacheObservability: record.CachedInputTokens > 0 || record.CacheWriteTokens > 0
                    ? CacheObservabilityStatus.Observable
                    : CacheObservabilityStatus.Unknown,
                totalCacheWriteTokens: record.CacheWriteTokens,
                totalReasoningTokens: record.ReasoningTokens);
        }
    }

    /// <summary>
    ///     The physical model behind a logical name, resolved once per name per batch. Fail-soft: a name
    ///     whose binding is gone still records its tokens. The tokens were already spent, so recording them
    ///     unpriced is better than not recording them, which is the same best-effort rule the pricing pass
    ///     follows.
    /// </summary>
    private async Task<string?> TryResolvePhysicalModelAsync(
        Guid? clientId,
        string logicalModelName,
        Dictionary<string, string?> cache,
        CancellationToken ct)
    {
        if (logicalModels is null || clientId is null || string.IsNullOrWhiteSpace(logicalModelName))
        {
            return null;
        }

        if (cache.TryGetValue(logicalModelName, out var known))
        {
            return known;
        }

        string? physicalModelId = null;
        try
        {
            var resolved = await logicalModels.ResolveChatRuntimeAsync(clientId.Value, logicalModelName, ct: ct);
            physicalModelId = resolved.Runtime.Model.RemoteModelId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogPhysicalModelUnresolved(logger, logicalModelName, ex.Message);
            }
        }

        cache[logicalModelName] = physicalModelId;
        return physicalModelId;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The logical model '{LogicalModelName}' behind an ingested spend record no longer resolves; its tokens are recorded unpriced: {Reason}")]
    private static partial void LogPhysicalModelUnresolved(ILogger logger, string logicalModelName, string reason);
}
