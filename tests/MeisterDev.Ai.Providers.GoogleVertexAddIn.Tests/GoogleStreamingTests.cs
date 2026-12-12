// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using MeisterDev.Ai.Providers.Contracts;
using MeisterDev.Ai.Providers.Declaration;
using Microsoft.Extensions.AI;

namespace MeisterDev.Ai.Providers.GoogleVertexAddIn.Tests;

/// <summary>
///     The streamed answers of streamGenerateContent: where the request goes, what reaches the caller while the model
///     writes, what a tool loop can send back, and how a broken stream ends.
/// </summary>
public sealed class GoogleStreamingTests
{
    private static readonly string[] ToolAnswer =
    [
        """{"candidates":[{"content":{"role":"model","parts":[{"text":"Weigh it","thought":true}]},"index":0}],"usageMetadata":{"promptTokenCount":40,"cachedContentTokenCount":10,"thoughtsTokenCount":3},"modelVersion":"gemini-3.8-pro-002","responseId":"r1"}""",
        """{"candidates":[{"content":{"role":"model","parts":[{"text":"Let me "}]},"index":0}],"usageMetadata":{"promptTokenCount":40,"cachedContentTokenCount":10,"candidatesTokenCount":2,"thoughtsTokenCount":7},"modelVersion":"gemini-3.8-pro-002","responseId":"r1"}""",
        """{"candidates":[{"content":{"role":"model","parts":[{"text":"check."},{"functionCall":{"id":"call-1","name":"get_weather","args":{"location":"Vienna"}},"thoughtSignature":"c2ln"}]},"index":0}],"modelVersion":"gemini-3.8-pro-002","responseId":"r1"}""",
        """{"candidates":[{"content":{"role":"model","parts":[]},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":40,"cachedContentTokenCount":10,"candidatesTokenCount":9,"thoughtsTokenCount":7},"modelVersion":"gemini-3.8-pro-002","responseId":"r1"}""",
    ];

    [Theory]
    [InlineData("https://generativelanguage.googleapis.com", null, "/v1beta/models/gemini-3.8-pro:streamGenerateContent")]
    [InlineData(
        "https://europe-west1-aiplatform.googleapis.com", "acme",
        "/v1/projects/acme/locations/europe-west1/publishers/google/models/gemini-3.8-pro:streamGenerateContent")]
    public async Task TheStreamComesFromTheStreamingMethodAsServerSentEvents(string baseUrl, string? project, string expectedPath)
    {
        var wire = Replays(ToolAnswer);
        var endpoint = Endpoint(baseUrl) with
        {
            DefaultQueryParams = project is null ? new Dictionary<string, string> { ["tag"] = "a" } : new Dictionary<string, string> { ["project"] = project },
        };

        await Client(wire, endpoint).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        var address = Assert.Single(wire.Addresses);
        Assert.Equal(expectedPath, address.AbsolutePath);
        Assert.Contains("alt=sse", address.Query.TrimStart('?').Split('&'));
        Assert.Equal(project is null, address.Query.Contains("tag=a", StringComparison.Ordinal));
    }

    // A gateway can route by a parameter of the base address, and a default parameter can set another form of the answer.
    [Fact]
    public async Task TheStreamKeepsTheQueryOfTheEndpointAndAsksForServerSentEvents()
    {
        var wire = Replays(ToolAnswer);
        var endpoint = Endpoint("https://gateway.example.com/google?tenant=acme") with
        {
            DefaultQueryParams = new Dictionary<string, string> { ["alt"] = "json", ["tag"] = "a" },
        };

        await Client(wire, endpoint).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        Assert.Equal(["alt=sse", "tag=a", "tenant=acme"], Assert.Single(wire.Addresses).Query.TrimStart('?').Split('&').Order(StringComparer.Ordinal));
    }

