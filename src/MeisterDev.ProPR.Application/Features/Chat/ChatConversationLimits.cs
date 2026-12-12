// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The limits of a conversation and the rules for its title.</summary>
/// <remarks>
///     <para>
///         The text of a conversation counts the characters of the content of its messages in plain text, not the length
///         of the stored form. A user message holds at most 16,000 characters, a tool result as many as the installation
///         allows, 16,000 by default, and an assistant message at most 32,000 characters of text. An assistant message with
///         tool calls also holds the arguments of the calls and the reasoning of the model, whose length the
///         output limit of the model bounds.
///     </para>
///     <para>
///         A title counts text elements, the characters as a reader sees them, on both paths: the title from the first
///         message and the title that a user gives. Both paths also keep a title within <see cref="MaxTitleLength" /> UTF-16
///         code units. A title that ProPR derived from a first message is therefore always a valid title for a rename.
///     </para>
/// </remarks>
public static class ChatConversationLimits
{
    /// <summary>A conversation accepts a new turn while it holds fewer messages than this.</summary>
    public const int MaxMessages = 400;

    /// <summary>A conversation accepts a new turn while its text holds fewer characters than this, 4 MiB.</summary>
    public const long MaxContentCharacters = 4L * 1024 * 1024;

    /// <summary>The number of characters of the first message that the title takes.</summary>
    public const int TitleCharacters = 60;

    /// <summary>The most characters of a title that the user gives a conversation.</summary>
    public const int MaxTitleCharacters = 200;

    /// <summary>
    ///     The most UTF-16 code units of a title, the length of the title column of the pull request list. A text element can
    ///     carry any number of combining marks, so the limit of 200 text elements alone does not bound the size of a title.
    /// </summary>
    public const int MaxTitleLength = 1024;

    /// <summary>The number of conversations of a page when the request states no limit.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>The most conversations of a page.</summary>
    public const int MaxPageSize = 100;

    /// <summary>Whether a conversation with this number of messages and this amount of text accepts a new turn.</summary>
    /// <param name="messageCount">The number of stored messages.</param>
    /// <param name="contentCharacters">The characters of the stored content of the messages.</param>
    public static bool AcceptsTurn(int messageCount, long contentCharacters) =>
        messageCount < MaxMessages && contentCharacters < MaxContentCharacters;

    /// <summary>
    ///     Returns the title of a conversation from its first message: the first 60 characters, with every run of white space
    ///     replaced by one space, or null when the message holds no other character. A character is a text element, so the
    ///     title never ends in half of a surrogate pair or without the combining mark of its last letter. The title takes
    ///     fewer characters when 60 would exceed <see cref="MaxTitleLength" /> UTF-16 code units.
    /// </summary>
    /// <remarks>
    ///     A message whose first text element alone exceeds the bound gives no title, and the next message of the user gives
    ///     the title.
    /// </remarks>
    /// <param name="text">The text of the first message.</param>
    public static string? TitleFromFirstMessage(string? text)
    {
        var normalized = NormalizeWhiteSpace(text);
        var length = 0;
        var elements = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(normalized);
        while (elements < TitleCharacters && enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            if (length + element.Length > MaxTitleLength)
            {
                break;
            }

            length += element.Length;
            elements++;
        }

        var title = normalized[..length].TrimEnd();
        return title.Length == 0 ? null : title;
    }

    /// <summary>
    ///     Returns the title that a user gives a conversation, with every run of white space replaced by one space, or null
    ///     when it is empty, holds more than <see cref="MaxTitleCharacters" /> text elements or more than
    ///     <see cref="MaxTitleLength" /> UTF-16 code units.
    /// </summary>
    /// <param name="title">The title of the request.</param>
    public static string? NormalizeTitle(string? title)
    {
        var normalized = NormalizeWhiteSpace(title);
        return normalized.Length is > 0 and <= MaxTitleLength && new StringInfo(normalized).LengthInTextElements <= MaxTitleCharacters
            ? normalized
            : null;
    }

    /// <summary>
    ///     Returns the characters of the content of a message in plain text: the text, the tab and the path of the view
    ///     context, the identifier, the name, the arguments and the provider data of each tool call, the
    ///     reasoning, and the call identifier, the tool name, the result and the summary of a
    ///     tool result with the texts of a prepared comment.
    /// </summary>
    /// <param name="content">The content of the message.</param>
    public static long ContentCharacters(ChatMessageContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        long characters = Length(content.Text) + Length(content.ViewContext?.Tab) + Length(content.ViewContext?.Path);
        foreach (var call in content.ToolCalls ?? [])
        {
            characters += Length(call.Id) + Length(call.Name) + Length(call.Arguments);
            characters += call.ProviderData?.Sum(entry => (long)entry.Key.Length + entry.Value.Length) ?? 0;
        }

        foreach (var reasoning in content.Reasoning ?? [])
        {
            characters += Length(reasoning.Text) + Length(reasoning.ProtectedData);
        }

        if (content.ToolResult is { } result)
        {
            characters += Length(result.CallId) + Length(result.ToolName) + Length(result.Result) + Length(result.Summary);
        }

        if (content.ToolResult?.Comment is { } comment)
        {
            characters += Length(comment.RepositoryPath) + Length(comment.ThreadText) + Length(comment.Content.Text) + Length(comment.Content.ThreadKey) +
                          Length(comment.Content.Anchor?.Path) + Length(comment.Content.Anchor?.Quote);
        }

        return characters;
    }

    private static int Length(string? value) => value?.Length ?? 0;

    private static string NormalizeWhiteSpace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }
}
