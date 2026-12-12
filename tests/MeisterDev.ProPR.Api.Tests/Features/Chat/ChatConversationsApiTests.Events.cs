// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>
///     The events endpoint of a turn over HTTP. The test host runs no worker, so a test sets the lease of a worker in the row
///     of the turn and writes the events through the event writer of a host, as the worker of that host does.
/// </summary>
/// <remarks>
///     Two hosts of the fixture share one database, so a test opens the stream on a second host whose worker does not run
///     the turn. That host reads the events from the database every 500 milliseconds.
/// </remarks>
public sealed partial class ChatConversationsApiTests
{
    private static readonly TimeSpan EventWait = TimeSpan.FromSeconds(10);
    private WebApplicationFactory<Program>? _otherHost;

    [Fact]
    public async Task TheEventsOfATurnArriveWhileTheTurnRuns()
    {
        var turn = await this.QueuedTurnAsync();
        Assert.Equal(
            $"/clients/{turn.Scenario.Client}/chat/conversations/{turn.ConversationId}/turns/{turn.TurnId}/events",
            turn.EventsUrl);
        var claim = await this.LeaseAsync(turn.TurnId);
        var writer = this.Host().Services.GetRequiredService<IChatTurnEventWriter>();
        var messageId = Guid.NewGuid();
        using var run = await this.RunsOnThisHostAsync(turn.TurnId);

        using var response = await OpenStreamAsync(turn.User, turn.EventsUrl);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
        var stream = new ServerSentEventReader(await response.Content.ReadAsStreamAsync());

        Assert.Equal((1, ChatTurnEventTypes.Queued), await stream.NextAsync());
        Assert.True(await writer.StartAsync(claim, messageId));
        Assert.Equal((2, ChatTurnEventTypes.Started), await stream.NextAsync());
        Assert.True(await writer.AppendAsync(claim.Lease, [ChatTurnEvents.TextDelta(messageId, "The first")]));
        Assert.Equal((3, ChatTurnEventTypes.TextDelta), await stream.NextAsync());
        Assert.Equal("The first", stream.Data.GetProperty("text").GetString());
        Assert.Equal(ChatTurnStatus.Running, await this.StatusAsync(turn.TurnId));

        Assert.NotNull(
            await writer.FinishAsync(
                claim.Lease,
                ChatTurnEnd.Completed(messageId, "The first answer", claim.Model, null, null) with { WrittenCharacters = 9 }));

        Assert.Equal((4, ChatTurnEventTypes.TextDelta), await stream.NextAsync());
        Assert.Equal(" answer", stream.Data.GetProperty("text").GetString());
        Assert.Equal((5, ChatTurnEventTypes.Completed), await stream.NextAsync());
        Assert.Equal(messageId, stream.Data.GetProperty("messageId").GetGuid());
        Assert.Null(await stream.NextAsync());
    }

    [Fact]
    public async Task AReconnectWithLastEventIdReceivesTheLaterEventsAndThenTheLiveEventsWithoutAGapOrADuplicate()
    {
        var turn = await this.QueuedTurnAsync();
        var claim = await this.LeaseAsync(turn.TurnId);
        var writer = this.Host().Services.GetRequiredService<IChatTurnEventWriter>();
        var messageId = Guid.NewGuid();
        Assert.True(await writer.StartAsync(claim, messageId));
        foreach (var text in new[] { "A", "B", "C" })
        {
            Assert.True(await writer.AppendAsync(claim.Lease, [ChatTurnEvents.TextDelta(messageId, text)]));
        }

        using var run = await this.RunsOnThisHostAsync(turn.TurnId);

        // The query parameter of the first request stays in the address of a reconnecting browser, and the header wins.
        using var response = await OpenStreamAsync(turn.User, $"{turn.EventsUrl}?after=0", lastEventId: "3");
        var stream = new ServerSentEventReader(await response.Content.ReadAsStreamAsync());
        var received = new List<(int Id, string Type, string? Text)>();
        received.Add(await stream.NextWithTextAsync());
        received.Add(await stream.NextWithTextAsync());
        Assert.True(await writer.AppendAsync(claim.Lease, [ChatTurnEvents.TextDelta(messageId, "D")]));
        received.Add(await stream.NextWithTextAsync());
        Assert.NotNull(await writer.FinishAsync(claim.Lease, ChatTurnEnd.Completed(messageId, "ABCD", claim.Model, null, null) with { WrittenCharacters = 4 }));
        received.Add(await stream.NextWithTextAsync());

        Assert.Equal(
            [
                (4, ChatTurnEventTypes.TextDelta, "B"),
                (5, ChatTurnEventTypes.TextDelta, "C"),
                (6, ChatTurnEventTypes.TextDelta, "D"),
                (7, ChatTurnEventTypes.Completed, null),
            ],
            received);
        Assert.Null(await stream.NextAsync());
    }