    // A stop of the caller ends the read that waits for the next part of the answer.
    [Fact]
    public async Task ACancellationEndsTheWaitForTheNextPart()
    {
        var pipe = new Pipe();
        using var cancellation = new CancellationTokenSource();
        await using var updates = Client(new StreamingEndpoint(new StreamContent(pipe.Reader.AsStream())))
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], cancellationToken: cancellation.Token)
            .GetAsyncEnumerator(CancellationToken.None);

        var next = updates.MoveNextAsync().AsTask();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheTextReachesTheCallerWhileTheModelStillWrites()
    {
        var pipe = new Pipe();
        await using var updates = Client(new StreamingEndpoint(new StreamContent(pipe.Reader.AsStream())))
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")])
            .GetAsyncEnumerator();

        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Events(ToolAnswer[1])));
        Assert.True(await updates.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(("Let me ", "r1", "gemini-3.8-pro-002"), (updates.Current.Text, updates.Current.ResponseId, updates.Current.ModelId));
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task TheUpdatesAddUpToTheCompleteAnswer()
    {
        var response = await Client(Replays(ToolAnswer)).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        var message = Assert.Single(response.Messages);
        Assert.Equal("Let me check.", response.Text);
        Assert.Equal("Weigh it", Assert.Single(message.Contents.OfType<TextReasoningContent>()).Text);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal(("call-1", "get_weather", "Vienna"), (call.CallId, call.Name, call.Arguments!["location"]!.ToString()));
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
    }

    // Each document states the counts of the answer so far, and ToChatResponse adds up every usage of the stream.
    [Fact]
    public async Task TheUsageIsCountedOnce()
    {
        var response = await Client(Replays(ToolAnswer)).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        Assert.Equal(
            (40, 9, 10, 7),
            (response.Usage!.InputTokenCount, response.Usage.OutputTokenCount, response.Usage.CachedInputTokenCount, response.Usage.ReasoningTokenCount));
    }

    // Gemini refuses the next request of a tool loop when a call comes back without its signature.
    [Fact]
    public async Task TheNextRequestHandsTheSignedCallBack()
    {
        var wire = Replays(ToolAnswer, ToolAnswer);
        var client = Client(wire);
        var answer = await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

        await client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hello"), .. answer.Messages, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "sunny")])])
            .ToChatResponseAsync();

        var parts = wire.Bodies[1].GetProperty("contents")[1].GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal("c2ln", Assert.Single(parts, part => part.TryGetProperty("functionCall", out _)).GetProperty("thoughtSignature").GetString());
    }

    [Fact]
    public async Task ABlockedPromptEndsAsFilteredWithTheReason()
    {
        var response = await Client(Replays(["""{"promptFeedback":{"blockReason":"PROHIBITED_CONTENT"},"usageMetadata":{"promptTokenCount":4}}"""]))
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")])
            .ToChatResponseAsync();

        Assert.Equal((ChatFinishReason.ContentFilter, string.Empty), (response.FinishReason, response.Text));
        Assert.Equal("PROHIBITED_CONTENT", response.AdditionalProperties?[GoogleGenerateContentChatClient.PromptBlockReason]);
    }

    [Theory]
    [InlineData(503, "UNAVAILABLE", true)]
    [InlineData(400, "INVALID_ARGUMENT", false)]
    public async Task AnErrorInTheStreamHasTheVerdictOfItsStatus(int code, string status, bool transient)
    {
        var wire = Replays([ToolAnswer[1], $$$"""{"error":{"code":{{{code}}},"message":"The model is overloaded.","status":"{{{status}}}"}}"""]);

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ReadAsync(wire));

        var verdict = new GoogleVertexProviderDriver().ClassifyRuntimeFailure(failure);
        Assert.Equal((code, transient, "The model is overloaded."), ((int)failure.StatusCode!, verdict.IsTransient, verdict.ProviderMessage));
    }

    [Fact]
    public async Task ARefusedRequestCarriesItsStatusAndMessage()
    {
        var wire = new StreamingEndpoint(new StringContent("""{"error":{"code":403,"message":"API key not valid","status":"PERMISSION_DENIED"}}"""))
        {
            Status = HttpStatusCode.Forbidden,
        };

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ReadAsync(wire));

        Assert.Equal(
            (HttpStatusCode.Forbidden, "API key not valid"),
            (failure.StatusCode, new GoogleVertexProviderDriver().ClassifyRuntimeFailure(failure).ProviderMessage));
    }

    // Google leaves the finish reason empty while the model writes, so a stream without one broke off.
    [Fact]
    public async Task AStreamThatBreaksOffRaisesAnError()
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(Replays(ToolAnswer[..^1])));

        Assert.True(new GoogleVertexProviderDriver().ClassifyRuntimeFailure(failure).IsTransient);
    }

    [Fact]
    public async Task AnEventThatIsNoJsonDocumentRaisesAProviderError()
    {
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(Replays(["<html>"])));

        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
    }

    private static async Task ReadAsync(StreamingEndpoint wire) =>
        await Client(wire).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]).ToChatResponseAsync();

    private static ProviderEndpoint Endpoint(string baseUrl) =>
        new("meisterdev/googleVertex", baseUrl, GoogleVertexProviderDriver.ApiKeyAuth, "gemini-key");

    private static GoogleGenerateContentChatClient Client(StreamingEndpoint wire, ProviderEndpoint? endpoint = null) =>
        new(
            new FakeProviderHostContext(wire).Http,
            new NoCredentials(),
            endpoint ?? Endpoint("https://generativelanguage.googleapis.com"),
            new ProviderModelDescriptor(Guid.NewGuid(), "gemini-3.8-pro", [ProviderDeclaredProtocolModes.Auto]));

    private static StreamingEndpoint Replays(params string[][] answers) => new([.. answers.Select(documents => new StringContent(Events(documents)))]);

    private static string Events(params string[] documents) => string.Concat(documents.Select(data => $"data: {data}\r\n\r\n"));

    private sealed class NoCredentials : IGoogleCredentialSource
    {
        public Task AuthenticateAsync(HttpRequestMessage request, ProviderEndpoint endpoint, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StreamingEndpoint(params HttpContent[] answers) : HttpMessageHandler
    {
        private int _next;

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public List<Uri> Addresses { get; } = [];

        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Addresses.Add(request.RequestUri!);
            this.Bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement);
            return new HttpResponseMessage(this.Status) { Content = answers[this._next++] };
        }
    }
}
