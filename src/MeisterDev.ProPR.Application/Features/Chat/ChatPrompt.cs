// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Chat.Definitions;
using MeisterDev.ProPR.Application.Features.Chat.Tools;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The messages of one model call.</summary>
/// <param name="Messages">The messages in their order.</param>
/// <param name="Tokens">The estimated input tokens of the messages and of the declaration of the tools.</param>
/// <param name="Cut">Whether ProPR left out older tool results or messages to stay within the context of the model.</param>
public sealed record ChatPromptRequest(IReadOnlyList<ChatMessage> Messages, long Tokens, bool Cut);

/// <summary>The conversation as the model reads it during the run of a turn.</summary>
/// <remarks>
///     <para>
///         The prompt holds the system prompt, the earlier turns with their tool calls and results, the message of the turn
///         and the completed steps of the turn. A failed answer has no text and stays out.
///     </para>
///     <para>
///         The reasoning and the provider data of a step go back to the provider only while the turn runs, because a provider
///         checks them against the model that wrote them and the user can select another model for the next message. The tool
///         calls of earlier turns carry new identifiers for the same reason: providers accept different forms, and
///         the form <c>call00001</c> suits all of them.
///     </para>
///     <para>
///         An earlier turn can hold calls of tools that this turn does not declare, because the user selected an agent with
///         fewer tools or an administrator changed the chat scope. A provider can refuse such a request, so the prompt states
///         each of these calls as a line of text in the message of the assistant and leaves out its result.
///     </para>
///     <para>
///         The text of a skill that the user selected follows the message of the turn. In later turns, a line with the name
///         of the skill takes its place, so a long skill does not stay in the context.
///     </para>
///     <para>
///         When the estimate exceeds the context of the model, <see cref="Fit" /> first replaces the oldest tool results by a
///         line that describes them and then leaves out the oldest turns. When that is not enough, it cuts the longest
///         results of the newest step. The message of the turn always stays complete.
///     </para>
///     <para>
///         A client administrator can remove a repository from the chat scope while a conversation holds its data. A line
///         without any of the data then takes the place of the stored results. The answers of the model stay, because they
///         are part of the conversation that the user reads.
///     </para>
/// </remarks>
public sealed class ChatPrompt
{
    /// <summary>The size of the context when neither the model nor its catalog entry states one.</summary>
    public const int DefaultContextTokens = 128_000;

    /// <summary>The tokens of the context that stay free for the answer.</summary>
    public const int OutputReserveTokens = 8_192;

    // The estimate sees neither the framing of the messages nor the tokenizer of every model.
    private const double UsableShare = 0.9;
    private const int SystemTurn = -1;

    private readonly Queue<string?> _callIds = new();
    private readonly HashSet<string> _declared;
    private readonly List<Entry> _entries = [];
    private readonly Func<string?, int> _estimate;
    private readonly HashSet<string> _repositories;
    private readonly long _toolTokens;
    private int _renamedCalls;
    private int _turn;

    /// <summary>Creates the prompt of a run.</summary>
    /// <param name="systemPrompt">The system prompt.</param>
    /// <param name="messages">The stored messages of the conversation in their order.</param>
    /// <param name="turnId">The turn.</param>
    /// <param name="userMessageId">The message of the user that the turn answers.</param>
    /// <param name="tools">The functions that the model can call.</param>
    /// <param name="repositories">The <see cref="ChatScopeRepository.Key" /> of each repository in the chat scope of the run.</param>
    /// <param name="estimate">Estimates the tokens of a text.</param>
    /// <param name="skill">The skill that the user selected for the message, or null.</param>
    public ChatPrompt(
        string systemPrompt,
        IReadOnlyList<ChatStoredMessage> messages,
        Guid turnId,
        Guid userMessageId,
        IReadOnlyList<AIFunction> tools,
        IReadOnlyCollection<string> repositories,
        Func<string?, int> estimate,
        ChatSetupSelectedSkill? skill = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(estimate);
        this._estimate = estimate;
        this._repositories = new HashSet<string>(repositories, StringComparer.Ordinal);
        this._declared = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        this._toolTokens = tools.Sum(tool => (long)estimate($"{tool.Name} {tool.Description} {tool.JsonSchema.GetRawText()}"));
        this.Add(new ChatMessage(ChatRole.System, systemPrompt), SystemTurn);

        foreach (var message in messages.Where(message => message.Id != userMessageId && message.TurnId != turnId))
        {
            this.AddEarlier(message);
        }

        // A message whose only content were calls of undeclared tools without results has nothing left to send.
        this._entries.RemoveAll(entry => entry.Message.Contents.Count == 0);

        this._turn++;
        this.Add(
            new ChatMessage(ChatRole.User, UserText(messages.FirstOrDefault(message => message.Id == userMessageId)?.Content) + SkillText(skill)), this._turn);
        this.RequiredTokens = this._toolTokens + this._entries.Where(entry => entry.Turn == SystemTurn || entry.Turn == this._turn).Sum(entry => entry.Tokens);
        foreach (var message in messages.Where(message => message.TurnId == turnId && message.Id != userMessageId))
        {
            if (message.Content.ToolCalls is { Count: > 0 })
            {
                this.AddAssistant(message.Content, true);
                this.StepCount++;
            }
            else if (message.Content.ToolResult is { } result)
            {
                this.AddResult(result.CallId, result);
            }
        }
    }

