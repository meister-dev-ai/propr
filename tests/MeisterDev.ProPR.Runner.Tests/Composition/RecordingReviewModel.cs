// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Runner.Tests.Composition;

/// <summary>
///     A model with fixed answers that records every request. It recognises the stage of a request by the system prompt, so a
///     review passes every stage and the answers never depend on chance.
/// </summary>
internal sealed partial class RecordingReviewModel : IChatClient
{
    private const string PullRequestWideFinding =
        """
        {"id":"candidate-001","message":"`Order` and `Basket` each compute a total without the discount, so the two pages agree on a wrong amount.","severity":"warning","category":"cross_cutting","confidence":{"concern":"cross_file_reasoning","score":90},"supporting_files":["src/Order.cs","src/Basket.cs"],"file_path":"src/Order.cs","line_number":4}
        """;

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentQueue<(string Stage, string Text)> _requests = new();

    private int _judgmentsCut;

    /// <summary>Whether the model ends its first answer to the evidence judge at the token limit, without text.</summary>
    internal bool CutsTheFirstJudgment { get; init; }

    /// <summary>The requests as text, sorted, because the review sends some of them at the same time.</summary>
    internal IReadOnlyList<string> Requests => [.. this._requests.Select(request => request.Text).Order(StringComparer.Ordinal)];

    /// <summary>The stages that asked the model.</summary>
    internal IReadOnlyList<string> Stages => [.. this._requests.Select(request => request.Stage).Distinct().Order(StringComparer.Ordinal)];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var conversation = messages.ToList();
        var system = string.Join('\n', conversation.Where(message => message.Role == ChatRole.System).Select(message => message.Text));
        var (stage, answer) = Answer(string.Join('\n', options?.Instructions, system), conversation);
        this._requests.Enqueue((stage, GeneratedId().Replace(Describe(stage, conversation, options), "<id>")));
        var cut = this.CutsTheFirstJudgment && stage == "evidence judge" && Interlocked.Exchange(ref this._judgmentsCut, 1) == 0;

        return Task.FromResult(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, cut ? string.Empty : answer))
            {
                FinishReason = cut ? ChatFinishReason.Length : ChatFinishReason.Stop,
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10, TotalTokenCount = 110 },
            });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        var response = await this.GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static (string Stage, string Answer) Answer(string system, List<ChatMessage> conversation)
    {
        if (system.Contains("triage classifier", StringComparison.Ordinal))
        {
            return ("triage", """{"tier":"high","securityEscalate":false,"why":"Changes a calculation."}""");
        }

        if (system.Contains("strict code-review verifier", StringComparison.Ordinal))
        {
            return (
                system.Contains("separate contradiction check", StringComparison.Ordinal) ? "contradiction check" : "evidence judge",
                """{"verdict":"confirmed","finding_kind":"defect","reason":"The code shows it.","source_quotes":["return total;"]}""");
        }

        if (system.Contains("comment relevance adjudicator", StringComparison.Ordinal))
        {
            return ("comment relevance", """{"decisions":[{"index":0,"decision":"Keep","reasonCodes":["actionable"]}]}""");
        }

        if (system.Contains("group the findings of one code review by root cause", StringComparison.Ordinal))
        {
            return ("root causes", """{"groups":[]}""");
        }

        if (system.Contains("de-duplication judge", StringComparison.Ordinal))
        {
            return ("duplicate judge", """{"verdict":"different","reason":"Each needs its own fix."}""");
        }

        if (system.Contains("per-file review summaries", StringComparison.Ordinal))
        {
            return ("synthesis", """{"summary":"Two files change the total.","summary_finding_ids":[],"cross_cutting_concerns":[]}""");
        }

        if (system.Contains("Stage A of a PR-wide agentic review", StringComparison.Ordinal))
        {
            return (
                "pull-request-wide plan",
                """
                {"plan_id":"plan","concerns":["Both totals ignore the discount."],"changed_areas":["src"],"investigation_tasks":[{"id":"task","task_type":"concern","concern":"Both totals ignore the discount.","seed_file_paths":["src/Order.cs","src/Basket.cs"],"allowed_tools":["get_file_content"],"max_tool_calls":1}]}
                """);
        }

        if (system.Contains("Stage B of a PR-wide agentic review", StringComparison.Ordinal))
        {
            return ("pull-request-wide investigation",
                $$"""{"status":"completed","evidence":[],"candidate_findings":[{{PullRequestWideFinding}}],"degraded":false}""");
        }

        if (system.Contains("Stage C of a PR-wide agentic review", StringComparison.Ordinal))
        {
            return ("pull-request-wide synthesis", $$"""{"summary":"Both totals ignore the discount.","candidate_findings":[{{PullRequestWideFinding}}]}""");
        }

        if (system.Contains("\"loop_complete\"", StringComparison.Ordinal) || system.Contains("You are reviewing **", StringComparison.Ordinal))
        {
            var file = ReviewedFile().Match(string.Join('\n', conversation.Select(message => message.Text))).Value;
            return (
                "file review",
                $$"""
                  {"summary":"The total ignores the discount.","comments":[{"file_path":"{{file}}","line_number":4,"severity":"error","message":"`Total` returns the sum without the discount, so `OrderPage.cs` and `Invoice.cs` show too high an amount. Subtract `discount` before the return."}],"confidence_evaluations":[{"concern":"correctness","confidence":90}],"investigation_complete":true,"loop_complete":true}
                  """);
        }

        return ("other", "{}");
    }

    private static string Describe(string stage, List<ChatMessage> conversation, ChatOptions? options) => JsonSerializer.Serialize(
        new
        {
            stage,
            model = options?.ModelId,
            options?.Temperature,
            options?.TopP,
            options?.MaxOutputTokens,
            options?.Instructions,
            reasoning = options?.Reasoning?.ToString(),
            effort = options?.Reasoning?.Effort?.ToString(),
            toolMode = options?.ToolMode?.ToString(),
            responseFormat = options?.ResponseFormat is ChatResponseFormatJson json ? json.Schema?.ToString() ?? "json" : options?.ResponseFormat?.ToString(),
            tools = options?.Tools?.OfType<AIFunctionDeclaration>().Select(tool => new { tool.Name, tool.Description, tool.JsonSchema }),
            additional = options?.AdditionalProperties?.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}={entry.Value}"),
            messages = conversation.Select(message => new { role = message.Role.Value, contents = message.Contents.Select(Describe) }),
        },
        Indented);

    private static string Describe(AIContent content) => content switch
    {
        TextContent text => text.Text,
        FunctionCallContent call => $"call {call.Name} {JsonSerializer.Serialize(call.Arguments)}",
        FunctionResultContent result => $"result {JsonSerializer.Serialize(result.Result)}",
        _ => content.GetType().Name,
    };

    /// <summary>The identifiers that each review creates anew, such as the markers around quoted text.</summary>
    // The review marks the borders of untrusted text and the ids of findings with random values.
    [GeneratedRegex("(?<=(?:PULL REQUEST TEXT|VERIFICATION DATA) |finding-pf-)[0-9a-f]{32}")]
    private static partial Regex GeneratedId();

    [GeneratedRegex(@"src/\w+\.cs")]
    private static partial Regex ReviewedFile();
}
