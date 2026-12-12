// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text;
using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>Writes the events of a turn in the format of server-sent events and flushes each write.</summary>
/// <remarks>
///     An event consists of the line <c>id:</c> with the sequence, the line <c>event:</c> with the type, one line
///     <c>data:</c> per line of the data and an empty line. A browser sends the last <c>id</c> as <c>Last-Event-ID</c> when
///     it reconnects. The keep-alive is the comment line <c>: keep-alive</c>, which a client ignores.
/// </remarks>
internal sealed class ChatTurnEventStreamWriter(Stream body)
{
    private static readonly byte[] KeepAliveLine = Encoding.UTF8.GetBytes(": keep-alive\n\n");

    /// <summary>The media type of the event stream.</summary>
    public const string MediaType = "text/event-stream";

    /// <summary>Writes one event and flushes it to the client.</summary>
    /// <param name="turnEvent">The event.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task WriteEventAsync(ChatTurnEvent turnEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(turnEvent);
        var text = new StringBuilder()
            .Append("id: ").Append(turnEvent.Sequence.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append("event: ").Append(turnEvent.Type).Append('\n');

        // The stored data is compact JSON on one line. A line break in it would end the field, so each line gets a field.
        foreach (var line in turnEvent.Data.ReplaceLineEndings("\n").Split('\n'))
        {
            text.Append("data: ").Append(line).Append('\n');
        }

        text.Append('\n');
        await body.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()), ct).ConfigureAwait(false);
        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Writes the keep-alive comment and flushes it to the client.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task WriteKeepAliveAsync(CancellationToken ct)
    {
        await body.WriteAsync(KeepAliveLine, ct).ConfigureAwait(false);
        await body.FlushAsync(ct).ConfigureAwait(false);
    }
}