    /// <summary>
    ///     The estimated tokens that every model call of the turn needs at least: the system prompt, the declaration of the
    ///     tools and the message of the user with the selected skill.
    /// </summary>
    public long RequiredTokens { get; }

    /// <summary>The number of completed steps of the turn.</summary>
    public int StepCount { get; private set; }

    /// <summary>Returns the tokens that a model call can use for its input.</summary>
    /// <param name="maxInputTokens">The most input tokens of the model, or null.</param>
    /// <param name="maxContextTokens">The context of the model, or null.</param>
    public static long InputBudget(int? maxInputTokens, int? maxContextTokens)
    {
        // The context holds the input and the answer, and an input limit holds the input alone.
        var context = maxContextTokens is > 0 ? maxContextTokens.Value : maxInputTokens is > 0 ? int.MaxValue : DefaultContextTokens;
        var input = context - Math.Min(OutputReserveTokens, context / 2);
        return (long)((maxInputTokens is > 0 ? Math.Min(maxInputTokens.Value, input) : input) * UsableShare);
    }

    /// <summary>Returns the tokens that the model accepts as input.</summary>
    /// <param name="maxInputTokens">The most input tokens of the model, or null.</param>
    /// <param name="maxContextTokens">The context of the model, or null.</param>
    public static int ContextTokens(int? maxInputTokens, int? maxContextTokens) =>
        maxInputTokens is > 0 ? maxInputTokens.Value : maxContextTokens is > 0 ? maxContextTokens.Value : DefaultContextTokens;

    /// <summary>Adds a completed step of the turn.</summary>
    /// <param name="step">The step.</param>
    public void AddStep(ChatTurnStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        this.AddAssistant(step.Content, true);
        foreach (var tool in step.Tools)
        {
            this.AddResult(tool.Result.CallId, tool.Result);
        }

        this.StepCount++;
    }

    /// <summary>Returns the messages of the next model call within the budget.</summary>
    /// <param name="budgetTokens">The most input tokens of the call, as <see cref="InputBudget" /> returns them.</param>
    public ChatPromptRequest Fit(long budgetTokens)
    {
        var total = this._toolTokens + this._entries.Sum(entry => entry.Tokens);
        if (total <= budgetTokens)
        {
            return new ChatPromptRequest([.. this._entries.Select(entry => entry.Message)], total, false);
        }

        var entries = new List<Entry>(this._entries);
        var newestStep = entries.FindLastIndex(entry => entry.Message.Role != ChatRole.Tool);
        var cut = false;
        for (var index = 0; index < newestStep && total > budgetTokens; index++)
        {
            if (entries[index].Short is { } shorter && shorter.Tokens < entries[index].Tokens)
            {
                total -= entries[index].Tokens - shorter.Tokens;
                entries[index] = shorter;
                cut = true;
            }
        }

        for (var turn = 0; turn < this._turn && total > budgetTokens; turn++)
        {
            total -= entries.Where(entry => entry.Turn == turn).Sum(entry => entry.Tokens);
            cut |= entries.RemoveAll(entry => entry.Turn == turn) > 0;
        }

        if (total > budgetTokens)
        {
            total = this.CutNewestResults(entries, total, budgetTokens);
            cut = true;
        }

        return new ChatPromptRequest([.. entries.Select(entry => entry.Message)], total, cut);
    }

