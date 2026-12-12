// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Combines the streamed text of an assistant message into <c>text.delta</c> events and writes them under the lease.</summary>
/// <remarks>
///     <para>
///         The batcher writes the pending text as one event <see cref="Interval" /> after the first pending character, or at
///         once when <see cref="MaxEventCharacters" /> characters are pending. One event therefore holds at most 4,000
///         characters, which keeps an event below 16 KB, and a turn of 300 seconds writes at most about 1,300 events.
///     </para>
///     <para>
///         Before another event, such as a tool event, the batcher writes the pending text in the same write, so the text
///         stays in front of the event. The final event of the turn takes the text that is still pending from
///         <see cref="ChatTurnEnd.WrittenCharacters" /> and writes it in the transaction of the end.
///     </para>
///     <para>
///         The batcher keeps at most <see cref="ChatTurnLimits.MaxAssistantCharacters" /> characters of text. It drops
///         further text, sets <see cref="LimitReached" /> and reads the stream to its end, so the usage of the model call
///         arrives. It counts the dropped characters for <see cref="EstimateOutputTokens" />.
///     </para>
/// </remarks>
public sealed class ChatTurnTextBatcher
{
    /// <summary>The most characters of text in one <c>text.delta</c> event.</summary>
    public const int MaxEventCharacters = 4_000;

    private readonly CancellationToken _leaseLost;
    private readonly ChatTurnLease _lease;
    private readonly int _maxCharacters;
    private readonly Guid _messageId;
    private readonly List<ChatResponseUpdate> _received = [];
    private readonly StringBuilder _text = new();
    private readonly TimeProvider _time;
    private readonly IChatTurnEventWriter _writer;
    private long _droppedCharacters;
    private DateTimeOffset? _pendingSince;

