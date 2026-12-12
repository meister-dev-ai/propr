// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>Splits a long text result of a tool into parts that the model requests one after another.</summary>
internal static class ChatTextParts
{
    /// <summary>The least characters of the text in a part. A smaller limit would give a part little more than its first line.</summary>
    private const int MinPartCharacters = 200;

    /// <summary>
    ///     Returns a part of the text below a line with the title, the number of the part and, before the last part, the call
    ///     that returns the next one. Returns null when the text has no such part or when the limit leaves no space for a part.
    /// </summary>
    /// <param name="tool">The name of the tool.</param>
    /// <param name="title">What the text is, in one line.</param>
    /// <param name="text">The complete text.</param>
    /// <param name="part">The requested part, from 1.</param>
    /// <param name="maxCharacters">The most characters of the result with its first line.</param>
    /// <param name="count">How many parts the text has; 0 when the limit leaves no space for a part.</param>
    public static string? Read(string tool, string title, string text, int part, int maxCharacters, out int count)
    {
        var longestFirstLine = FirstLine(tool, title, int.MaxValue - 1, int.MaxValue).Length;
        var size = maxCharacters - longestFirstLine - 1;
        if (size < MinPartCharacters)
        {
            count = 0;
            return null;
        }

        var parts = Split(text, size);
        count = parts.Count;
        return part >= 1 && part <= count ? $"{FirstLine(tool, title, part, count)}\n{parts[part - 1]}" : null;
    }

    /// <summary>Splits the text into parts of at most the given size, after the end of a line where the part has one.</summary>
    internal static IReadOnlyList<string> Split(string text, int size)
    {
        var parts = new List<string>();
        var start = 0;
        while (text.Length - start > size)
        {
            var last = start + size - 1;
            var lineEnd = text.LastIndexOf('\n', last, size);
            var next = lineEnd >= 0 ? lineEnd + 1 : char.IsHighSurrogate(text[last]) ? last : last + 1;
            parts.Add(text[start..next]);
            start = next;
        }

        parts.Add(text[start..]);
        return parts;
    }

    private static string FirstLine(string tool, string title, int part, int count) =>
        part < count
            ? string.Create(CultureInfo.InvariantCulture, $"{title}, part {part} of {count}. Call {tool} with part {part + 1} for the next part.")
            : string.Create(CultureInfo.InvariantCulture, $"{title}, part {part} of {count}.");
}