    // The writer of the first host wakes only the readers of the first host, so the second host finds the events by reading
    // the database every 500 milliseconds. The bound leaves room for a busy machine.
    [Fact]
    public async Task AHostThatDoesNotRunTheTurnDeliversItsEvents()
    {
        var turn = await this.QueuedTurnAsync();
        var claim = await this.LeaseAsync(turn.TurnId);
        var writer = this.Host().Services.GetRequiredService<IChatTurnEventWriter>();
        var messageId = Guid.NewGuid();
        using var run = await this.RunsOnThisHostAsync(turn.TurnId);
        using var otherHttp = this.OtherHostClientFor(turn.Scenario.User);
        Assert.NotSame(this.Host().Services.GetRequiredService<ChatTurnEventSignal>(), this.OtherHost().Services.GetRequiredService<ChatTurnEventSignal>());

        using var response = await OpenStreamAsync(otherHttp, turn.EventsUrl);
        var stream = new ServerSentEventReader(await response.Content.ReadAsStreamAsync());
        Assert.Equal((1, ChatTurnEventTypes.Queued), await stream.NextAsync());

        var delays = new List<TimeSpan>();
        var clock = Stopwatch.StartNew();
        Assert.True(await writer.StartAsync(claim, messageId));
        Assert.Equal((2, ChatTurnEventTypes.Started), await stream.NextAsync());
        delays.Add(clock.Elapsed);
        clock.Restart();
        Assert.NotNull(await writer.FinishAsync(claim.Lease, ChatTurnEnd.Completed(messageId, "Done", claim.Model, null, null)));
        Assert.Equal((3, ChatTurnEventTypes.TextDelta), await stream.NextAsync());
        Assert.Equal((4, ChatTurnEventTypes.Completed), await stream.NextAsync());
        delays.Add(clock.Elapsed);

        Assert.All(delays, delay => Assert.True(delay < TimeSpan.FromSeconds(5), $"The event arrived after {delay.TotalMilliseconds} ms."));
        Assert.Null(await stream.NextAsync());
    }

    // The stop of a queued turn ends it with the event turn.stopped at sequence 2, and the purge deletes that event.
    [Fact]
    public async Task AFinishedTurnWhoseEventsWerePurgedAnswersItsFinalEvent()
    {
        var turn = await this.QueuedTurnAsync();
        var url = $"/clients/{turn.Scenario.Client}/chat/conversations/{turn.ConversationId}";
        Assert.Equal(HttpStatusCode.Accepted, (await turn.User.PostAsync($"{url}/stop", null)).StatusCode);
        var answerId = (await ReadAsync(await turn.User.GetAsync(url))).GetProperty("messages")[1].GetProperty("id").GetGuid();
        await this.PurgeEventsAsync(turn.TurnId);

        using var response = await OpenStreamAsync(turn.User, $"{turn.EventsUrl}?after=0");
        var stream = new ServerSentEventReader(await response.Content.ReadAsStreamAsync());

        Assert.Equal((2, ChatTurnEventTypes.Stopped), await stream.NextAsync());
        Assert.Equal(answerId, stream.Data.GetProperty("messageId").GetGuid());
        Assert.Equal(ChatTurnStopReasons.User, stream.Data.GetProperty("reason").GetString());
        Assert.Null(await stream.NextAsync());
        var page = await ReadAsync(await GetJsonAsync(turn.User, turn.EventsUrl));
        Assert.True(page.GetProperty("ended").GetBoolean());
        var final = Assert.Single(page.GetProperty("events").EnumerateArray());
        Assert.Equal(2, final.GetProperty("sequence").GetInt32());
        Assert.Equal(answerId, final.GetProperty("data").GetProperty("messageId").GetGuid());
    }

