// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Declaration;
using Microsoft.Extensions.AI;

namespace MeisterDev.Ai.Providers.AnthropicAddIn.Tests;

/// <summary>
///     The streamed answers of the Messages API, replayed from the event sequences of Anthropic's streaming documentation:
///     what reaches the caller while the model writes, what a tool loop can send back, and how a broken stream ends.
/// </summary>
public sealed class AnthropicStreamingTests
{
    private static readonly ProviderModelDescriptor Model =
        new(Guid.NewGuid(), "claude-opus-5-5", [ProviderDeclaredProtocolModes.Auto, AnthropicProviderDriver.MessagesProtocol]);

    private const string Start =
        """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","content":[],"model":"claude-opus-5-5-20260901","stop_reason":null,"usage":{"input_tokens":472,"cache_read_input_tokens":2000,"cache_creation_input_tokens":30,"output_tokens":2}}}""";

    private const string Stop = """{"type":"message_stop"}""";

    private static readonly string[] ToolAnswer =
    [
        Start,
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"I need "}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"the weather."}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"EqQBCg=="}}""",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"opaque"}}""",
        """{"type":"content_block_stop","index":1}""",
        """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}""",
        """{"type":"ping"}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"Let's "}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"check."}}""",
        """{"type":"content_block_stop","index":2}""",
        """{"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_1","name":"get_weather","input":{}}}""",
        """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":""}}""",
        """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"location\": \"San"}}""",
        """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":" Francisco\"}"}}""",
        """{"type":"content_block_stop","index":3}""",
        """{"type":"content_block_start","index":4,"content_block":{"type":"tool_use","id":"toolu_2","name":"get_time","input":{}}}""",
        """{"type":"content_block_stop","index":4}""",
        """{"type":"an_event_of_a_later_version","index":4}""",
        """{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":89}}""",
        Stop,
    ];

    [Fact]
    public async Task TheTextReachesTheCallerWhileTheModelStillWrites()
    {
        var pipe = new Pipe();
        var wire = new StreamingEndpoint(new StreamContent(pipe.Reader.AsStream()));
        await using var updates = Client(wire).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).GetAsyncEnumerator();

        await WriteAsync(
            pipe.Writer, Start, """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}""");
        Assert.True(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(("Hello", "msg_1", "claude-opus-5-5-20260901"), (updates.Current.Text, updates.Current.ResponseId, updates.Current.ModelId));

        await WriteAsync(pipe.Writer, """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":15}}""", Stop);
        Assert.True(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ChatFinishReason.Stop, updates.Current.FinishReason);

        // The answer ends with its last event, also when the connection stays open.
        Assert.False(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(wire.Bodies.Single().GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task TheUpdatesAddUpToTheCompleteAnswer()
    {
        var response = await Client(Replays(ToolAnswer)).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        var message = Assert.Single(response.Messages);
        Assert.Equal("Let's check.", response.Text);
        Assert.Equal("I need the weather.", string.Concat(message.Contents.OfType<TextReasoningContent>().Select(content => content.Text)));
        var calls = message.Contents.OfType<FunctionCallContent>().ToList();
        Assert.Equal([("toolu_1", "get_weather"), ("toolu_2", "get_time")], calls.Select(call => (call.CallId, call.Name)));
        Assert.Equal("San Francisco", calls[0].Arguments!["location"]!.ToString());
        Assert.Empty(calls[1].Arguments!);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
    }

    // Each event states the counts of the answer so far, and ToChatResponse adds up every usage of the stream.
    [Fact]
    public async Task TheUsageIsCountedOnce()
    {
        var response = await Client(Replays(ToolAnswer)).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        var usage = new AnthropicProviderDriver().ReadUsage(response.Usage);
        Assert.Equal((472 + 2000 + 30, 89, 2000), (usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens));
    }

    // Anthropic refuses the next request of a tool loop when a thinking block comes back without its signature.
    [Fact]
    public async Task TheNextRequestHandsTheThinkingBlocksBackUnaltered()
    {
        var wire = Replays(ToolAnswer, ToolAnswer);
        var client = Client(wire);
        var answer = await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        await client.GetStreamingResponseAsync(
            [
                new ChatMessage(ChatRole.User, "hello"), .. answer.Messages,
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("toolu_1", "sunny"), new FunctionResultContent("toolu_2", "noon")]),
            ])
            .ToChatResponseAsync();

        var blocks = wire.Bodies[1].GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(["thinking", "redacted_thinking", "text", "tool_use", "tool_use"], blocks.Select(block => block.GetProperty("type").GetString()));
        Assert.Equal(("I need the weather.", "EqQBCg=="), (blocks[0].GetProperty("thinking").GetString(), blocks[0].GetProperty("signature").GetString()));
        Assert.Equal("opaque", blocks[1].GetProperty("data").GetString());
        Assert.Equal("San Francisco", blocks[3].GetProperty("input").GetProperty("location").GetString());
    }

    [Fact]
    public async Task AToolCallThatTheOutputLimitCutCarriesItsParseError()
    {
        var wire = Replays(
        [
            Start, """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"get_weather","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"location\": \"San"}}""",
            """{"type":"content_block_stop","index":0}""", """{"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":8}}""",
            Stop,
        ]);

        var response = await Client(wire).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        var call = Assert.IsType<FunctionCallContent>(Assert.Single(response.Messages[0].Contents));
        Assert.NotNull(call.Exception);
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
    }

    [Theory]
    [InlineData("overloaded_error", 529, true)]
    [InlineData("rate_limit_error", 429, true)]
    [InlineData("api_error", 500, true)]
    [InlineData("invalid_request_error", 400, false)]
    public async Task AnErrorInTheStreamHasTheVerdictOfItsStatus(string type, int status, bool transient)
    {
        var wire = Replays([Start, $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"Overloaded"}}"""]);

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ReadAsync(wire));

        var verdict = new AnthropicProviderDriver().ClassifyRuntimeFailure(failure);
        Assert.Equal((status, transient, "Overloaded"), ((int)failure.StatusCode!, verdict.IsTransient, verdict.ProviderMessage));
    }

    [Fact]
    public async Task ARefusedRequestCarriesItsStatusAndMessage()
    {
        var wire = new StreamingEndpoint(new StringContent("""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}"""))
        {
            Status = HttpStatusCode.Unauthorized,
        };

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ReadAsync(wire));

        Assert.Equal(
            (HttpStatusCode.Unauthorized, "invalid x-api-key"),
            (failure.StatusCode, new AnthropicProviderDriver().ClassifyRuntimeFailure(failure).ProviderMessage));
    }

    // The part that arrived must not pass for the complete answer.
    [Fact]
    public async Task AStreamThatBreaksOffRaisesAnError()
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(Replays(ToolAnswer[..^1])));

        Assert.True(new AnthropicProviderDriver().ClassifyRuntimeFailure(failure).IsTransient);
    }

    // Without the end of its block, the tool call would be missing from an answer that looks complete.
    [Fact]
    public async Task AnAnswerThatEndsInsideAToolCallRaisesAnError()
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(Replays([Start, .. ToolAnswer[13..17], Stop])));

        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
    }

    // The start of a thinking block can already hold text.
    [Fact]
    public async Task TheThinkingOfTheStartOfABlockReachesTheCaller()
    {
        var response = await Client(
                Replays(
                [
                    Start, """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"First. ","signature":""}}""",
                    """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Second."}}""",
                    """{"type":"content_block_stop","index":0}""", Stop,
                ]))
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")])
            .ToChatResponseAsync();

        var thinking = Assert.Single(response.Messages).Contents.OfType<TextReasoningContent>().ToList();
        Assert.Equal("First. Second.", string.Concat(thinking.Select(content => content.Text)));
        Assert.Contains("First. Second.", thinking[^1].ProtectedData, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task AnEventThatIsNoJsonObjectRaisesAProviderError(string data)
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(Replays([Start, data, Stop])));

        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
    }

    private static async Task ReadAsync(StreamingEndpoint wire) =>
        await Client(wire).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

    private static AnthropicMessagesChatClient Client(StreamingEndpoint wire) =>
        new(
            new FakeProviderHostContext(wire).Http,
            new ProviderEndpoint("meisterdev/anthropic", "https://api.anthropic.com/v1", AnthropicProviderDriver.ApiKeyAuth, "sk-ant-key"),
            Model);

    private static StreamingEndpoint Replays(params string[][] answers) => new([.. answers.Select(events => new StringContent(Events(events)))]);

    private static string Events(params string[] events) =>
        string.Concat(events.Select(data => $"event: {TypeOf(data)}\ndata: {data}\n\n"));

    private static string? TypeOf(string data) => data.StartsWith('{') ? JsonDocument.Parse(data).RootElement.GetProperty("type").GetString() : "message";

    private static async Task WriteAsync(PipeWriter writer, params string[] events) => await writer.WriteAsync(Encoding.UTF8.GetBytes(Events(events)));

    private sealed class StreamingEndpoint(params HttpContent[] answers) : HttpMessageHandler
    {
        private int _next;

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement);
            return new HttpResponseMessage(this.Status) { Content = answers[this._next++] };
        }
    }
}