    // The results of the newest step share what the other messages leave of the budget. A result that needs less than its
    // share leaves the rest to the longer ones.
    private long CutNewestResults(List<Entry> entries, long total, long budgetTokens)
    {
        var first = entries.FindLastIndex(entry => entry.Message.Role != ChatRole.Tool) + 1;
        var left = budgetTokens - total + entries.Skip(first).Sum(entry => entry.Tokens);
        foreach (var (position, index) in Enumerable.Range(first, entries.Count - first).OrderBy(index => entries[index].Tokens).Index())
        {
            var entry = entries[index];
            var share = Math.Max(0, left) / (entries.Count - first - position);
            if (entry.Tokens > share)
            {
                var result = (FunctionResultContent)entry.Message.Contents[0];
                var text = (string)result.Result!;
                var length = (int)(text.Length * share / entry.Tokens);
                var kept = length > 0 && char.IsHighSurrogate(text[length - 1]) ? text[..(length - 1)] : text[..length];
                var shorter = $"{kept}\n[ProPR cut this result, because it exceeds the context of the model. Read less data with one call.]";
                entries[index] = new Entry(ResultMessage(result.CallId, shorter), entry.Turn, this.Estimate(shorter));
            }

            left -= entries[index].Tokens;
            total -= entry.Tokens - entries[index].Tokens;
        }

        return total;
    }

    // The view context tells the model what "this file" or "these lines" means. It names the place and holds no content, so
    // the model reads the content with a tool.
    private static string UserText(ChatMessageContent? content)
    {
        var text = content?.Text ?? string.Empty;
        if (content?.ViewContext is not { Tab: { Length: > 0 } tab } view)
        {
            return text;
        }

        var place = view.Path is { Length: > 0 } path ? $" at {path}" : string.Empty;
        var lines = (view.StartLine, view.EndLine) switch
        {
            ({ } start, { } end) when start != end => string.Create(CultureInfo.InvariantCulture, $", lines {start} to {end}"),
            ({ } start, _) => string.Create(CultureInfo.InvariantCulture, $", line {start}"),
            (null, { } end) => string.Create(CultureInfo.InvariantCulture, $", line {end}"),
            _ => string.Empty,
        };
        return $"{text}\n\n[The user has the {char.ToUpperInvariant(tab[0])}{tab[1..]} tab of the pull request open{place}{lines}.]";
    }

    private static string SkillText(ChatSetupSelectedSkill? skill)
    {
        if (skill is null)
        {
            return string.Empty;
        }

        var files = skill.FilePaths.Count == 0
            ? string.Empty
            : $"\n\nFiles of the skill, which {DefinitionChatTools.ReadSkillFile} returns: {string.Join(", ", skill.FilePaths)}.";
        return $"\n\n[The user selected the skill {skill.Name} for this message. Follow its procedure:]\n\n{skill.Text}{files}";
    }

    private static string EarlierUserText(ChatMessageContent content) =>
        content.Skill is { } skill
            ? $"{UserText(content)}\n\n[The user selected the skill {skill.Name} for this message.]"
            : UserText(content);

    private void AddEarlier(ChatStoredMessage message)
    {
        switch (message.Role)
        {
            case ChatMessageRole.User when !string.IsNullOrEmpty(message.Content.Text):
                this._turn++;
                this.Add(new ChatMessage(ChatRole.User, EarlierUserText(message.Content)), this._turn);
                break;
            case ChatMessageRole.Assistant when message.Status != ChatMessageStatus.Failed
                                                && (!string.IsNullOrEmpty(message.Content.Text) || message.Content.ToolCalls is { Count: > 0 }):
                this.AddAssistant(message.Content, false);
                break;
            case ChatMessageRole.Tool when message.Content.ToolResult is { } result && this._callIds.TryDequeue(out var callId):
                if (callId is null)
                {
                    this.AddUndeclaredCall(result, DecisionText(result, message.CommentState));
                }
                else
                {
                    this.AddResult(callId, result, DecisionText(result, message.CommentState));
                }

                break;
        }
    }

    private void AddAssistant(ChatMessageContent content, bool ofThisTurn)
    {
        var contents = new List<AIContent>();
        if (ofThisTurn)
        {
            contents.AddRange(
                (content.Reasoning ?? []).Select(reasoning => new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData }));
        }

        if (!string.IsNullOrEmpty(content.Text))
        {
            contents.Add(new TextContent(content.Text));
        }

