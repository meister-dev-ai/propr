// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;

/// <summary>
///     Parses structured synthesis responses returned by the cross-file synthesis model.
///     This parser is intentionally pure: it strips markdown fences, extracts the synthesized
///     narrative summary, and materializes any structured cross-cutting findings carried in the
///     JSON payload without invoking external services or protocol side effects.
/// </summary>
internal static class SynthesisResponseParser
{
    internal const int MaxFindingChallenges = 16;

    /// <summary>Reads bounded reconsideration requests without invalidating the synthesis summary.</summary>
    internal static IReadOnlyList<FindingVerificationChallenge> ParseChallenges(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(StripMarkdownCodeFences(text));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("finding_challenges", out var challenges) || challenges.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<FindingVerificationChallenge>();
            foreach (var item in challenges.EnumerateArray())
            {
                if (result.Count >= MaxFindingChallenges)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object || Text(item, "finding_id", 256) is not { } id
                                                           || Text(item, "reason", 1024) is not { } reason || Text(item, "counterevidence", 1024) is not
                                                               { } counterevidence
                                                           || !seen.Add(id))
                {
                    continue;
                }

                result.Add(new FindingVerificationChallenge(id, reason, counterevidence));
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }

        static string? Text(JsonElement item, string key, int max) => item.TryGetProperty(key, out var value)
                                                                      && value.ValueKind == JsonValueKind.String && value.GetString() is { } text
                                                                      && !string.IsNullOrWhiteSpace(text) && text.Length <= max
            ? text.Trim()
            : null;
    }

    public static bool TryParse(
        string? responseText,
        out string summary,
        out IReadOnlyList<CandidateReviewFinding> crossCuttingComments,
        out IReadOnlyList<string> summaryFindingIds, FindingTypeVocabulary? vocabulary = null)
    {
        summary = string.Empty;
        crossCuttingComments = [];
        summaryFindingIds = [];

        if (string.IsNullOrWhiteSpace(responseText))
        {
            return false;
        }

        var trimmed = StripMarkdownCodeFences(responseText);

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (!doc.RootElement.TryGetProperty("summary", out var summaryEl))
            {
                return false;
            }

            summary = summaryEl.ValueKind == JsonValueKind.String
                ? summaryEl.GetString() ?? string.Empty
                : summaryEl.GetRawText();
            summaryFindingIds = ParseSummaryFindingIds(doc.RootElement);
            crossCuttingComments = ParseCrossCuttingConcerns(trimmed, vocabulary);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Reads the identifiers of the findings the narrative describes. They let summary reconciliation decide
    ///     whether the published summary still describes a finding verification dropped, without comparing prose.
    ///     A missing or malformed field yields an empty list, which reconciliation treats as "not declared".
    /// </summary>
    private static IReadOnlyList<string> ParseSummaryFindingIds(JsonElement root)
    {
        if (!root.TryGetProperty("summary_finding_ids", out var idsElement) || idsElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var ids = new List<string>();
        foreach (var item in idsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = item.GetString();
            if (!string.IsNullOrWhiteSpace(id))
            {
                ids.Add(id.Trim());
            }
        }

        return ids;
    }

    public static bool LooksLikeJsonObject(string text)
    {
        return StripMarkdownCodeFences(text).StartsWith("{", StringComparison.Ordinal);
    }

    public static string StripMarkdownCodeFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline >= 0)
        {
            trimmed = trimmed[(firstNewline + 1)..];
        }
        else
        {
            var braceStart = trimmed.IndexOf('{');
            if (braceStart >= 0)
            {
                trimmed = trimmed[braceStart..];
            }
        }

        var closingFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (closingFence >= 0)
        {
            trimmed = trimmed[..closingFence];
        }

        return trimmed.Trim();
    }

    private static IReadOnlyList<CandidateReviewFinding> ParseCrossCuttingConcerns(string? responseText, FindingTypeVocabulary? vocabulary)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(StripMarkdownCodeFences(responseText));
            if (!doc.RootElement.TryGetProperty("cross_cutting_concerns", out var concernsEl) ||
                concernsEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<CandidateReviewFinding>();
            foreach (var item in concernsEl.EnumerateArray())
            {
                var finding = TryParseCrossCuttingConcern(item, result.Count + 1, vocabulary);
                if (finding is not null)
                {
                    result.Add(finding);
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static CandidateReviewFinding? TryParseCrossCuttingConcern(JsonElement item, int ordinal, FindingTypeVocabulary? vocabulary)
    {
        var message = item.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var severity = CommentSeverity.Warning;
        if (item.TryGetProperty("severity", out var sevEl))
        {
            var sevStr = sevEl.GetString() ?? string.Empty;
            severity = sevStr.ToLowerInvariant() switch
            {
                "error" => CommentSeverity.Error,
                "info" => CommentSeverity.Info,
                "suggestion" => CommentSeverity.Suggestion,
                _ => CommentSeverity.Warning,
            };
        }

        var category = item.TryGetProperty("category", out var categoryEl)
            ? categoryEl.GetString()
            : null;
        category = string.IsNullOrWhiteSpace(category)
            ? CandidateReviewFinding.CrossCuttingCategory
            : category;

        var summaryText = item.TryGetProperty("candidateSummaryText", out var summaryEl)
            ? summaryEl.GetString()
            : null;
        var evidence = ParseEvidenceReference(item);

        return new CandidateReviewFinding(
            $"finding-cc-unassigned-{ordinal:D3}",
            new CandidateFindingProvenance(
                CandidateFindingProvenance.SynthesizedCrossCuttingOrigin,
                "synthesis"),
            severity,
            message,
            category,
            evidence: evidence,
            candidateSummaryText: summaryText)
        {
            RiskAssessment = FindingRiskAssessmentParser.ParseFinding(item),
            FindingClassification = FindingTypeClassificationParser.ParseFinding(item, vocabulary), SuggestedFix = ReviewSuggestedFixValidator.Parse(item)
        };
    }

    private static EvidenceReference ParseEvidenceReference(JsonElement item)
    {
        var supportingFindingIds = item.TryGetProperty("supportingFindingIds", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array
            ? idsEl.EnumerateArray()
                .Where(element => element.ValueKind == JsonValueKind.String)
                .Select(element => element.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Cast<string>()
                .ToArray()
            : [];

        var supportingFiles = item.TryGetProperty("supportingFiles", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array
            ? filesEl.EnumerateArray()
                .Where(element => element.ValueKind == JsonValueKind.String)
                .Select(element => element.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Cast<string>()
                .ToArray()
            : [];

        var evidenceResolutionState = item.TryGetProperty("evidenceResolutionState", out var stateEl)
            ? stateEl.GetString()
            : null;
        var evidenceSource = item.TryGetProperty("evidenceSource", out var sourceEl)
            ? sourceEl.GetString()
            : null;

        return new EvidenceReference(
            supportingFindingIds,
            supportingFiles,
            string.IsNullOrWhiteSpace(evidenceResolutionState) ? EvidenceReference.MissingState : evidenceResolutionState,
            string.IsNullOrWhiteSpace(evidenceSource) ? "synthesis_payload" : evidenceSource);
    }
}
