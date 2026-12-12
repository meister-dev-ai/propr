// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>Runs the tool calls of the model within a run.</summary>
/// <remarks>
///     A call that names an unknown tool, has invalid arguments or fails inside ProPR ends with a failed answer, so the
///     model can correct the call or answer without the data, and the turn goes on. The log entries hold the tool and the
///     turn, and no arguments.
/// </remarks>
public sealed partial class ChatToolExecutor(IReadOnlyList<ChatTool> tools, int maxResultCharacters, Guid turnId, ILogger logger)
{
    private const int MaxEchoedCharacters = 64;

    /// <summary>The most characters of a summary. The reason of a failed call can repeat an argument of the model.</summary>
    public const int MaxSummaryCharacters = 500;

    /// <summary>Returns what the call does, for the display before the call ends.</summary>
    /// <param name="call">The call of the model.</param>
    public string Describe(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return this.Find(call) is { } tool ? tool.Describe(new AIFunctionArguments(call.Arguments)) : $"Calling {NameOf(call)}";
    }

    /// <summary>The name of the called tool, or <c>unknown</c> when the model named a tool that the turn does not offer.</summary>
    /// <param name="call">The call of the model.</param>
    public string KnownName(FunctionCallContent call) => this.Find(call)?.Name ?? ChatTelemetry.UnknownTool;

    /// <summary>Runs the call and returns its answer.</summary>
    /// <param name="call">The call of the model.</param>
    /// <param name="ct">Cancellation token of the run.</param>
    public async Task<ChatToolAnswer> RunAsync(FunctionCallContent call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var answer = await this.InvokeAsync(call, ct).ConfigureAwait(false);
        if (answer.Outcome == ChatToolOutcome.Refused)
        {
            LogToolRefused(logger, call.Name, turnId);
        }

        return answer with { Result = Cut(answer.Result, maxResultCharacters), Summary = Cut(answer.Summary, MaxSummaryCharacters) };
    }

    private async Task<ChatToolAnswer> InvokeAsync(FunctionCallContent call, CancellationToken ct)
    {
        if (this.Find(call) is not { } tool)
        {
            return ChatToolAnswer.Failed(
                $"The tool {NameOf(call)} does not exist. Use one of these tools: {string.Join(", ", tools.Select(known => known.Name))}.");
        }

        if (call.Exception is not null)
        {
            return ChatToolAnswer.Failed($"The arguments of {tool.Name} are no JSON object.");
        }

        try
        {
            return (ChatToolAnswer)(await tool.Function.InvokeAsync(new AIFunctionArguments(call.Arguments), ct).ConfigureAwait(false))!;
        }
        catch (Exception ex) when (ex is ChatToolFailedException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // A cancellation without a signal of the run is a read that timed out.
            LogToolFailed(logger, tool.Name, turnId, ex);
            return ChatToolAnswer.Failed($"The tool {tool.Name} could not read the data.");
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            // The message of the exception names the parameter that is missing or has the wrong type.
            return ChatToolAnswer.Failed($"The arguments of {tool.Name} are invalid: {ex.Message}");
        }
    }

    private ChatTool? Find(FunctionCallContent call) => tools.FirstOrDefault(tool => string.Equals(tool.Name, call.Name, StringComparison.Ordinal));

    private static string NameOf(FunctionCallContent call) => Cut(call.Name, MaxEchoedCharacters);

    private static string Cut(string text, int length) =>
        length >= text.Length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The chat tool {Tool} refused a call of chat turn {TurnId}.")]
    private static partial void LogToolRefused(ILogger logger, string tool, Guid turnId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The chat tool {Tool} failed in chat turn {TurnId}.")]
    private static partial void LogToolFailed(ILogger logger, string tool, Guid turnId, Exception exception);
}
