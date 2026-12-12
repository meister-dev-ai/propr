// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>Mutable state tracked across iterations of the agentic review loop.</summary>
internal sealed class ReviewLoopState
{
    /// <summary>
    ///     Tool evidence retained across compaction, keyed by a stable evidence key (tool name + primary path
    ///     argument) so a repeated fetch of the same file is not stored twice. Insertion order is preserved so the
    ///     rendered block is append-only across turns, keeping its leading bytes stable for prefix caching.
    /// </summary>
    private static readonly string[] PathArgumentNames = ["path", "filePath", "file_path", "file"];

    /// <summary>
    ///     Share of the model's input budget the transient transcript may occupy before compaction is worth its
    ///     cost. Compacting a transcript that still fits comfortably buys nothing and destroys the tool results the
    ///     agent just gathered, which makes it re-fetch content it already holds.
    /// </summary>
    private const double CompactionBudgetFraction = 0.5;

    private readonly Dictionary<string, string> retainedEvidence = new(StringComparer.Ordinal);
    private readonly List<string> retainedEvidenceOrder = [];
    private int retainedEvidenceChars;

    /// <summary>Gets or sets the current iteration number (one-based).</summary>
    public int Iteration { get; set; } = 1;

    /// <summary>Gets the total number of tool calls recorded so far.</summary>
    public int ToolCallCount { get; private set; }

    /// <summary>Gets the cumulative input token count across all AI calls.</summary>
    public long TotalInputTokens { get; private set; }

    /// <summary>Gets the cumulative output token count across all AI calls.</summary>
    public long TotalOutputTokens { get; private set; }

    /// <summary>Gets the cumulative cached input token count across observable AI calls.</summary>
    public long TotalCachedInputTokens { get; private set; }

    /// <summary>Gets the cumulative cache-write token count across observable AI calls.</summary>
    public long TotalCacheWriteTokens { get; private set; }

    /// <summary>Gets the cumulative reasoning token count across observable AI calls.</summary>
    public long TotalReasoningTokens { get; private set; }

    /// <summary>Gets whether at least one AI call exposed cached-input usage details.</summary>
    public bool ObservedCacheUsageDetails { get; private set; }

    /// <summary>Gets the ordered history of tool invocations.</summary>
    public List<ReviewToolCall> ToolCallHistory { get; } = [];

    private readonly List<FileReadRecord> fileReads = [];

    /// <summary>Gets the structured file reads captured during the loop, used to ground finalized findings.</summary>
    public IReadOnlyList<FileReadRecord> FileReads
    {
        get
        {
            lock (this.fileReads)
            {
                return this.fileReads.ToArray();
            }
        }
    }

    /// <summary>Gets the ordered history of confidence snapshots.</summary>
    public List<ConfidenceSnapshot> ConfidenceSnapshots { get; } = [];

    /// <summary>Gets the accumulated chat message list for the ongoing conversation.</summary>
    public List<ChatMessage> Messages { get; } = [];

    /// <summary>Gets the logical review session tracked for this loop.</summary>
    public AgentReviewSession Session { get; private set; } = new(
        Guid.NewGuid().ToString("n"),
        AgentReviewSessionMode.StatelessReplay,
        AgentReviewSessionStatus.Active,
        DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow,
        null,
        [],
        []);

    /// <summary>Gets the ordered turn-submission history.</summary>
    public List<TurnContextSubmission> TurnHistory { get; } = [];

    /// <summary>Gets the durable system messages that should be preserved when replay is required.</summary>
    public List<ChatMessage> PersistentMessages { get; } = [];

    /// <summary>Tracks the most recent non-empty assistant text response so the loop can detect a no-text exit.</summary>
    public string? LastTextResponse { get; set; }

    /// <summary>Gets the compacted summary of bulky tool context retained for later turns.</summary>
    public string? CompactedPayloadSummary { get; private set; }

    /// <summary>Gets the current replay summary used for diagnostics.</summary>
    public string? ReplayedPayloadSummary { get; private set; }

    /// <summary>Gets the in-memory provider continuation token used for provider-managed turns.</summary>
    public ResponseContinuationToken? ProviderContinuationToken { get; private set; }

    /// <summary>
    ///     Gets or sets whether tool evidence fetched during the loop is retained across compaction and
    ///     re-injected as a deduplicated block, rather than dropped. Retaining it stops the agent from re-reading
    ///     ranges it already fetched earlier in the same pass.
    /// </summary>
    public bool RetainToolEvidence { get; set; }