    // A browser reconnects after the end of a stream with the sequence of the final event, and the status 204 ends that.
    [Fact]
    public async Task AReconnectAfterTheFinalEventAnswersWithoutContent()
    {
        var turn = await this.QueuedTurnAsync();
        var stop = await turn.User.PostAsync($"/clients/{turn.Scenario.Client}/chat/conversations/{turn.ConversationId}/stop", null);
        Assert.Equal(HttpStatusCode.Accepted, stop.StatusCode);

        using var final = await OpenStreamAsync(turn.User, turn.EventsUrl, lastEventId: "1");
        using var after = await OpenStreamAsync(turn.User, turn.EventsUrl, lastEventId: "2");

        Assert.Equal(HttpStatusCode.OK, final.StatusCode);
        Assert.Equal((2, ChatTurnEventTypes.Stopped), await new ServerSentEventReader(await final.Content.ReadAsStreamAsync()).NextAsync());
        Assert.Equal(HttpStatusCode.NoContent, after.StatusCode);
    }

    [Fact]
    public async Task TheJsonFormReturnsTheStoredEventsAfterTheSequenceWithoutWaiting()
    {
        var turn = await this.QueuedTurnAsync();
        var claim = await this.LeaseAsync(turn.TurnId);
        var writer = this.Host().Services.GetRequiredService<IChatTurnEventWriter>();
        var messageId = Guid.NewGuid();
        Assert.True(await writer.StartAsync(claim, messageId));
        Assert.True(await writer.AppendAsync(claim.Lease, [ChatTurnEvents.TextDelta(messageId, "Partial")]));

        var answer = await GetJsonAsync(turn.User, $"{turn.EventsUrl}?after=1");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("application/json", answer.Content.Headers.ContentType!.MediaType);
        var page = await ReadAsync(answer);
        Assert.False(page.GetProperty("ended").GetBoolean());
        var events = page.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal([2, 3], events.Select(e => e.GetProperty("sequence").GetInt32()));
        Assert.Equal(["turn.started", "text.delta"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal("Partial", events[1].GetProperty("data").GetProperty("text").GetString());
        Assert.Equal(3, (await ReadAsync(await GetJsonAsync(turn.User, turn.EventsUrl))).GetProperty("events").GetArrayLength());
    }

    // The JSON form of the same endpoint is compressed, so the host compresses in this test, and the stream is left out.
    [Fact]
    public async Task TheEventStreamIsNotCompressed()
    {
        var turn = await this.QueuedTurnAsync();
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await turn.User.PostAsync($"/clients/{turn.Scenario.Client}/chat/conversations/{turn.ConversationId}/stop", null)).StatusCode);

        using var json = new HttpRequestMessage(HttpMethod.Get, turn.EventsUrl);
        json.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        json.Headers.AcceptEncoding.ParseAdd("br, gzip");
        using var compressed = await turn.User.SendAsync(json);
        using var streamed = await OpenStreamAsync(turn.User, turn.EventsUrl);

        Assert.NotEmpty(compressed.Content.Headers.ContentEncoding);
        Assert.Empty(streamed.Content.Headers.ContentEncoding);
        var stream = new ServerSentEventReader(await streamed.Content.ReadAsStreamAsync());
        Assert.Equal((1, ChatTurnEventTypes.Queued), await stream.NextAsync());
        Assert.Equal((2, ChatTurnEventTypes.Stopped), await stream.NextAsync());
    }

