// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.ComponentModel;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Interfaces;
using Microsoft.Extensions.AI;
using static MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolFunctions;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>The tools of a run that ask ProCursor about the knowledge sources of the chat scope.</summary>
/// <remarks>
///     ProCursor reads a query without a source as a query of every source of the client. Each tool therefore names the
///     sources of the chat scope in every query.
/// </remarks>
public sealed class ProCursorChatTools(ChatReadScope scope, IProCursorGateway gateway, ChatToolContext context, int maxResultCharacters)
{
    /// <summary>The name of the tool that asks a question about the knowledge sources.</summary>
    public const string AskKnowledge = "ask_procursor_knowledge";

    /// <summary>The name of the tool that looks up a symbol.</summary>
    public const string GetSymbolInfo = "get_procursor_symbol_info";

    /// <summary>The most relations of a symbol that one call returns.</summary>
    public const int MaxRelations = 20;

    private const int MaxMatches = 5;

    // The names of the sources in the tools. Sources with the same display name carry the start of their identifier as well.
    private readonly Dictionary<Guid, string> _names = scope.ProCursorSources
        .GroupBy(source => source.DisplayName, StringComparer.OrdinalIgnoreCase)
        .SelectMany(group => group.Select(source => (
            source.SourceId,
            Name: group.Count() == 1 ? source.DisplayName : $"{source.DisplayName} ({source.SourceId.ToString("N")[..8]})")))
        .ToDictionary(entry => entry.SourceId, entry => entry.Name);

    /// <summary>Returns the name under which a tool result lists a ProCursor source among the repositories of its data.</summary>
    /// <param name="sourceId">The source.</param>
    public static string KeyOf(Guid sourceId) => $"procursor:{sourceId}";

    /// <summary>Returns the tools, or none without ProCursor and without a source in the chat scope.</summary>
    public IReadOnlyList<ChatTool> Create() => !gateway.IsConfigured || scope.ProCursorSources.Count == 0
        ? []
        :
        [
            new ChatTool(
                AIFunctionFactory.Create(
                    this.AskKnowledgeAsync,
                    DescribedAs(
                        AskKnowledge,
                        $"Asks ProCursor a question about the indexed repositories and wikis of the client and returns at most {MaxMatches} excerpts with path and commit. The indexed sources are: {SourceNames()}.")),
                _ => "Asking ProCursor"),
            new ChatTool(
                AIFunctionFactory.Create(
                    this.GetSymbolInfoAsync,
                    DescribedAs(
                        GetSymbolInfo,
                        "Looks up a symbol in the indexed repositories with ProCursor and returns its definition and its relations, such as references and calls.")),
                arguments => $"Looking up {Cut(Text(arguments, "symbol") ?? "?", MaxEchoedCharacters)} with ProCursor"),
        ];

    private Task<ChatToolAnswer> AskKnowledgeAsync(
        [Description("The question.")] string question,
        [Description("The name of one indexed source. Without it, ProCursor searches all of them.")]
        string? source = null,
        CancellationToken ct = default) =>
        GuardAsync(
            AskKnowledge,
            async () =>
            {
                var sources = scope.ProCursorSources;
                if (!string.IsNullOrWhiteSpace(source))
                {
                    sources =
                    [
                        .. sources.Where(candidate => string.Equals(this._names[candidate.SourceId], source.Trim(), StringComparison.OrdinalIgnoreCase))
                    ];
                    if (sources.Count == 0)
                    {
                        var alike = scope.ProCursorSources
                            .Where(candidate => string.Equals(candidate.DisplayName, source.Trim(), StringComparison.OrdinalIgnoreCase))
                            .Select(candidate => this._names[candidate.SourceId])
                            .ToList();
                        return alike.Count > 0
                            ? ChatToolAnswer.Failed($"Several sources have this name. Use one of: {string.Join(", ", alike)}.")
                            : ChatToolAnswer.Refused(
                                $"The source {Cut(source.Trim(), MaxEchoedCharacters)} is not in the chat scope of {scope.ClientName}, or it does not exist.");
                    }
                }

                var ids = sources.Select(candidate => candidate.SourceId).ToList();
                var answer = await gateway.AskKnowledgeAsync(
                        new ProCursorKnowledgeQueryRequest(context.Client.ClientId, question, ids, MaxResults: MaxMatches), ct)
                    .ConfigureAwait(false);
                var matches = answer.Results.Where(match => ids.Contains(match.SourceId)).Take(MaxMatches).ToList();
                var skipped = ids.Where(id => answer.SkippedSourceIds?.Contains(id) == true).ToList();
                var longest = matches.Select(match => match.Excerpt.Length).DefaultIfEmpty().Max();
                return this.Fitted(
                    longest,
                    Serialize,
                    $"{matches.Count} excerpts from ProCursor",
                    [.. matches.Select(match => match.SourceId).Concat(skipped).Distinct().Select(KeyOf)]);

                string Serialize(int kept) => JsonSerializer.Serialize(
                    new
                    {
                        status = answer.Status,
                        reason = answer.NoResultReason,
                        matches = matches.Select(match => new
                        {
                            source = this._names[match.SourceId],
                            branch = match.Branch,
                            commit = match.CommitSha,
                            path = match.ContentPath,
                            title = match.Title,
                            excerpt = Cut(match.Excerpt, kept),
                            excerptCut = TrueOrAbsent(match.Excerpt.Length > kept),
                            freshness = match.FreshnessStatus,
                        }),
                        notSearched = skipped.Count == 0 ? null : skipped.Select(id => this._names[id]),
                    },
                    ResultJson);
            });

