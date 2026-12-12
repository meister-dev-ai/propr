// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication;

/// <summary>
///     AI-judged same-defect-class decision for the semantic deduplicator. It resolves an independent judging
///     model bound to <see cref="AiPurpose.ReviewVerification" /> — the same binding idiom the evidence-backed
///     verifier uses — and asks a skeptical bounded call whether two findings describe the same defect. It is
///     degraded-safe and conservative: any missing binding, parse failure, or exception returns
///     <see langword="false" />, so the deduplicator keeps both findings rather than risk merging distinct bugs.
///     An embeddings-based judge is an alternative implementation of the same interface. Each judgment reports the
///     tokens of its call, so the job's totals and cost include the judge.
/// </summary>
public sealed class AiFindingMergeJudge(IAiRuntimeResolver? aiRuntimeResolver = null) : ISpendReportingFindingMergeJudge
{
    private const int MaxMessageChars = 1200;

    private static readonly FindingMergeJudgment KeepBoth = new(false, null);

    /// <inheritdoc />
    public async Task<bool> AreSameDefectClassAsync(
        CandidateReviewFinding first,
        CandidateReviewFinding second,
        Guid clientId,
        CancellationToken ct = default)
    {
        return (await this.JudgeAsync(first, second, clientId, ct).ConfigureAwait(false)).SameDefectClass;
    }

    /// <inheritdoc />
    public async Task<FindingMergeJudgment> JudgeAsync(
        CandidateReviewFinding first,
        CandidateReviewFinding second,
        Guid clientId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        if (aiRuntimeResolver is null || clientId == Guid.Empty)
        {
            return KeepBoth;
        }

        try
        {
            var runtime = await aiRuntimeResolver
                .ResolveChatRuntimeAsync(clientId, AiPurpose.ReviewVerification, ct)
                .ConfigureAwait(false);

            var response = await runtime.ChatClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, BuildSystemPrompt()),
                    new ChatMessage(ChatRole.User, BuildUserMessage(first, second)),
                ],
                new ChatOptions { ModelId = runtime.Model.RemoteModelId },
                ct).ConfigureAwait(false);

            return new FindingMergeJudgment(ParseSameDefect(response.Text), MeasureSpend(runtime, response));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Degraded-safe: when the judgment cannot be made, keep both findings.
            return KeepBoth;
        }
    }

    // A response without a usage payload extracts as all-zero. It is not reported, because a breakdown line with
    // zero tokens would state that the call was free.
    private static ModelCallSpend? MeasureSpend(IResolvedAiChatRuntime runtime, ChatResponse response)
    {
        var usage = AiTokenUsageExtractor.FromResponse(response);
        if (usage.InputTokens <= 0 && usage.OutputTokens <= 0)
        {
            return null;
        }

        return new ModelCallSpend(
            runtime.Model.RemoteModelId,
            runtime.LogicalModelName,
            usage.InputTokens,
            usage.OutputTokens,
            usage.CachedInputTokens,
            usage.CacheWriteTokens,
            usage.ReasoningTokens);
    }

    private static string BuildSystemPrompt()
    {
        return "You are a strict code-review de-duplication judge. You are given two review findings that both "
               + "point at the same file and effectively the same lines. Decide whether they describe the SAME "
               + "underlying defect (one issue reported twice) or TWO DISTINCT defects that merely share vocabulary "
               + "or location. Answer SAME only when a single fix would resolve both. If they are different defects, "
               + "or you are unsure, answer DIFFERENT. Respond with ONLY a JSON object and nothing else: "
               + "{\"verdict\":\"same|different\",\"reason\":\"<one short sentence>\"}.";
    }

    private static string BuildUserMessage(CandidateReviewFinding first, CandidateReviewFinding second)
    {
        return $"FINDING A ({Describe(first)}):\n{Truncate(first.Message)}\n\n"
               + $"FINDING B ({Describe(second)}):\n{Truncate(second.Message)}";
    }

    private static string Describe(CandidateReviewFinding finding)
    {
        var line = finding.LineNumber?.ToString() ?? "(unknown)";
        return $"{finding.FilePath}:{line} severity={finding.Severity}";
    }

    private static string Truncate(string value)
    {
        return value.Length <= MaxMessageChars ? value : value[..MaxMessageChars];
    }

    private static bool ParseSameDefect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("verdict", out var verdictEl)
                || verdictEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return string.Equals(verdictEl.GetString()?.Trim(), "same", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