    [Theory]
    [InlineData("application/json, text/event-stream;q=0", "application/json")]
    [InlineData("application/json;q=0", "text/event-stream")]
    [InlineData("application/json, text/event-stream;q=0.5", "text/event-stream")]
    public async Task AMediaTypeWithTheQualityZeroIsNotTheFormOfTheAnswer(string accept, string expected)
    {
        var turn = await this.QueuedTurnAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, turn.EventsUrl);
        request.Headers.Accept.ParseAdd(accept);

        using var answer = await turn.User.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(expected, answer.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TheEventsOfATurnOfAnotherUserOrOfAnotherConversationAreNotFound()
    {
        var turn = await this.QueuedTurnAsync();
        var other = await this.MemberAsync(turn.Scenario, ClientRole.ClientUser);
        using var otherHttp = this.ClientFor(other, AppUserRole.User);
        var conversations = $"/clients/{turn.Scenario.Client}/chat/conversations";
        var secondConversation = (await ReadAsync(await turn.User.PostAsJsonAsync(conversations, new { kind = "general" }))).GetProperty("id").GetGuid();

        var answers = new[]
        {
            (await otherHttp.GetAsync(turn.EventsUrl), ChatCodes.ConversationNotFound),
            (await GetJsonAsync(otherHttp, turn.EventsUrl), ChatCodes.ConversationNotFound),
            (await turn.User.GetAsync($"{conversations}/{turn.ConversationId}/turns/{Guid.NewGuid()}/events"), ChatCodes.TurnNotFound),
            (await turn.User.GetAsync($"{conversations}/{secondConversation}/turns/{turn.TurnId}/events"), ChatCodes.TurnNotFound),
        };

        foreach (var (answer, code) in answers)
        {
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Equal(code, (await ReadAsync(answer)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task AnInvalidStartSequenceIsRefusedWith400()
    {
        var turn = await this.QueuedTurnAsync();

        var answers = new[]
        {
            await turn.User.GetAsync($"{turn.EventsUrl}?after=-1"),
            await turn.User.GetAsync($"{turn.EventsUrl}?after=many"),
            await OpenStreamAsync(turn.User, turn.EventsUrl, lastEventId: "x", acceptEncoding: null),
            await OpenStreamAsync(turn.User, turn.EventsUrl, lastEventId: "-2", acceptEncoding: null),
        };

        foreach (var answer in answers)
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.False(string.IsNullOrEmpty((await ReadAsync(answer)).GetProperty("error").GetString()));
        }
    }

    // The request offers compression like a browser does, so a compressed stream would not parse.
    private static async Task<HttpResponseMessage> OpenStreamAsync(HttpClient http, string url, string? lastEventId = null, string? acceptEncoding = "br, gzip")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (acceptEncoding is not null)
        {
            request.Headers.AcceptEncoding.ParseAdd(acceptEncoding);
        }

        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<HttpResponseMessage> GetJsonAsync(HttpClient http, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await http.SendAsync(request);
    }

    private async Task<QueuedTurn> QueuedTurnAsync()
    {
        var scenario = await this.ScenarioAsync();
        var user = this.ClientFor(scenario.User, AppUserRole.User);
        var url = $"/clients/{scenario.Client}/chat/conversations";
        var conversation = (await ReadAsync(await user.PostAsJsonAsync(url, new { kind = "general" }))).GetProperty("id").GetGuid();
        var accepted = await ReadAsync(await user.PostAsJsonAsync($"{url}/{conversation}/messages", new { text = "Which pull requests are open?" }));
        return new QueuedTurn(scenario, user, conversation, accepted.GetProperty("turnId").GetGuid(), accepted.GetProperty("eventsUrl").GetString()!);
    }

    // Sets the lease of a worker in the row of the turn, as a claim does, and returns the claim.
    private async Task<ChatTurnClaim> LeaseAsync(Guid turnId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var row = await db.ChatTurns.SingleAsync(turn => turn.Id == turnId);
        var now = DateTimeOffset.UtcNow;
        row.Status = ChatTurnStatus.Running;
        row.LeaseOwner = "host-a:1";
        row.LeaseGeneration = 1;
        row.LeaseExpiresAt = now.AddSeconds(30);
        row.StartedAt = now;
        await db.SaveChangesAsync();
        return new ChatTurnClaim(
            new ChatTurnLease(turnId, row.ConversationId, row.LeaseOwner, row.LeaseGeneration, row.LeaseExpiresAt.Value),
            row.TenantId,
            row.ClientId,
            row.UserId,
            row.UserMessageId,
            new ChatModelReference(row.ConnectionId, row.ConfiguredModelId),
            row.ReasoningLevel,
            0,
            null,
            false,
            row.CreatedAt,
            now,
            ChatTurnTotals.None);
    }

    private async Task<ChatTurnStatus> StatusAsync(Guid turnId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        return (await db.ChatTurns.AsNoTracking().SingleAsync(turn => turn.Id == turnId)).Status;
    }

    // The purge deletes in batches with a bulk delete, which the in-memory database of the tests lacks, so the test removes
    // the rows of the turn.
    private async Task PurgeEventsAsync(Guid turnId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.ChatTurnEvents.RemoveRange(await db.ChatTurnEvents.Where(turnEvent => turnEvent.TurnId == turnId).ToListAsync());
        await db.SaveChangesAsync();
    }

    // Marks the turn as running on the first host, as its worker does while the runner works, so a stream on that host
    // waits for the signal of the writer.
    private async Task<RunningTurn> RunsOnThisHostAsync(Guid turnId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        var generation = await db.ChatTurns.Where(turn => turn.Id == turnId).Select(turn => turn.LeaseGeneration).SingleAsync();
        var registry = this.Host().Services.GetRequiredService<ChatTurnCancellationRegistry>();
        return new RunningTurn(registry, turnId, generation, registry.Register(turnId, generation));
    }

    private WebApplicationFactory<Program> OtherHost() => this._otherHost ??= this.Host().WithWebHostBuilder(_ => { });

    private HttpClient OtherHostClientFor(Guid userId)
    {
        var http = this.OtherHost().CreateClient(new WebApplicationFactoryClientOptions());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Token(userId, AppUserRole.User));
        return http;
    }

    private sealed record QueuedTurn(Scenario Scenario, HttpClient User, Guid ConversationId, Guid TurnId, string EventsUrl);

    private sealed class RunningTurn(ChatTurnCancellationRegistry registry, Guid turnId, long generation, CancellationTokenSource stop) : IDisposable
    {
        public void Dispose()
        {
            registry.Remove(turnId, generation, stop);
            stop.Dispose();
        }
    }

    /// <summary>Reads the events of a stream of server-sent events and skips the comment lines.</summary>
    private sealed class ServerSentEventReader(Stream body)
    {
        private readonly StreamReader _reader = new(body);

        /// <summary>The data of the last event.</summary>
        public JsonElement Data { get; private set; }

        /// <summary>Returns the id and the type of the next event, or null when the stream ended.</summary>
        public async Task<(int Id, string Type)?> NextAsync()
        {
            int? id = null;
            string? type = null;
            var data = new List<string>();
            while (await this._reader.ReadLineAsync().WaitAsync(EventWait) is { } line)
            {
                if (line.Length == 0)
                {
                    if (id is not null)
                    {
                        this.Data = JsonDocument.Parse(string.Join('\n', data)).RootElement.Clone();
                        return (id.Value, type!);
                    }

                    continue;
                }

                if (line.StartsWith(':'))
                {
                    continue;
                }

                var colon = line.IndexOf(':', StringComparison.Ordinal);
                var field = line[..colon];
                var value = line[(colon + 1)..].TrimStart(' ');
                switch (field)
                {
                    case "id":
                        id = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "event":
                        type = value;
                        break;
                    case "data":
                        data.Add(value);
                        break;
                }
            }

            return null;
        }

        public async Task<(int Id, string Type, string? Text)> NextWithTextAsync()
        {
            var (id, type) = (await this.NextAsync())!.Value;
            return (id, type, this.Data.TryGetProperty("text", out var text) ? text.GetString() : null);
        }
    }
}
