// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MeisterDev.Ai.Providers.Drivers;
using Microsoft.Extensions.AI;

namespace MeisterDev.Ai.Providers.AnthropicAddIn;

/// <summary>Translates the events of one streamed Messages API answer into chat updates.</summary>
/// <remarks>
///     Text and thinking go out as they arrive. A tool call goes out when its block ends, because its input arrives as
///     pieces of a JSON document that is complete only then. The usage goes out once, with the end of the answer: the
///     counts of each event cover the answer so far, and a caller adds up every usage that a stream carries.
/// </remarks>
/// <param name="requestedModelId">The model id of the request, which stands for a model id that the answer leaves out.</param>
internal sealed class AnthropicMessageStream(string requestedModelId)
{
    private readonly Dictionary<int, OpenBlock> _blocks = [];
    private readonly JsonObject _usage = new();
    private string _modelId = requestedModelId;
    private string? _responseId;
    private string? _stopReason;

    /// <summary>Whether the answer reached its <c>message_stop</c> event.</summary>
    public bool Ended { get; private set; }

    /// <summary>Reads one event.</summary>
    /// <param name="payload">The data of the event.</param>
    /// <returns>The update for the caller, or null when the event holds nothing for it, such as a <c>ping</c>.</returns>
    /// <exception cref="HttpRequestException">The answer ended while a tool call or a thinking block was incomplete.</exception>
    /// <exception cref="AnthropicRequestRefusedException">The event reports that Anthropic ended the answer with an error.</exception>
    public ChatResponseUpdate? Read(JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        switch (AnthropicMessagesChatClient.AsText(payload["type"]))
        {
            case "message_start" when payload["message"] is JsonObject message:
                this._modelId = AnthropicMessagesChatClient.AsText(message["model"]) ?? this._modelId;
                this._responseId = AnthropicMessagesChatClient.AsText(message["id"]);
                this.Count(message["usage"] as JsonObject);
                return null;

            case "content_block_start" when payload["content_block"] is JsonObject block:
                this._blocks[IndexOf(payload)] = new OpenBlock((JsonObject)block.DeepClone());
                return AnthropicMessagesChatClient.AsText(block["text"]) is { Length: > 0 } text ? this.Update(new TextContent(text))
                    : AnthropicMessagesChatClient.AsText(block["thinking"]) is { Length: > 0 } thinking ? this.Update(new TextReasoningContent(thinking))
                    : null;

            case "content_block_delta" when payload["delta"] is JsonObject delta && this._blocks.TryGetValue(IndexOf(payload), out var open):
                return this.ReadDelta(open, delta);

            case "content_block_stop" when this._blocks.Remove(IndexOf(payload), out var closed):
                return Complete(closed) is { } content ? this.Update(content) : null;

            case "message_delta":
                this._stopReason = AnthropicMessagesChatClient.AsText((payload["delta"] as JsonObject)?["stop_reason"]) ?? this._stopReason;
                this.Count(payload["usage"] as JsonObject);
                return null;

            // The text of an open block already went out. A tool call or a signature of an open block is missing, so the
            // answer is not complete.
            case "message_stop" when this._blocks.Values.Any(block => AnthropicMessagesChatClient.AsText(block.Block["type"]) != "text"):
                throw new HttpRequestException("Anthropic's answer ended inside a content block.", null, HttpStatusCode.BadGateway);

            case "message_stop":
                this.Ended = true;
                var last = this._usage.Count == 0
                    ? this.Update()
                    : this.Update(new UsageContent(AnthropicMessagesChatClient.ToUsage(this._usage)!));
                last.FinishReason = AnthropicMessagesChatClient.ToFinishReason(this._stopReason);
                return last;

            case "error":
                var body = payload.ToJsonString();
                throw new AnthropicRequestRefusedException(
                    $"Anthropic ended the answer with an error: {AnthropicMessagesChatClient.DescribeError(body)}",
                    StatusOf(AnthropicMessagesChatClient.AsText((payload["error"] as JsonObject)?["type"])),
                    DriverFailureMapper.ReadProviderMessage(body));

            // Anthropic adds event types over time, and a client has to skip the ones that it does not know.
            default:
                return null;
        }
    }

