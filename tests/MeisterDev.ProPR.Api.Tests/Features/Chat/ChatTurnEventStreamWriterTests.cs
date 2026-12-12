// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Api.Features.Chat;
using MeisterDev.ProPR.Application.Features.Chat;

namespace MeisterDev.ProPR.Api.Tests.Features.Chat;

/// <summary>The format of the server-sent events of a turn and of the keep-alive.</summary>
public sealed class ChatTurnEventStreamWriterTests
{
    [Fact]
    public async Task AnEventHasAnIdLineAnEventLineADataLineAndAnEmptyLine()
    {
        using var body = new MemoryStream();
        var writer = new ChatTurnEventStreamWriter(body);

        await writer.WriteEventAsync(
            new ChatTurnEvent(4, ChatTurnEventTypes.TextDelta, """{"messageId":"m-1","text":"Hello\nworld"}""", DateTimeOffset.UtcNow),
            CancellationToken.None);

        Assert.Equal(
            "id: 4\nevent: text.delta\ndata: {\"messageId\":\"m-1\",\"text\":\"Hello\\nworld\"}\n\n",
            Encoding.UTF8.GetString(body.ToArray()));
    }

    // A line break in the data would end the field, so each line of the data gets a data line of its own.
    [Fact]
    public async Task DataWithALineBreakGetsOneDataLinePerLine()
    {
        using var body = new MemoryStream();
        var writer = new ChatTurnEventStreamWriter(body);

        await writer.WriteEventAsync(
            new ChatTurnEvent(12, ChatTurnEventTypes.Usage, "{\r\n\"inputTokens\": 5\n}", DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal("id: 12\nevent: usage\ndata: {\ndata: \"inputTokens\": 5\ndata: }\n\n", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public async Task TheKeepAliveIsACommentLine()
    {
        using var body = new MemoryStream();

        await new ChatTurnEventStreamWriter(body).WriteKeepAliveAsync(CancellationToken.None);

        Assert.Equal(": keep-alive\n\n", Encoding.UTF8.GetString(body.ToArray()));
    }
}