    /// <summary>Gets or sets the maximum number of distinct retained tool-evidence entries.</summary>
    public int MaxRetainedEvidenceEntries { get; set; } = 16;

    /// <summary>Gets or sets the maximum total character budget for the retained tool-evidence block.</summary>
    public int MaxRetainedEvidenceChars { get; set; } = 48_000;

    /// <summary>Gets whether any tool evidence has been retained for re-injection.</summary>
    public bool HasRetainedEvidence => this.retainedEvidenceOrder.Count > 0;

    /// <summary>Gets the total characters currently held across the retained tool-evidence store.</summary>
    public int RetainedEvidenceChars => this.retainedEvidenceChars;

    /// <summary>
    ///     Gets or sets the per-request input token budget resolved for the model, used to decide whether the
    ///     transient transcript has grown enough to be worth compacting. Zero means unknown, in which case
    ///     compaction runs on every tool round.
    /// </summary>
    public int InputBudgetTokens { get; set; }

    /// <summary>Gets or sets the tokenizer used to size the transcript against <see cref="InputBudgetTokens" />.</summary>
    public string? TokenizerName { get; set; }

    /// <summary>Records a single tool invocation.</summary>
    /// <param name="toolName">Name of the tool called.</param>
    /// <param name="arguments">Serialised arguments passed to the tool.</param>
    /// <param name="result">Serialised result returned by the tool.</param>
    public void RecordToolCall(
        string toolName,
        string arguments,
        string result,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        long? durationMs = null,
        long? waitDurationMs = null,
        long? activeDurationMs = null,
        string? timingAvailability = null,
        string? outcome = null,
        IReadOnlyList<ProtocolEventPhaseTiming>? phaseTimings = null)
    {
        this.ToolCallHistory.Add(
            new ReviewToolCall(
                toolName,
                arguments,
                result,
                startedAt ?? DateTimeOffset.UtcNow,
                startedAt,
                completedAt,
                durationMs,
                waitDurationMs,
                activeDurationMs,
                timingAvailability,
                outcome,
                phaseTimings));
        this.ToolCallCount++;
    }

    /// <summary>Records a structured file read measured at the get_file_content call site.</summary>
    /// <param name="record">The measured read record.</param>
    public void RecordFileRead(FileReadRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (this.fileReads)
        {
            this.fileReads.Add(record);
        }
    }

    /// <summary>Accumulates the normalized token usage extracted from one AI response.</summary>
    /// <param name="usage">The normalized usage record; a usage flagged estimated contributes no cache observation.</param>
    public void AccumulateTokens(AiTokenUsage usage)
    {
        this.TotalInputTokens += usage.InputTokens;
        this.TotalOutputTokens += usage.OutputTokens;
        this.TotalCacheWriteTokens += usage.CacheWriteTokens;
        this.TotalReasoningTokens += usage.ReasoningTokens;
        if (!usage.IsEstimated)
        {
            this.TotalCachedInputTokens += usage.CachedInputTokens;
            this.ObservedCacheUsageDetails = true;
        }
    }

    /// <summary>Accumulates raw token counts from one AI response.</summary>
    /// <param name="inputTokens">Input token count reported by the response, or <see langword="null" /> when unavailable.</param>
    /// <param name="outputTokens">Output token count reported by the response, or <see langword="null" /> when unavailable.</param>
    /// <param name="cachedInputTokens">Cache-read input tokens reported by the response, or <see langword="null" /> when the provider exposed no cache detail.</param>
    /// <param name="cacheWriteTokens">Cache-write tokens reported by the response, or <see langword="null" /> when unavailable.</param>
    /// <param name="reasoningTokens">Reasoning tokens reported by the response, or <see langword="null" /> when unavailable.</param>
    public void AccumulateTokens(
        long? inputTokens,
        long? outputTokens,
        long? cachedInputTokens = null,
        long? cacheWriteTokens = null,
        long? reasoningTokens = null)
    {
        this.TotalInputTokens += inputTokens ?? 0L;
        this.TotalOutputTokens += outputTokens ?? 0L;
        if (cachedInputTokens.HasValue)
        {
            this.TotalCachedInputTokens += cachedInputTokens.Value;
            this.ObservedCacheUsageDetails = true;
        }

        this.TotalCacheWriteTokens += cacheWriteTokens ?? 0L;
        this.TotalReasoningTokens += reasoningTokens ?? 0L;
    }

