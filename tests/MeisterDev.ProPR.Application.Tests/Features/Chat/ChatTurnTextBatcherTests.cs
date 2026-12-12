// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Runtime.CompilerServices;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace MeisterDev.ProPR.Application.Tests.Features.Chat;

/// <summary>
///     The combination of streamed text into <c>text.delta</c> events: one event per 250 milliseconds or per 4,000
///     characters, the pending text before another event and before the final event, the limit of an assistant message and
///     a lost lease.
/// </summary>
public sealed class ChatTurnTextBatcherTests
{
    private static readonly ChatTurnLease Lease = new(Guid.NewGuid(), Guid.NewGuid(), "host:1", 1, DateTimeOffset.UtcNow.AddSeconds(30));
    private static readonly Guid MessageId = Guid.NewGuid();

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly IChatTurnEventWriter _writer = Substitute.For<IChatTurnEventWriter>();
    private readonly List<(DateTimeOffset At, IReadOnlyList<ChatTurnEventWrite> Events)> _writes = [];
    private readonly SemaphoreSlim _written = new(0);

    public ChatTurnTextBatcherTests()
    {
        this._writer.AppendAsync(Lease, Arg.Any<IReadOnlyList<ChatTurnEventWrite>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (this._writes)
                {
                    this._writes.Add((this._time.GetUtcNow(), [.. call.Arg<IReadOnlyList<ChatTurnEventWrite>>()]));
                }

                this._written.Release();
                return true;
            });
    }

    // The stream waits for its next update while the text is pending, and the batcher writes the text when the interval
    // after the first pending character has passed.
    [Fact]
    public async Task PendingTextIsWrittenOneIntervalAfterItsFirstCharacter()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batcher = this.Batcher();
        var start = this._time.GetUtcNow();

        var reading = batcher.ReadAsync(Updates(gate.Task, waiting, Text("Hello"), Text(" world")), CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        this._time.Advance(TimeSpan.FromMilliseconds(249));
        await Task.Delay(100);

        Assert.Empty(this._writes);

        this._time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await this._written.WaitAsync(TimeSpan.FromSeconds(10)));
        var write = Assert.Single(this._writes);
        Assert.Equal(start + ChatTurnTextBatcher.Interval, write.At);
        Assert.Equal(["Hello"], write.Events.Select(TextOf));

        // The text after the last write stays pending, and the end of the turn writes it.
        gate.SetResult();
        Assert.NotNull(await reading.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(this._writes);
        Assert.Equal("Hello world", batcher.Text);
        Assert.Equal(5, batcher.WrittenCharacters);
    }

    [Fact]
    public async Task FourThousandPendingCharactersAreWrittenAtOnce()
    {
        var batcher = this.Batcher();

        Assert.True(await batcher.AddAsync(new string('a', 3_000)));
        Assert.Empty(this._writes);
        Assert.True(await batcher.AddAsync(new string('b', 5_500)));

        var write = Assert.Single(this._writes);
        Assert.Equal([ChatTurnTextBatcher.MaxEventCharacters, ChatTurnTextBatcher.MaxEventCharacters], write.Events.Select(e => TextOf(e).Length));
        Assert.Equal(this._time.GetUtcNow(), write.At);
        Assert.Equal(8_000, batcher.WrittenCharacters);
        Assert.Equal(this._time.GetUtcNow() + ChatTurnTextBatcher.Interval, batcher.DueAt);
    }

    // A tool event follows the text that the model wrote before the tool call, so the text goes into the same write in front
    // of it.
    [Fact]
    public async Task ThePendingTextIsWrittenBeforeAToolEventInTheSameWrite()
    {
        var batcher = this.Batcher();
        await batcher.AddAsync("Let me look at the pull request.");
        var tool = new ChatTurnEventWrite("tool.started", """{"toolCallId":"call-1"}""", false);

        Assert.True(await batcher.AppendAsync([tool]));

        var write = Assert.Single(this._writes);
        Assert.Equal([ChatTurnEventTypes.TextDelta, "tool.started"], write.Events.Select(e => e.Type));
        Assert.Equal("Let me look at the pull request.", TextOf(write.Events[0]));
        Assert.Null(batcher.DueAt);
    }

    // The final event of the turn takes the pending text in the transaction of the end.
    [Fact]
    public async Task TheEndWritesThePendingTextBeforeTheFinalEvent()
    {
        var batcher = this.Batcher();
        await batcher.AddAsync(new string('a', 4_100));
        var end = ChatTurnEnd.Completed(MessageId, batcher.Text, new ChatModelReference(Guid.NewGuid(), Guid.NewGuid()), null, null) with
        {
            WrittenCharacters = batcher.WrittenCharacters,
        };

        var events = ChatTurnEvents.ForEnd(end, ChatTurnTotals.None);

        Assert.Equal([ChatTurnEventTypes.TextDelta, ChatTurnEventTypes.Completed], events.Select(e => e.Type));
        Assert.Equal(new string('a', 100), TextOf(events[0]));
    }

    // An answer without streaming can hold 32,000 characters, and one event holds at most 4,000, so the end writes the text
    // of such an answer in several events.
    [Fact]
    public void TheEndSplitsTheUnwrittenTextIntoEventsOfAtMost4000Characters()
    {
        var end = ChatTurnEnd.Completed(MessageId, new string('a', 9_000), new ChatModelReference(Guid.NewGuid(), Guid.NewGuid()), null, null);

        var texts = ChatTurnEvents.ForEnd(end, ChatTurnTotals.None).Where(e => e.Type == ChatTurnEventTypes.TextDelta).Select(TextOf).ToList();

        Assert.Equal([4_000, 4_000, 1_000], texts.Select(text => text.Length));
        Assert.Equal(end.Text, string.Concat(texts));
    }

    // The usage arrives in the last update of the stream, so the batcher drops the text beyond the limit and keeps reading.
    [Fact]
    public async Task TextBeyondTheLimitIsDroppedAndTheStreamIsReadToItsEnd()
    {
        var batcher = this.Batcher(maxCharacters: 10);
        var usage = new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 7, OutputTokenCount = 9 })]);

        var response = await batcher.ReadAsync(Ready(Text("0123456"), Text("789abc"), Text("def"), usage), CancellationToken.None);

        Assert.True(batcher.LimitReached);
        Assert.Equal("0123456789", batcher.Text);
        Assert.Equal(9, response!.Usage!.OutputTokenCount);
        Assert.Equal(string.Empty, response.Text);
    }

    [Fact]
    public async Task ALostLeaseEndsTheReadingWithoutAFurtherWrite()
    {
        this._writer.AppendAsync(Lease, Arg.Any<IReadOnlyList<ChatTurnEventWrite>>(), Arg.Any<CancellationToken>()).Returns(false);
        var batcher = this.Batcher();

        var response = await batcher.ReadAsync(Ready(Text(new string('a', 4_000)), Text("more")), CancellationToken.None);

        Assert.Null(response);
        Assert.Equal(0, batcher.WrittenCharacters);
        await this._writer.Received(1).AppendAsync(Lease, Arg.Any<IReadOnlyList<ChatTurnEventWrite>>(), Arg.Any<CancellationToken>());
    }

    // An event of 4,000 characters does not end between the two halves of a character outside the Basic Multilingual Plane.
    [Fact]
    public async Task AnEventDoesNotSplitASurrogatePair()
    {
        var batcher = this.Batcher();

        await batcher.AddAsync(new string('a', 3_999) + "😀" + "b");

        var text = TextOf(Assert.Single(Assert.Single(this._writes).Events));
        Assert.Equal(3_999, text.Length);
        Assert.Equal(3_999, batcher.WrittenCharacters);
        Assert.True(await batcher.FlushAsync());
        Assert.Equal(new string('a', 3_999) + "😀b", string.Concat(this._writes.SelectMany(write => write.Events).Select(TextOf)));
    }

    // The two halves of a character can arrive in two updates, and the interval can pass between them. The first half stays
    // pending until the second arrives.
    [Fact]
    public async Task ATimedWriteKeepsTheFirstHalfOfASurrogatePairPending()
    {
        var batcher = this.Batcher();
        await batcher.AddAsync("a\ud83d");

        Assert.True(await batcher.FlushAsync());
        this._time.Advance(ChatTurnTextBatcher.Interval);
        Assert.True(await batcher.FlushAsync());
        Assert.Equal(["a"], this._writes.SelectMany(write => write.Events).Select(TextOf));
        Assert.Equal(this._time.GetUtcNow() + ChatTurnTextBatcher.Interval, batcher.DueAt);

        await batcher.AddAsync("\ude00");
        Assert.True(await batcher.FlushAsync());
        Assert.Equal(["a", "😀"], this._writes.SelectMany(write => write.Events).Select(TextOf));
    }

    // The provider charges the output beyond the limit as well, so the estimate covers it: 10 kept characters with 5 tokens
    // and 20 dropped characters.
    [Fact]
    public async Task TheEstimateOfTheOutputCoversTheDroppedText()
    {
        var batcher = this.Batcher(maxCharacters: 10);

        await batcher.AddAsync("0123456789abcde");
        await batcher.AddAsync("fghijklmnopqrst");

        Assert.Equal(15, batcher.EstimateOutputTokens(text => text.Length / 2));
        Assert.Equal(0, this.Batcher().EstimateOutputTokens(text => text.Length));
    }

    private ChatTurnTextBatcher Batcher(int maxCharacters = ChatTurnLimits.MaxAssistantCharacters) =>
        new(this._writer, Lease, MessageId, this._time, CancellationToken.None, maxCharacters);

    private static ChatResponseUpdate Text(string text) => new(ChatRole.Assistant, text);

    private static string TextOf(ChatTurnEventWrite write)
    {
        Assert.Equal(ChatTurnEventTypes.TextDelta, write.Type);
        Assert.True(write.HasContent);
        using var data = JsonDocument.Parse(write.Data);
        Assert.Equal(MessageId, data.RootElement.GetProperty("messageId").GetGuid());
        return data.RootElement.GetProperty("text").GetString()!;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Ready(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    // Yields the first update, reports that the reader waits for the next one, and yields the rest after the gate opens.
    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(
        Task gate,
        TaskCompletionSource waiting,
        ChatResponseUpdate first,
        ChatResponseUpdate rest,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return first;
        waiting.SetResult();
        await gate.WaitAsync(ct);
        yield return rest;
    }
}
