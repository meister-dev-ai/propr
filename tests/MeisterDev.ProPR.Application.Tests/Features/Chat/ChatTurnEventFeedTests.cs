// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static MeisterDev.ProPR.Application.Tests.Features.Chat.ChatTestData;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The reads of the events endpoint: the JSON page, the refusals, the stream that waits for the signal on the instance
///     that runs the turn and reads every 500 milliseconds elsewhere, the keep-alive, and the final event of a purged turn.
/// </summary>
public sealed class ChatTurnEventFeedTests
{
    private static readonly Guid UserId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ConversationId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid TurnId = Guid.Parse("60000000-0000-0000-0000-000000000001");
    private const long Generation = 2;
    private static readonly Guid AnswerId = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private static readonly ChatConversationGrant Grant = new(new ChatAccess(Client(ChatPolicy.Allowed), UserId, null, null), UserId);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-09T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly IChatTurnStore _store = Substitute.For<IChatTurnStore>();
    private readonly ChatTurnEventSignal _signal = new();
    private readonly ChatTurnCancellationRegistry _running = new();
    private readonly List<int> _readsAfter = [];
    private readonly Queue<ChatTurnEventRead> _answers = new();
    private readonly SemaphoreSlim _read = new(0);

    public ChatTurnEventFeedTests()
    {
        this._store.ReadEventsAsync(UserId, ClientId, ConversationId, TurnId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ChatTurnEventRead answer;
                lock (this._answers)
                {
                    this._readsAfter.Add(call.ArgAt<int>(4));
                    answer = this._answers.Count > 1 ? this._answers.Dequeue() : this._answers.Peek();
                }

                this._read.Release();
                return answer;
            });
    }

    [Fact]
    public async Task TheJsonPageReturnsTheStoredEventsAfterTheSequence()
    {
        this.Answer(Running(3), Event(2, ChatTurnEventTypes.Started), Event(3, ChatTurnEventTypes.TextDelta, """{"messageId":"m","text":"Hi"}"""));

        var page = (await this.Sut().ReadAsync(Grant, ConversationId, TurnId, 1)).Value!;

        Assert.False(page.Ended);
        Assert.Equal([2, 3], page.Events.Select(e => e.Sequence));
        Assert.Equal("Hi", page.Events[1].Data.GetProperty("text").GetString());
        Assert.Equal([1], this._readsAfter);
    }

    [Theory]
    [InlineData(ChatTurnEventReadOutcome.ConversationNotFound, ChatCodes.ConversationNotFound)]
    [InlineData(ChatTurnEventReadOutcome.TurnNotFound, ChatCodes.TurnNotFound)]
    public async Task AMissingConversationOrTurnIsRefusedWith404(ChatTurnEventReadOutcome outcome, string code)
    {
        this._answers.Enqueue(outcome == ChatTurnEventReadOutcome.TurnNotFound ? ChatTurnEventRead.TurnNotFound : ChatTurnEventRead.ConversationNotFound);

        var page = await this.Sut().ReadAsync(Grant, ConversationId, TurnId, 0);
        var stream = await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 0);

        Assert.Equal(ChatRefusalKind.NotFound, page.Refusal!.Kind);
        Assert.Equal(code, page.Refusal.Code);
        Assert.Equal(code, stream.Refusal!.Code);
        Assert.Equal(0, this._signal.WatchedTurns);
    }

    // On the instance that runs the turn, the stream reads again only when the writer notifies the signal.
    [Fact]
    public async Task TheStreamOnTheInstanceThatRunsTheTurnWaitsForTheSignal()
    {
        using var run = this._running.Register(TurnId, Generation);
        this.Answer(Running(1), Event(1, ChatTurnEventTypes.Queued));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 0)).Value!;
        await using var items = stream.ReadAllAsync().GetAsyncEnumerator();

        Assert.True(await items.MoveNextAsync());
        Assert.Equal(1, items.Current.Event!.Sequence);
        var next = items.MoveNextAsync().AsTask();
        this._time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.False(next.IsCompleted);
        Assert.Equal([0], this._readsAfter);

        this.Answer(Running(2), Event(2, ChatTurnEventTypes.Started));
        this._signal.Notify(TurnId);

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, items.Current.Event!.Sequence);
        Assert.Equal([0, 1], this._readsAfter);
    }

    // Another instance learns of the events from the database, so its stream reads every 500 milliseconds. The same holds
    // for an instance whose run of an older lease generation has not ended yet while another instance continues the turn.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStreamOnAnotherInstanceReadsEvery500Milliseconds(bool olderRunIsEnding)
    {
        using var older = olderRunIsEnding ? this._running.Register(TurnId, Generation - 1) : null;
        this.Answer(Running(1));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 1)).Value!;
        await using var items = stream.ReadAllAsync().GetAsyncEnumerator();
        var next = items.MoveNextAsync().AsTask();
        await Task.Delay(100);
        this.Answer(Running(2), Event(2, ChatTurnEventTypes.Started));

        this._time.Advance(TimeSpan.FromMilliseconds(499));
        await Task.Delay(100);
        Assert.False(next.IsCompleted);
        this._time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, items.Current.Event!.Sequence);
        Assert.Equal([1, 1], this._readsAfter);
    }

    [Fact]
    public async Task TheStreamWritesAKeepAliveAfter15SecondsWithoutAnEvent()
    {
        using var run = this._running.Register(TurnId, Generation);
        this.Answer(Running(1));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 1)).Value!;
        await using var items = stream.ReadAllAsync().GetAsyncEnumerator();
        var next = items.MoveNextAsync().AsTask();
        await Task.Delay(100);

        this._time.Advance(TimeSpan.FromSeconds(14.9));
        await Task.Delay(100);
        Assert.False(next.IsCompleted);
        this._time.Advance(TimeSpan.FromSeconds(0.1));

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(items.Current.IsKeepAlive);
    }

    // The purge deleted the events, and the reader still needs the final event, so the feed builds it from the turn with the
    // sequence of the deleted event and ends the stream.
    [Theory]
    [InlineData(ChatTurnStatus.Completed, ChatTurnEventTypes.Completed)]
    [InlineData(ChatTurnStatus.Stopped, ChatTurnEventTypes.Stopped)]
    [InlineData(ChatTurnStatus.Failed, ChatTurnEventTypes.Failed)]
    public async Task APurgedTurnAnswersItsFinalEventBuiltFromTheTurn(ChatTurnStatus status, string type)
    {
        this.Answer(
            new ChatTurnSnapshot(
                TurnId,
                status,
                Generation,
                6,
                this._time.GetUtcNow(),
                status == ChatTurnStatus.Completed ? ChatTurnLimits.Output : null,
                status == ChatTurnStatus.Stopped ? ChatTurnStopReasons.User : null,
                status == ChatTurnStatus.Failed ? ChatCodes.InstanceLost : null,
                AnswerId));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 2)).Value!;

        var items = await Collect(stream);

        var final = Assert.Single(items).Event!;
        Assert.Equal(6, final.Sequence);
        Assert.Equal(type, final.Type);
        using var data = JsonDocument.Parse(final.Data);
        switch (status)
        {
            case ChatTurnStatus.Completed:
                Assert.Equal(AnswerId, data.RootElement.GetProperty("messageId").GetGuid());
                Assert.Equal(ChatTurnLimits.Output, data.RootElement.GetProperty("limit").GetString());
                break;
            case ChatTurnStatus.Stopped:
                Assert.Equal(AnswerId, data.RootElement.GetProperty("messageId").GetGuid());
                Assert.Equal(ChatTurnStopReasons.User, data.RootElement.GetProperty("reason").GetString());
                break;
            default:
                Assert.Equal(ChatCodes.InstanceLost, data.RootElement.GetProperty("code").GetString());
                Assert.Equal(ChatCodes.InstanceLostMessage, data.RootElement.GetProperty("message").GetString());
                break;
        }

        var page = (await this.Sut().ReadAsync(Grant, ConversationId, TurnId, 2)).Value!;
        Assert.True(page.Ended);
        Assert.Equal(6, Assert.Single(page.Events).Sequence);
    }

    [Fact]
    public async Task TheStreamOfAnEndedTurnEndsAfterItsFinalEvent()
    {
        this.Answer(Ended(3), Event(2, ChatTurnEventTypes.TextDelta), Event(3, ChatTurnEventTypes.Completed));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 1)).Value!;

        Assert.Equal([2, 3], (await Collect(stream)).Select(item => item.Event!.Sequence));

        this.Answer(Ended(3));
        using var received = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 3)).Value!;
        Assert.Empty(await Collect(received));
    }

    // The user deleted the conversation while the stream was open.
    [Fact]
    public async Task TheStreamEndsWhenTheTurnIsGone()
    {
        this.Answer(Running(1));
        using var stream = (await this.Sut().OpenAsync(Grant, ConversationId, TurnId, 1)).Value!;
        var collecting = Collect(stream);
        await Task.Delay(100);
        lock (this._answers)
        {
            this._answers.Clear();
            this._answers.Enqueue(ChatTurnEventRead.ConversationNotFound);
        }

        this._time.Advance(TimeSpan.FromMilliseconds(500));

        Assert.Empty(await collecting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static ChatTurnSnapshot Running(int last) => new(TurnId, ChatTurnStatus.Running, Generation, last, null, null, null, null, null);

    private static ChatTurnSnapshot Ended(int last) => new(TurnId, ChatTurnStatus.Completed, Generation, last, DateTimeOffset.UtcNow, null, null, null, null);

    private static ChatTurnEvent Event(int sequence, string type, string data = "{}") => new(sequence, type, data, DateTimeOffset.UtcNow);

    private static async Task<List<ChatTurnStreamItem>> Collect(ChatTurnEventStream stream)
    {
        var items = new List<ChatTurnStreamItem>();
        await foreach (var item in stream.ReadAllAsync())
        {
            items.Add(item);
        }

        return items;
    }

    private void Answer(ChatTurnSnapshot turn, params ChatTurnEvent[] events)
    {
        lock (this._answers)
        {
            this._answers.Clear();
            this._answers.Enqueue(new ChatTurnEventRead(ChatTurnEventReadOutcome.Found, turn, events));
        }
    }

    [Theory]
    [InlineData(true, "local")]
    [InlineData(false, "remote")]
    public async Task AnOpenStreamCountsUntilTheCallerDisposesIt(bool runsHere, string turn)
    {
        using var measured = new ChatMeasurements();
        using var stop = runsHere ? this._running.Register(TurnId, Generation) : null;
        this.Answer(Running(1), Event(1, ChatTurnEventTypes.Queued));
        var sut = new ChatTurnEventFeed(this._store, this._signal, this._running, this._time, measured.Telemetry);

        var stream = (await sut.OpenAsync(Grant, ConversationId, TurnId, 0)).Value!;
        var open = measured[$"meisterpropr_chat_event_streams_open:{turn}"];
        stream.Dispose();
        stream.Dispose();

        Assert.Equal(1, open);
        Assert.Equal(0, measured[$"meisterpropr_chat_event_streams_open:{turn}"]);
    }

    private ChatTurnEventFeed Sut() => new(this._store, this._signal, this._running, this._time);
}