    private ChatResponseUpdate? ReadDelta(OpenBlock open, JsonObject delta)
    {
        switch (AnthropicMessagesChatClient.AsText(delta["type"]))
        {
            case "text_delta" when AnthropicMessagesChatClient.AsText(delta["text"]) is { Length: > 0 } text:
                return this.Update(new TextContent(text));

            case "thinking_delta" when AnthropicMessagesChatClient.AsText(delta["thinking"]) is { Length: > 0 } thinking:
                open.Pieces.Append(thinking);
                return this.Update(new TextReasoningContent(thinking));

            case "signature_delta":
                open.Block["signature"] = AnthropicMessagesChatClient.AsText(delta["signature"]);
                return null;

            case "input_json_delta":
                open.Pieces.Append(AnthropicMessagesChatClient.AsText(delta["partial_json"]));
                return null;

            default:
                return null;
        }
    }

    // The thinking text went out with its pieces. The end of the block adds the complete block with its signature, which the
    // next request has to hand back unaltered.
    private static AIContent? Complete(OpenBlock closed)
    {
        var block = closed.Block;
        switch (AnthropicMessagesChatClient.AsText(block["type"]))
        {
            case "thinking":
                block["thinking"] = AnthropicMessagesChatClient.AsText(block["thinking"]) + closed.Pieces;
                return new TextReasoningContent(string.Empty) { ProtectedData = block.ToJsonString() };

            case "redacted_thinking":
                return new TextReasoningContent(string.Empty) { ProtectedData = block.ToJsonString() };

            case "tool_use":
                // An answer that ran into its output limit can end inside the input. The call then carries the parse
                // error, so a caller can tell it from a call without arguments.
                return FunctionCallContent.CreateFromParsedArguments(
                    closed.Pieces.Length > 0 ? closed.Pieces.ToString() : block["input"]?.ToJsonString() ?? "{}",
                    AnthropicMessagesChatClient.AsText(block["id"]) ?? string.Empty,
                    AnthropicMessagesChatClient.AsText(block["name"]) ?? string.Empty,
                    static input => AnthropicMessagesChatClient.ToArguments(JsonNode.Parse(input)));

            default:
                return null;
        }
    }

    // The counts are cumulative, and a later event can leave out the counts that did not change.
    private void Count(JsonObject? usage)
    {
        foreach (var (name, value) in usage ?? [])
        {
            if (value is JsonValue)
            {
                this._usage[name] = value.DeepClone();
            }
        }
    }

    private ChatResponseUpdate Update(params IList<AIContent> contents) =>
        new(ChatRole.Assistant, contents) { ModelId = this._modelId, ResponseId = this._responseId, MessageId = this._responseId };

    private static int IndexOf(JsonObject payload) =>
        payload["index"] is JsonValue value && value.TryGetValue<int>(out var index) ? index : 0;

    // The stream already answered with HTTP 200, so the status that decides on a retry comes from the type of the error.
    private static HttpStatusCode StatusOf(string? errorType) => errorType switch
    {
        "invalid_request_error" => HttpStatusCode.BadRequest,
        "authentication_error" => HttpStatusCode.Unauthorized,
        "billing_error" => HttpStatusCode.PaymentRequired,
        "permission_error" => HttpStatusCode.Forbidden,
        "not_found_error" => HttpStatusCode.NotFound,
        "request_too_large" => HttpStatusCode.RequestEntityTooLarge,
        "rate_limit_error" => HttpStatusCode.TooManyRequests,
        "timeout_error" => HttpStatusCode.GatewayTimeout,
        "overloaded_error" => (HttpStatusCode)529,
        _ => HttpStatusCode.InternalServerError,
    };

    private sealed class OpenBlock(JsonObject block)
    {
        public JsonObject Block { get; } = block;

        public StringBuilder Pieces { get; } = new();
    }
}
