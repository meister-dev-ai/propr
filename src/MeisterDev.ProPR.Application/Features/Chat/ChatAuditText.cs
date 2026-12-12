// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>The summary and the detail of the audit entry that a replacement of the chat settings writes.</summary>
/// <remarks>
///     The audit history stores the summary in at most 256 characters and the detail in at most 2048 characters. A client
///     name has no length limit, and a client can select many models and scopes with long names, so both texts are
///     bounded here. The detail states the counts in full and lists the names as far as the limit allows; a shortened list
///     ends with a marker that states how many names it leaves out.
/// </remarks>
public static class ChatAuditText
{
    /// <summary>The length of the summary column of the tenant audit history.</summary>
    public const int MaxSummaryLength = 256;

    /// <summary>The length of the detail column of the tenant audit history.</summary>
    public const int MaxDetailLength = 2048;

    private const string Ellipsis = "…";
    private const string Separator = ", ";
    private const string SummaryStart = "Updated the chat settings of client '";
    private const string SummaryEnd = "'.";

    /// <summary>Returns the summary of the audit entry, with the client name shortened when the summary would be too long.</summary>
    /// <param name="clientName">The name of the client.</param>
    public static string SettingsSummary(string clientName) =>
        SummaryStart + Shorten(clientName, MaxSummaryLength - SummaryStart.Length - SummaryEnd.Length) + SummaryEnd;

    /// <summary>Returns the detail of the audit entry, at most <see cref="MaxDetailLength" /> characters long.</summary>
    /// <param name="clientId">The client.</param>
    /// <param name="models">The chat models as they appear in the detail, the default model marked.</param>
    /// <param name="scope">The chat scope.</param>
    /// <param name="scopes">The selected SCM scopes as they appear in the detail; empty unless the scope mode is selected.</param>
    public static string SettingsDetail(Guid clientId, IReadOnlyList<string> models, ChatScopeSelection scope, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(scopes);

        var modelHead = $"clientId={clientId:D}; chatModels={Count(models.Count)}";
        var scopeHead = scope.ScmScopeMode == ChatScmScopeMode.All ? "; scmScopes=all" : $"; scmScopes=selected, {Count(scopes.Count)}";
        var sourceText = scope.ProCursorSourceMode switch
        {
            ChatProCursorSourceMode.All => "; proCursorSources=all",
            ChatProCursorSourceMode.None => "; proCursorSources=none",
            _ => $"; proCursorSources=selected, {Count(scope.ProCursorSourceIds.Count)}",
        };
        IReadOnlyList<string> listedScopes = scope.ScmScopeMode == ChatScmScopeMode.All ? [] : scopes;

        // Each non-empty list takes ": " before its names.
        var fixedLength = modelHead.Length + scopeHead.Length + sourceText.Length
                          + (models.Count > 0 ? 2 : 0) + (listedScopes.Count > 0 ? 2 : 0);
        var available = Math.Max(0, MaxDetailLength - fixedLength);
        var modelText = string.Join(Separator, models);
        var scopeText = string.Join(Separator, listedScopes);
        if (modelText.Length + scopeText.Length > available)
        {
            // The two lists share the space. A list that needs less than its half leaves the rest to the other list.
            var half = available / 2;
            var modelBudget = modelText.Length <= half ? modelText.Length
                : scopeText.Length <= available - half ? available - scopeText.Length
                : half;
            modelText = JoinBounded(models, modelBudget);
            scopeText = JoinBounded(listedScopes, available - modelText.Length);
        }

        var detail = modelHead + (models.Count > 0 ? ": " + modelText : string.Empty)
                               + scopeHead + (listedScopes.Count > 0 ? ": " + scopeText : string.Empty)
                               + sourceText;
        return Shorten(detail, MaxDetailLength);
    }

    /// <summary>Returns the value, or its beginning with an ellipsis when it is longer than <paramref name="maxLength" />.</summary>
    /// <param name="value">The text.</param>
    /// <param name="maxLength">The most characters of the result.</param>
    public static string Shorten(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= maxLength)
        {
            return value;
        }

        return maxLength <= Ellipsis.Length ? Ellipsis[..Math.Max(0, maxLength)] : value[..(maxLength - Ellipsis.Length)].TrimEnd() + Ellipsis;
    }

    // Lists as many names as fit into the budget, together with a marker that states how many names the list leaves out.
    private static string JoinBounded(IReadOnlyList<string> names, int budget)
    {
        var full = string.Join(Separator, names);
        if (full.Length <= budget)
        {
            return full;
        }

        var prefix = new int[names.Count + 1];
        for (var index = 0; index < names.Count; index++)
        {
            prefix[index + 1] = prefix[index] + (index > 0 ? Separator.Length : 0) + names[index].Length;
        }

        for (var shown = names.Count - 1; shown >= 0; shown--)
        {
            var marker = $"{Ellipsis} (+{Count(names.Count - shown)} more)";
            var length = prefix[shown] + (shown > 0 ? Separator.Length : 0) + marker.Length;
            if (length <= budget)
            {
                return shown == 0 ? marker : string.Join(Separator, names.Take(shown)) + Separator + marker;
            }
        }

        return string.Empty;
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
