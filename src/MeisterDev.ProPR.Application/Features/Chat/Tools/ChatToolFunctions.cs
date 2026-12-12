// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The parts that the tools of the chat share.</summary>
internal static class ChatToolFunctions
{
    /// <summary>The most characters of an argument that an answer or a description repeats.</summary>
    public const int MaxEchoedCharacters = 200;

    /// <summary>The description of the parameter that names a repository.</summary>
    public const string RepositoryDescription = "The path of the repository as list_pull_requests names it, such as acme/shop.";

    /// <summary>How the results that are JSON objects are written.</summary>
    public static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    ///     Returns the repository of the scope with the path, or null with the answer for the model when the scope holds no
    ///     such repository or several.
    /// </summary>
    public static ChatScopeRepository? Resolve(this ChatReadScope scope, string? repository, out ChatToolAnswer? refusal)
    {
        var found = scope.FindRepositories(repository);
        var named = Cut(repository?.Trim() ?? string.Empty, MaxEchoedCharacters);
        refusal = found.Count switch
        {
            0 => ChatToolAnswer.Refused($"The repository {named} is not in the chat scope of {scope.ClientName}, or it does not exist."),
            1 => null,
            _ => ChatToolAnswer.Failed(
                $"The path {named} names {found.Count} repositories. Use one of these paths: {string.Join(", ", found.Select(match => match.Path))}."),
        };
        return refusal is null ? found[0] : null;
    }

    /// <summary>The start of a text with at most the given length. The cut does not leave half of a surrogate pair.</summary>
    public static string Cut(string text, int length) =>
        length >= text.Length ? text : text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    ///     The largest number of rows or characters whose serialized result stays within the limit of a tool result. The length
    ///     of the result grows with the number, so a binary search finds it. The answer is zero when no number fits.
    /// </summary>
    /// <param name="most">The number of rows or characters that the tool has.</param>
    /// <param name="maxCharacters">The most characters of the result.</param>
    /// <param name="serialize">Writes the result with the given number of rows or characters.</param>
    public static int MostThatFit(int most, int maxCharacters, Func<int, string> serialize)
    {
        var fits = 0;
        while (fits < most)
        {
            var candidate = serialize(most).Length <= maxCharacters ? most : (fits + most + 1) / 2;
            if (serialize(candidate).Length <= maxCharacters)
            {
                fits = candidate;
            }
            else
            {
                most = candidate - 1;
            }
        }

        return fits;
    }

    /// <summary>
    ///     The answer of a call whose shortest result exceeds the limit of a tool result. The name of the setting is at the
    ///     start, because the limit also cuts this answer.
    /// </summary>
    public static ChatToolAnswer LimitTooSmall(int maxCharacters) => ChatToolAnswer.Failed(
        string.Create(
            CultureInfo.InvariantCulture,
            $"{ChatTurnOptions.MaxToolResultCharactersSetting} is {maxCharacters}, which is too small for this result. An administrator can raise the value."));

    /// <summary>Puts the lines below the title that states their number, as many as fit into the result.</summary>
    public static (string Text, int Count) JoinWithin(IEnumerable<string> lines, int maxCharacters, Func<int, string> title)
    {
        var kept = lines.ToList();
        var length = kept.Sum(line => line.Length + 1);
        while (kept.Count > 0 && title(kept.Count).Length + length > maxCharacters)
        {
            length -= kept[^1].Length + 1;
            kept.RemoveAt(kept.Count - 1);
        }

        return (kept.Count == 0 ? title(0) : $"{title(kept.Count)}\n{string.Join('\n', kept)}", kept.Count);
    }

    /// <summary>A number as the results write it.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>An argument of a call as text, or null.</summary>
    public static string? Text(AIFunctionArguments arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>
    ///     The options of a function that returns the answer object itself, so the caller reads the outcome and the summary
    ///     beside the text.
    /// </summary>
    public static AIFunctionFactoryOptions DescribedAs(string name, string description) => new()
    {
        Name = name,
        Description = description,
        MarshalResult = static (result, _, _) => ValueTask.FromResult(result),
    };

    /// <summary>Marks a failure of a read as a failure inside ProPR.</summary>
    public static async Task<ChatToolAnswer> GuardAsync(string tool, Func<Task<ChatToolAnswer>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ChatToolFailedException(tool, ex);
        }
    }
}