    /// <summary>Records a snapshot of confidence scores produced at the current iteration.</summary>
    /// <param name="scores">Confidence scores reported by the AI for this iteration.</param>
    public void RecordConfidenceSnapshot(IReadOnlyList<ConfidenceScore> scores)
    {
        this.ConfidenceSnapshots.Add(new ConfidenceSnapshot(this.Iteration, scores, DateTimeOffset.UtcNow));
    }

    /// <summary>Initializes the logical session for the loop.</summary>
    public void InitializeSession(AgentReviewSessionMode mode)
    {
        var now = DateTimeOffset.UtcNow;
        this.Session = new AgentReviewSession(
            this.Session.LocalSessionId,
            mode,
            AgentReviewSessionStatus.Active,
            this.Session.StartedAt,
            now,
            this.Session.ContinuationHandle,
            this.Session.WorkingMemory,
            this.Session.Fallbacks,
            mode == AgentReviewSessionMode.ProviderManagedSession
                ? AgentReviewPromptMode.InitialBind
                : AgentReviewPromptMode.FullReplayFallback,
            this.Session.RemoteConversationId);
    }

    /// <summary>Sets the durable replay baseline used for later stateless fallback or compaction.</summary>
    public void SetPersistentMessages(IEnumerable<ChatMessage> messages)
    {
        // Materialize before clearing: callers may pass the baseline itself (session downgrade) or a lazy query
        // over it, and clearing first would leave nothing to copy back.
        var snapshot = messages.ToList();
        this.PersistentMessages.Clear();
        this.PersistentMessages.AddRange(snapshot);
        this.ReplayedPayloadSummary = DescribeReplay(this.PersistentMessages);
    }

    /// <summary>Updates the current provider-managed continuation handle.</summary>
    public void UpdateContinuationHandle(SessionContinuationHandle? handle, ResponseContinuationToken? continuationToken)
    {
        var now = DateTimeOffset.UtcNow;
        this.ProviderContinuationToken = continuationToken;
        var remoteConversationId = handle?.ProviderSessionId ?? this.Session.RemoteConversationId;
        this.Session = this.Session with
        {
            ContinuationHandle = handle,
            RemoteConversationId = remoteConversationId,
            ActivePromptMode = this.Session.Mode == AgentReviewSessionMode.ProviderManagedSession &&
                               !string.IsNullOrWhiteSpace(remoteConversationId)
                ? AgentReviewPromptMode.CurrentPromptOnly
                : this.Session.ActivePromptMode,
            LastUpdatedAt = now,
        };
    }