        // The results of a step follow in the order of its calls, so the new identifiers pair them.
        this._callIds.Clear();
        var calls = new List<ChatToolCall>();
        foreach (var call in content.ToolCalls ?? [])
        {
            if (!ofThisTurn && !this._declared.Contains(call.Name))
            {
                this._callIds.Enqueue(null);
                continue;
            }

            calls.Add(call);
            var id = call.Id;
            if (!ofThisTurn)
            {
                id = string.Create(CultureInfo.InvariantCulture, $"call{++this._renamedCalls:D5}");
                this._callIds.Enqueue(id);
            }

            contents.Add(
                new FunctionCallContent(id, call.Name, JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments))
                {
                    AdditionalProperties = ofThisTurn && call.ProviderData is { Count: > 0 } data
                        ? new AdditionalPropertiesDictionary(data.Select(entry => KeyValuePair.Create(entry.Key, (object?)entry.Value)))
                        : null,
                });
        }

        var tokens = (content.Reasoning ?? []).Where(_ => ofThisTurn).Sum(reasoning => this.Estimate(reasoning.Text) + this.Estimate(reasoning.ProtectedData))
                     + this.Estimate(content.Text)
                     + calls.Sum(call => this.Estimate(call.Name) + this.Estimate(call.Arguments));

        // Without the results of undeclared tools, two messages of the assistant can follow each other. Some providers accept
        // only alternating roles, so the second message continues the first.
        if (this._entries[^1] is { Message: { } previous } last && previous.Role == ChatRole.Assistant)
        {
            this._entries[^1] = new Entry(new ChatMessage(ChatRole.Assistant, [.. previous.Contents, .. contents]), this._turn, last.Tokens + tokens);
            return;
        }

        this._entries.Add(new Entry(new ChatMessage(ChatRole.Assistant, contents), this._turn, tokens));
    }

    // The line stands in front of the calls of the message, because the results of the calls must follow them directly.
    private void AddUndeclaredCall(ChatToolResult result, string? decision)
    {
        var index = this._entries.FindLastIndex(entry => entry.Message.Role == ChatRole.Assistant);
        var entry = this._entries[index];
        var line = this.IsInScope(result)
            ? $"[For an earlier message, the tool {result.ToolName} ran: {result.Summary}. The tool and its result are not available for this message.{After(decision)}]"
            : $"[For an earlier message, the tool {result.ToolName} ran. Its result holds data of a repository that the chat scope does not contain any more.]";
        var contents = entry.Message.Contents.ToList();
        var firstCall = contents.FindIndex(content => content is FunctionCallContent);
        contents.Insert(firstCall < 0 ? contents.Count : firstCall, new TextContent(line));
        this._entries[index] = new Entry(new ChatMessage(ChatRole.Assistant, contents), entry.Turn, entry.Tokens + this.Estimate(line));
    }

    private bool IsInScope(ChatToolResult result) => result.Repositories?.All(this._repositories.Contains) != false;

    // Tells the model in a later turn what became of a comment that it prepared.
    private static string? DecisionText(ChatToolResult result, ChatPreparedCommentState state) => result.Comment is null
        ? null
        : state switch
        {
            ChatPreparedCommentState.Posted => "The user posted this comment, possibly with another text.",
            ChatPreparedCommentState.Discarded => "The user discarded this comment.",
            ChatPreparedCommentState.InReview => "The comment is in the review of the user and not posted so far.",
            _ => "The user has not posted this comment so far.",
        };

    private void AddResult(string callId, ChatToolResult result, string? addition = null)
    {
        if (!this.IsInScope(result))
        {
            var refused =
                $"[ProPR left out this result of {result.ToolName}, because it holds data of a repository that the chat scope does not contain any more.]";
            this._entries.Add(new Entry(ResultMessage(callId, refused), this._turn, this.Estimate(refused)));
            return;
        }

        var line =
            $"[ProPR left out this result of {result.ToolName}, because the conversation exceeds the context of the model: {result.Summary}. {(addition is null ? "Call the tool again when the answer needs the data." : addition)}]";
        var text = addition is null ? result.Result : $"{result.Result}\n[{addition}]";
        this._entries.Add(
            new Entry(ResultMessage(callId, text), this._turn, this.Estimate(text))
            {
                Short = new Entry(ResultMessage(callId, line), this._turn, this.Estimate(line)),
            });
    }

    private static string After(string? sentence) => sentence is null ? string.Empty : $" {sentence}";

    private void Add(ChatMessage message, int turn) => this._entries.Add(new Entry(message, turn, this.Estimate(message.Text)));

    private static ChatMessage ResultMessage(string callId, string text) => new(ChatRole.Tool, [new FunctionResultContent(callId, text)]);

    private long Estimate(string? text) => string.IsNullOrEmpty(text) ? 0 : this._estimate(text);

    private sealed record Entry(ChatMessage Message, int Turn, long Tokens)
    {
        /// <summary>The line that replaces a tool result, or null for another message.</summary>
        public Entry? Short { get; init; }
    }
}