    private Task<ChatToolAnswer> GetSymbolInfoAsync(
        [Description("The name of the symbol.")] string symbol,
        [Description("How ProCursor matches the symbol: name (the default), qualifiedName or symbolKey.")]
        string? queryMode = null,
        CancellationToken ct = default) =>
        GuardAsync(
            GetSymbolInfo,
            async () =>
            {
                // A symbol query names one source, so the tool asks the sources in turn and returns every source that knows
                // the symbol.
                var found = new List<(ChatProCursorSourceCandidate Source, ProCursorSymbolMatchDto Symbol, ProCursorSymbolInsightDto Insight)>();
                var notSearched = new List<(Guid Source, string Reason)>();
                foreach (var source in scope.ProCursorSources)
                {
                    var insight = await gateway.GetSymbolInsightAsync(
                            new ProCursorSymbolQueryRequest(
                                context.Client.ClientId,
                                symbol,
                                string.IsNullOrWhiteSpace(queryMode) ? "name" : queryMode.Trim(),
                                source.SourceId,
                                MaxRelations: MaxRelations),
                            ct)
                        .ConfigureAwait(false);
                    if (insight.Symbol is { } known)
                    {
                        found.Add((source, known, insight));
                    }
                    else if (ReasonWithoutSearch(insight.Status) is { } reason)
                    {
                        notSearched.Add((source.SourceId, reason));
                    }
                }

                string[] keys = [.. found.Select(entry => KeyOf(entry.Source.SourceId)), .. notSearched.Select(entry => KeyOf(entry.Source))];
                var named = Cut(symbol.Trim(), MaxEchoedCharacters);
                if (found.Count == 0)
                {
                    var left = notSearched.Count == 0
                        ? string.Empty
                        : $" ProCursor could not search {string.Join(", ", notSearched.Select(entry => $"{this._names[entry.Source]} ({entry.Reason})"))}.";
                    return notSearched.Count == scope.ProCursorSources.Count
                        ? ChatToolAnswer.Failed($"ProCursor searched no source for the symbol {named}.{left}")
                        : ChatToolAnswer.Ok($"No source that ProCursor searched holds the symbol {named}.{left}", $"No source with {named}", keys);
                }

                var longestSignature = maxResultCharacters / (2 * found.Count);
                return this.Fitted(
                    MaxRelations,
                    Serialize,
                    $"{named} in {found.Count} sources",
                    keys);

                string Serialize(int kept) => JsonSerializer.Serialize(
                    new
                    {
                        symbols = found.Select(entry => new
                        {
                            source = this._names[entry.Source.SourceId],
                            symbol = entry.Symbol with { Signature = Cut(entry.Symbol.Signature, longestSignature) },
                            signatureCut = TrueOrAbsent(entry.Symbol.Signature.Length > longestSignature),
                            relations = entry.Insight.Relations.Take(kept),
                            // ProCursor returns no more relations than requested, so a full list can be incomplete.
                            relationsCut = TrueOrAbsent(entry.Insight.Relations.Count > kept || entry.Insight.Relations.Count >= MaxRelations),
                            freshness = entry.Insight.FreshnessStatus,
                        }),
                        notSearched = notSearched.Count == 0
                            ? null
                            : notSearched.Select(entry => new { source = this._names[entry.Source], reason = entry.Reason }),
                    },
                    ResultJson);
            });

    // Why ProCursor could not look for a symbol in a source, or null when it looked.
    private static string? ReasonWithoutSearch(string status) => status switch
    {
        "unavailable" => "the index is not ready",
        "unsupportedLanguage" => "the index does not support symbols",
        _ => null,
    };

    // A JSON result with as many characters or rows as fit into the limit. The flags in the JSON mark what is cut.
    private ChatToolAnswer Fitted(int most, Func<int, string> serialize, string summary, IReadOnlyList<string> sources)
    {
        var result = serialize(MostThatFit(most, maxResultCharacters, serialize));
        return result.Length <= maxResultCharacters ? ChatToolAnswer.Ok(result, summary, sources) : LimitTooSmall(maxResultCharacters);
    }

    private static bool? TrueOrAbsent(bool value) => value ? true : null;

    private string SourceNames() => Cut(string.Join(", ", scope.ProCursorSources.Select(source => this._names[source.SourceId])), 1_000);
}