    /// <summary>Compacts the mutable replay transcript into concise working memory.</summary>
    public void CompactReplayHistory()
    {
        if (this.Messages.Count <= this.PersistentMessages.Count)
        {
            return;
        }

        var messagesToCompact = this.Messages.Skip(this.PersistentMessages.Count).ToList();
        if (messagesToCompact.Count == 0 || !this.ShouldCompact(messagesToCompact))
        {
            return;
        }

        var summaries = new List<string>();
        var replacedPayloadCount = 0;

        foreach (var message in messagesToCompact)
        {
            if (message.Role == ChatRole.Tool)
            {
                var toolResults = message.Contents.OfType<FunctionResultContent>().ToList();
                if (toolResults.Count == 0)
                {
                    continue;
                }

                replacedPayloadCount += toolResults.Count;
                summaries.Add($"tool results compacted: {string.Join(", ", toolResults.Select(result => result.CallId))}");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(message.Text))
            {
                replacedPayloadCount++;
                summaries.Add($"{message.Role.Value}: {SummarizeText(message.Text)}");
            }
        }

        if (replacedPayloadCount == 0)
        {
            return;
        }

        var summaryText = string.Join(" | ", summaries.Distinct(StringComparer.Ordinal));
        this.CompactedPayloadSummary = summaryText;
        var workingMemory = this.Session.WorkingMemory.ToList();
        workingMemory.Add(
            new WorkingMemorySummary(
                Guid.NewGuid().ToString("n"),
                "tool_batch",
                ["review_loop"],
                summaryText,
                replacedPayloadCount,
                DateTimeOffset.UtcNow));

        var replayTail = GetReplayTail(messagesToCompact);

        if (this.RetainToolEvidence)
        {
            this.RetainToolEvidenceFromCompaction(messagesToCompact, replayTail);
        }

        this.Messages.Clear();
        this.Messages.AddRange(this.PersistentMessages);
        this.Messages.AddRange(replayTail);

        this.Session = this.Session with
        {
            Status = AgentReviewSessionStatus.Compacted,
            WorkingMemory = workingMemory.AsReadOnly(),
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
        this.ReplayedPayloadSummary = DescribeReplay(this.Messages);
    }

    /// <summary>
    ///     Decides whether the transient transcript has grown far enough into the model's input budget to be worth
    ///     compacting. Without a known budget the loop keeps its previous behaviour of compacting every round.
    /// </summary>
    private bool ShouldCompact(IReadOnlyList<ChatMessage> messagesToCompact)
    {
        if (this.InputBudgetTokens <= 0)
        {
            return true;
        }

        var threshold = (int)(this.InputBudgetTokens * CompactionBudgetFraction);
        var transcriptTokens = ReviewContextBudget.EstimateMessagesTokens(this.TokenizerName, messagesToCompact);
        return transcriptTokens > threshold;
    }

    /// <summary>
    ///     Builds the retained tool-evidence message re-injected into later turns, or <see langword="null" /> when
    ///     no evidence has been retained. Rendered as a single user message so it stays out of the durable system
    ///     prefix (which must remain byte-stable for prefix caching).
    /// </summary>
    public ChatMessage? BuildRetainedEvidenceMessage()
    {
        if (this.retainedEvidenceOrder.Count == 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(
            "Evidence already gathered in earlier steps of this review. Reuse it and do NOT call tools to re-fetch " +
            "the same content:\n");
        foreach (var key in this.retainedEvidenceOrder)
        {
            builder.Append("\n=== ").Append(key).Append(" ===\n").Append(this.retainedEvidence[key]).Append('\n');
        }

        return new ChatMessage(ChatRole.User, builder.ToString());
    }

    /// <summary>
    ///     Captures tool results that are about to be dropped by compaction into the retained-evidence store, keyed
    ///     by tool name and primary path argument. Results still present in <paramref name="keptTail" /> are skipped
    ///     so they are not rendered twice in the same turn.
    /// </summary>
    private void RetainToolEvidenceFromCompaction(
        IReadOnlyList<ChatMessage> compactedMessages,
        IReadOnlyList<ChatMessage> keptTail)
    {
        var callInfo = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        foreach (var message in compactedMessages)
        {
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                if (!string.IsNullOrEmpty(call.CallId))
                {
                    callInfo[call.CallId] = call;
                }
            }
        }

        foreach (var message in compactedMessages)
        {
            if (keptTail.Contains(message))
            {
                continue;
            }

            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is not string content || string.IsNullOrWhiteSpace(content))
                {
                    continue;
                }

                callInfo.TryGetValue(result.CallId, out var call);
                this.AddRetainedEvidence(BuildEvidenceKey(call), content);
            }
        }
    }

    private void AddRetainedEvidence(string key, string content)
    {
        if (this.retainedEvidence.ContainsKey(key) ||
            this.retainedEvidenceOrder.Count >= this.MaxRetainedEvidenceEntries)
        {
            return;
        }

        var remaining = this.MaxRetainedEvidenceChars - this.retainedEvidenceChars;
        if (remaining < 256)
        {
            return;
        }

        if (content.Length > remaining)
        {
            const string marker = "\n[retained evidence truncated to fit budget]";

            // Reserve room for the marker before slicing so the stored string (content + marker) fits within the
            // remaining budget. Slicing to the full remaining first and then appending the marker would push the
            // stored length — and thus retainedEvidenceChars — past MaxRetainedEvidenceChars.
            var allowed = Math.Max(0, remaining - marker.Length);
            var cut = allowed;
            if (cut > 0 && char.IsHighSurrogate(content[cut - 1]))
            {
                cut--;
            }

            content = content[..cut] + marker;
        }

        this.retainedEvidence[key] = content;
        this.retainedEvidenceOrder.Add(key);
        this.retainedEvidenceChars += content.Length;
    }

    private static string BuildEvidenceKey(FunctionCallContent? call)
    {
        var name = call?.Name is { Length: > 0 } toolName ? toolName : "tool";
        if (call?.Arguments is { Count: > 0 } arguments)
        {
            foreach (var candidate in PathArgumentNames)
            {
                if (arguments.TryGetValue(candidate, out var value) && value is not null)
                {
                    return $"{name}:{value}";
                }
            }

            // Order by key so equivalent argument sets produce the same dedup key regardless of dictionary
            // enumeration order, which is not guaranteed to be stable.
            return $"{name}:{string.Join(",", arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"))}";
        }

        return name;
    }

    /// <summary>Records one turn's context-submission metadata.</summary>
    public void RecordTurn(
        ReviewTurnContextStrategy strategy,
        string? newInputSummary,
        long? inputTokens,
        long? outputTokens)
    {
        var usedRemoteConversation = this.Session.Mode == AgentReviewSessionMode.ProviderManagedSession &&
                                     !string.IsNullOrWhiteSpace(this.Session.RemoteConversationId);
        AgentReviewPromptMode promptMode;
        if (usedRemoteConversation)
        {
            promptMode = this.Iteration == 1
                ? AgentReviewPromptMode.InitialBind
                : AgentReviewPromptMode.CurrentPromptOnly;
        }
        else if (this.Session.Mode == AgentReviewSessionMode.StatelessReplay)
        {
            promptMode = AgentReviewPromptMode.FullReplayFallback;
        }
        else
        {
            promptMode = this.Session.ActivePromptMode;
        }

        var turn = new TurnContextSubmission(
            this.Iteration,
            strategy,
            this.Session.Mode,
            newInputSummary,
            this.ReplayedPayloadSummary,
            this.CompactedPayloadSummary,
            inputTokens,
            outputTokens,
            this.Session.ContinuationHandle?.HandleValue,
            this.Session.ContinuationHandle?.ProviderSessionId,
            this.Session.ContinuationHandle?.ProviderResponseId,
            DateTimeOffset.UtcNow,
            promptMode,
            usedRemoteConversation,
            !usedRemoteConversation,
            this.Session.RemoteConversationId);
        this.TurnHistory.Add(turn);
        this.Session = this.Session with
        {
            ActivePromptMode = promptMode,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>Downgrades the session to a safer mode and records the fallback.</summary>
    public void RecordFallback(AgentReviewSessionMode toMode, string reason, string preservedState)
    {
        if (this.Session.Mode == toMode)
        {
            return;
        }

        var fallbacks = this.Session.Fallbacks.ToList();
        fallbacks.Add(
            new SessionFallbackRecord(
                Guid.NewGuid().ToString("n"),
                this.Session.Mode,
                toMode,
                reason,
                this.Iteration,
                preservedState,
                DateTimeOffset.UtcNow));

        this.Session = this.Session with
        {
            Mode = toMode,
            Status = AgentReviewSessionStatus.Downgraded,
            Fallbacks = fallbacks.AsReadOnly(),
            ContinuationHandle = null,
            ActivePromptMode = AgentReviewPromptMode.FullReplayFallback,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
        this.ProviderContinuationToken = null;
    }

    /// <summary>Marks the session as successfully completed.</summary>
    public void MarkCompleted()
    {
        this.Session = this.Session with
        {
            Status = AgentReviewSessionStatus.Completed,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>Marks the session as failed.</summary>
    public void MarkFailed()
    {
        this.Session = this.Session with
        {
            Status = AgentReviewSessionStatus.Failed,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    private static string DescribeReplay(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return "none";
        }

        var parts = messages.Select(message => message.Role == ChatRole.Tool
                ? "tool_result"
                : $"{message.Role.Value}:{SummarizeText(message.Text)}")
            .ToArray();
        return string.Join(" | ", parts);
    }

    private static string SummarizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "empty";
        }

        const int maxLength = 80;
        var normalized = text.Replace('\n', ' ').Trim();
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength] + "...";
    }

    private static List<ChatMessage> GetReplayTail(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var latestMessage = messages[^1];
        if (latestMessage.Role == ChatRole.System)
        {
            return [];
        }

        var replayTail = new List<ChatMessage>();
        if (latestMessage.Role == ChatRole.Tool &&
            messages.Count >= 2 &&
            messages[^2].Role == ChatRole.Assistant &&
            messages[^2].Contents.OfType<FunctionCallContent>().Any())
        {
            replayTail.Add(messages[^2]);
        }

        replayTail.Add(latestMessage);
        return replayTail;
    }
}

/// <summary>A point-in-time snapshot of confidence scores captured at a specific loop iteration.</summary>
/// <param name="Iteration">Loop iteration number at which the snapshot was taken.</param>
/// <param name="Scores">Individual concern confidence scores.</param>
/// <param name="RecordedAt">UTC timestamp at which the snapshot was recorded.</param>
internal sealed record ConfidenceSnapshot(
    int Iteration,
    IReadOnlyList<ConfidenceScore> Scores,
    DateTimeOffset RecordedAt);