    /// <summary>Creates the batcher of one assistant message.</summary>
    /// <param name="writer">The event writer of the worker.</param>
    /// <param name="lease">The lease of the worker on the turn.</param>
    /// <param name="messageId">The assistant message that the text belongs to.</param>
    /// <param name="time">The clock of the interval.</param>
    /// <param name="leaseLost">Signalled when the worker no longer holds the lease.</param>
    /// <param name="maxCharacters">The most characters of text that the batcher keeps.</param>
    public ChatTurnTextBatcher(
        IChatTurnEventWriter writer,
        ChatTurnLease lease,
        Guid messageId,
        TimeProvider time,
        CancellationToken leaseLost,
        int maxCharacters = ChatTurnLimits.MaxAssistantCharacters)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(time);
        this._writer = writer;
        this._lease = lease;
        this._messageId = messageId;
        this._time = time;
        this._leaseLost = leaseLost;
        this._maxCharacters = maxCharacters;
    }

    /// <summary>The time after the first pending character at which the batcher writes the pending text.</summary>
    public static TimeSpan Interval { get; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The text of the message so far, written or pending.</summary>
    public string Text => this._text.ToString();

    /// <summary>The number of characters of <see cref="Text" /> that the batcher has written as events.</summary>
    public int WrittenCharacters { get; private set; }

    /// <summary>Whether the model wrote more text than the message holds, so the batcher dropped the rest.</summary>
    public bool LimitReached { get; private set; }

    /// <summary>
    ///     The usage that the provider reported in the updates read so far, or null. A provider sends the usage at the end of
    ///     the stream, so a stream that ended early through a stop, a lost lease or a stop of the instance usually has none.
    /// </summary>
    public UsageDetails? ReportedUsage => this._received.Count == 0 ? null : this._received.ToChatResponse().Usage;

    /// <summary>Whether the stream sent text, another content such as a tool call, or a usage, so the provider charges the call.</summary>
    public bool HasOutput => this._text.Length > 0 || this._received.Any(update => update.Contents.Count > 0);

    /// <summary>
    ///     Estimates the output tokens of the stream so far. The estimate covers the text that the batcher dropped after the
    ///     limit at the rate of the text that it kept, because the provider charges the whole output.
    /// </summary>
    /// <param name="countTokens">Counts the tokens of a text.</param>
    public long EstimateOutputTokens(Func<string, int> countTokens)
    {
        ArgumentNullException.ThrowIfNull(countTokens);
        long kept = countTokens(this.Text);
        return this._text.Length == 0 ? kept : kept + (long)Math.Ceiling((double)kept * this._droppedCharacters / this._text.Length);
    }

    /// <summary>When the batcher writes the pending text, or null while no text is pending.</summary>
    public DateTimeOffset? DueAt => this._pendingSince + Interval;

    private int Pending => this._text.Length - this.WrittenCharacters;

    /// <summary>Adds text and writes every complete event of <see cref="MaxEventCharacters" /> characters.</summary>
    /// <param name="text">The new text.</param>
    /// <returns>False when the worker lost the lease, so the run ends without a further write.</returns>
    public async Task<bool> AddAsync(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (this.LimitReached)
        {
            this._droppedCharacters += text.Length;
            return true;
        }

        var room = this._maxCharacters - this._text.Length;
        if (text.Length > room)
        {
            // The cut does not split a surrogate pair.
            var cut = room > 0 && char.IsHighSurrogate(text[room - 1]) ? room - 1 : room;
            this._text.Append(text, 0, cut);
            this._droppedCharacters = text.Length - cut;
            this.LimitReached = true;
        }
        else
        {
            this._text.Append(text);
        }

        if (this.Pending > 0)
        {
            this._pendingSince ??= this._time.GetUtcNow();
        }

        return this.Pending < MaxEventCharacters || await this.WriteAsync([], wholeEventsOnly: true).ConfigureAwait(false);
    }

    /// <summary>Writes the pending text.</summary>
    /// <returns>False when the worker lost the lease.</returns>
    public Task<bool> FlushAsync() => this.Pending == 0 ? Task.FromResult(true) : this.WriteAsync([], wholeEventsOnly: false);

    /// <summary>Writes the pending text and then the events in one write, so the text stays in front of the events.</summary>
    /// <param name="events">The events after the text, such as a tool event.</param>
    /// <returns>False when the worker lost the lease.</returns>
    public Task<bool> AppendAsync(IReadOnlyList<ChatTurnEventWrite> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return this.WriteAsync(events, wholeEventsOnly: false);
    }

    /// <summary>
    ///     Reads a streamed answer to its end, writes its text in events and returns the answer without its text. The text is
    ///     in <see cref="Text" />.
    /// </summary>
    /// <param name="updates">The stream of the model call.</param>
    /// <param name="ct">Cancellation token of the run.</param>
    /// <returns>The answer with the usage and the other content of the stream, or null when the worker lost the lease.</returns>
    public async Task<ChatResponse?> ReadAsync(IAsyncEnumerable<ChatResponseUpdate> updates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(updates);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stream = updates.GetAsyncEnumerator(reading.Token);
        Task<bool>? next = null;
        try
        {
            next = stream.MoveNextAsync().AsTask();
            while (true)
            {
                // While text is pending, the batcher waits for the next update only until the text is due.
                if (this.DueAt is { } due
                    && !await ChatTurnWaits.UntilAsync(next, due - this._time.GetUtcNow(), this._time, ct).ConfigureAwait(false))
                {
                    if (!await this.FlushAsync().ConfigureAwait(false))
                    {
                        return null;
                    }

                    continue;
                }

                if (!await next.ConfigureAwait(false))
                {
                    break;
                }

                var update = stream.Current;
                var text = update.Text;

                this.Keep(update);
                if (!await this.AddAsync(text).ConfigureAwait(false))
                {
                    return null;
                }

                next = stream.MoveNextAsync().AsTask();
            }

            return this._received.ToChatResponse();
        }
        finally
        {
            // A pending read of the stream ends before the stream is disposed.
            if (next is { IsCompleted: false })
            {
                await reading.CancelAsync().ConfigureAwait(false);
                try
                {
                    await next.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The read ends because of the cancellation above. The run reports the cause that ended the reading,
                    // so the failure of the abandoned read is not reported.
                }
            }

            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The text is in the batcher, so a kept update holds only the usage and the other content. The first update identifies
    // the response, and a later one without other content is not kept, so a long stream of text does not accumulate them.
    private void Keep(ChatResponseUpdate update)
    {
        update.Contents = [.. update.Contents.Where(content => content is not TextContent)];
        if (this._received.Count == 0 || update.Contents.Count > 0 || update.FinishReason is not null || update.AdditionalProperties is { Count: > 0 })
        {
            this._received.Add(update);
        }
    }

    private async Task<bool> WriteAsync(IReadOnlyList<ChatTurnEventWrite> after, bool wholeEventsOnly)
    {
        var events = new List<ChatTurnEventWrite>();
        var written = this.WrittenCharacters;

        // The second half of a surrogate pair can arrive with the next update, so the first half stays pending until then.
        // In front of another event, the whole text is written.
        var end = this._text.Length;
        if (after.Count == 0 && end > written && char.IsHighSurrogate(this._text[end - 1]))
        {
            end--;
        }

        while (end - written >= MaxEventCharacters || (!wholeEventsOnly && end > written))
        {
            var length = Math.Min(MaxEventCharacters, end - written);

            // An event does not end inside a surrogate pair.
            if (length == MaxEventCharacters && char.IsHighSurrogate(this._text[written + length - 1]))
            {
                length--;
            }

            events.Add(ChatTurnEvents.TextDelta(this._messageId, this._text.ToString(written, length)));
            written += length;
        }

        events.AddRange(after);
        if (events.Count == 0)
        {
            this._pendingSince = this.Pending > 0 ? this._time.GetUtcNow() : null;
            return true;
        }

        if (!await this._writer.AppendAsync(this._lease, events, this._leaseLost).ConfigureAwait(false))
        {
            return false;
        }

        this.WrittenCharacters = written;
        this._pendingSince = this.Pending > 0 ? this._time.GetUtcNow() : null;
        return true;
    }
}
