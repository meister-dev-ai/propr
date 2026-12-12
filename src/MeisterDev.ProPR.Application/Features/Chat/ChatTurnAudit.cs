// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>What the audit log records about a chat turn.</summary>
/// <remarks>
///     An administrator traces with it which repository data went to which AI connection. A model call sends the earlier tool
///     results of the conversation again, so the repositories cover the whole conversation and not only the turn. The record
///     holds no text, no path and no tool result.
/// </remarks>
/// <param name="UserId">The user of the conversation.</param>
/// <param name="ClientId">The client.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="TurnId">The turn.</param>
/// <param name="Model">The AI connection and the configured model.</param>
/// <param name="Outcome">
///     <c>completed</c>, <c>stopped</c>, <c>failed</c>, or <c>lost</c> for a run that called the model and then lost the turn,
///     for example because the user deleted the conversation.
/// </param>
/// <param name="Totals">The model calls, the tool calls, the tokens and the cost of the turn.</param>
/// <param name="RefusedToolCalls">How many tool calls of the turn ProPR refused.</param>
/// <param name="Repositories">The host and the provider identifier of each repository whose data the tool results of the conversation hold.</param>
/// <param name="Definitions">The versions of the instructions, skills and the agent that the turn used, or null for none.</param>
public sealed record ChatTurnAudit(
    Guid UserId,
    Guid ClientId,
    Guid ConversationId,
    Guid TurnId,
    ChatModelReference Model,
    string Outcome,
    ChatTurnTotals Totals,
    int RefusedToolCalls,
    IReadOnlyList<string> Repositories,
    ChatTurnDefinitions? Definitions = null)
{
    /// <summary>
    ///     The versions that applied when the user sent the message, each as <c>{id}:{version}</c>: the selected agent, the
    ///     selected skill and the instructions. The list is empty when the turn ended without a model call, because the model
    ///     received none of their texts.
    /// </summary>
    public IReadOnlyList<string> AppliedVersions => this.Totals.ModelCalls == 0
        ? []
        :
        [
            .. new[] { this.Definitions?.Agent, this.Definitions?.Skill }.Concat(this.Definitions?.Instructions ?? [])
                .OfType<AiDefinitionVersionReference>()
                .Select(reference => string.Create(CultureInfo.InvariantCulture, $"{reference.Id:D}:{reference.Version}")),
        ];

    /// <summary>The outcome of a run that called the model and lost the turn.</summary>
    public const string Lost = "lost";

    /// <summary>The refused tool calls of a turn among the tool results of its conversation.</summary>
    /// <param name="turnId">The turn.</param>
    /// <param name="results">The tool results of the conversation with the turns that wrote them.</param>
    public static int CountRefused(Guid turnId, IEnumerable<(Guid? TurnId, ChatToolResult Result)> results) =>
        results.Count(entry => entry.TurnId == turnId && entry.Result.Outcome == ChatToolOutcome.Refused);

    /// <summary>The repositories whose data the tool results hold, each once and in a stable order.</summary>
    /// <param name="results">The tool results of the conversation with the turns that wrote them.</param>
    public static IReadOnlyList<string> RepositoriesOf(IEnumerable<(Guid? TurnId, ChatToolResult Result)> results) =>
        [.. results.SelectMany(entry => entry.Result.Repositories ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
