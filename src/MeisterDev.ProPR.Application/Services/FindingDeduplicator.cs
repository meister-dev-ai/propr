// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Deduplicates cross-file review findings using token-set Jaccard similarity.
///     When the same root-cause concern appears across multiple files, the individual
///     per-file comments are collapsed into a single PR-level comment (<c>FilePath = null</c>)
///     that lists all affected file paths.
/// </summary>
public static class FindingDeduplicator
{
    /// <summary>
    ///     Jaccard similarity threshold above which two comments are considered duplicates.
    ///     0.50 = 50% domain-token overlap required (stop words excluded).
    /// </summary>
    private const double JaccardThreshold = 0.50;

    /// <summary>
    ///     Jaccard similarity threshold above which two findings anchored to the SAME file are treated as
    ///     one finding reported twice (for example by a baseline pass and a verification pass). Set higher
    ///     than <see cref="JaccardThreshold" /> so that distinct findings on different lines of one file are
    ///     preserved and only near-identical restatements collapse.
    /// </summary>
    /// <remarks>
    ///     Public because the Code Insights overlap rule is stated relative to it: that rule deliberately sits
    ///     lower, and a reader comparing the two numbers needs both to be reachable from one place.
    /// </remarks>
    public const double SameFileDuplicateThreshold = 0.72;

    /// <summary>
    ///     Stop words excluded from Jaccard tokenisation so that common grammatical words
    ///     do not inflate similarity scores between semantically different messages.
    /// </summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "is", "are", "was", "be", "been", "being",
        "in", "of", "to", "for", "on", "at", "by", "or", "and", "but",
        "this", "that", "it", "its", "if", "as", "with", "from",
        "not", "may", "can", "should", "could", "would", "will",
        "you", "your",
    };

    /// <summary>
    ///     Deduplicates a list of review comments by collapsing cross-file findings with
    ///     the same root pattern into a single consolidated comment.
    ///     Comments with <c>FilePath = null</c> (PR-level) are never used as merge sources
    ///     and pass through unchanged. Same-file comments are never merged.
    ///     Comments with different severities are never merged.
    /// </summary>
    /// <param name="comments">Input comments from the review orchestrator.</param>
    /// <returns>Deduplicated list; order is deterministic but not necessarily preserved.</returns>
    public static IReadOnlyList<ReviewComment> Deduplicate(IReadOnlyList<ReviewComment> comments)
    {
        return Deduplicate(comments, null);
    }

    /// <summary>
    ///     Consolidates cross-file duplicates like <see cref="Deduplicate(IReadOnlyList{ReviewComment})" /> and adds one
    ///     merge record per consolidated group to <paramref name="merges" />, naming the consolidated comment and the
    ///     comments it replaced.
    /// </summary>
    /// <param name="comments">Input comments from the review orchestrator.</param>
    /// <param name="merges">Receives the merge records; <see langword="null" /> records nothing.</param>
    public static IReadOnlyList<ReviewComment> Deduplicate(IReadOnlyList<ReviewComment> comments, ICollection<FindingMergeRecord>? merges)
    {
        if (comments.Count <= 1)
        {
            return comments;
        }

        // Only comments with a non-null FilePath can participate in cross-file deduplication.
        var fileLevelComments = comments.Where(c => c.FilePath is not null).ToList();
        var prLevelComments = comments.Where(c => c.FilePath is null).ToList();

        var merged = new List<ReviewComment>();
        var consumed = new HashSet<int>();

        for (var i = 0; i < fileLevelComments.Count; i++)
        {
            if (consumed.Contains(i))
            {
                continue;
            }

            var anchor = fileLevelComments[i];
            var group = CollectCrossFileDuplicateGroup(fileLevelComments, i, anchor, consumed);

            if (group.Count > 1)
            {
                var consolidated = BuildConsolidatedComment(anchor, group);
                merged.Add(consolidated);
                merges?.Add(new FindingMergeRecord([consolidated], group, FindingDeduplicationResult.TokenSimilarityReason));
            }
            else
            {
                merged.Add(anchor);
            }

            consumed.Add(i);
        }

        // Re-append PR-level pass-through comments at the end.
        merged.AddRange(prLevelComments);

        return merged.AsReadOnly();
    }

    // Scans the remaining not-yet-consumed comments for near-duplicates of the anchor (same
    // severity, different file, message similarity over the cross-file threshold), marking each
    // match consumed so it is not considered as its own group anchor later.
    private static List<ReviewComment> CollectCrossFileDuplicateGroup(
        IReadOnlyList<ReviewComment> fileLevelComments,
        int anchorIndex,
        ReviewComment anchor,
        HashSet<int> consumed)
    {
        var group = new List<ReviewComment> { anchor };

        for (var j = anchorIndex + 1; j < fileLevelComments.Count; j++)
        {
            if (consumed.Contains(j))
            {
                continue;
            }

            var candidate = fileLevelComments[j];

            // Never merge same-file comments or different-severity comments.
            if (candidate.FilePath == anchor.FilePath || candidate.Severity != anchor.Severity)
            {
                continue;
            }

            if (JaccardSimilarity(anchor.Message, candidate.Message) >= JaccardThreshold)
            {
                group.Add(candidate);
                consumed.Add(j);
            }
        }

        return group;
    }

    // Builds a consolidated PR-level comment listing all affected files.
    private static ReviewComment BuildConsolidatedComment(ReviewComment anchor, List<ReviewComment> group)
    {
        var affectedFiles = group
            .Select(c => c.FilePath!)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fileList = string.Join(", ", affectedFiles);
        var consolidatedMessage = $"[Cross-file] {anchor.Message} — Affected files: {fileList}";

        // Grouping keys on path, severity and message similarity, so members can sit differently against the
        // diff. One comment carries one scope for all of them, and the publication policy acts on it, so the
        // merged comment may only claim a scope the whole group agrees on. A mixed group claims none: that
        // publishes it, and a finding is never held back on anything short of agreement that it lies outside
        // the change. Rebuilding from severity and text alone instead dropped the classification entirely, so a
        // concern found in pre-existing code across several files came out unjudged even when they all agreed.
        var agreedScopeRelation = group.All(comment => comment.ScopeRelation == anchor.ScopeRelation)
            ? anchor.ScopeRelation
            : null;

        return anchor.AsPullRequestLevel(consolidatedMessage) with
        {
            ScopeRelation = agreedScopeRelation,
            RiskAssessment = ConsolidateRiskAssessment(anchor.RiskAssessment, group),
            FindingClassification = FindingTypeClassification.Merge(group.Select(comment => comment.FindingClassification)),
        };
    }

    private static FindingRiskAssessment? ConsolidateRiskAssessment(FindingRiskAssessment? anchor, List<ReviewComment> group)
    {
        if (group.All(comment => comment.RiskAssessment == anchor))
        {
            return anchor;
        }

        var commonRisk = WithoutConfidence(anchor);
        return group.All(comment => WithoutConfidence(comment.RiskAssessment) == commonRisk)
            ? ReviewFindingConfidence.Consolidate(commonRisk, group.Select(comment => comment.RiskAssessment))
            : null;
    }

    private static FindingRiskAssessment? WithoutConfidence(FindingRiskAssessment? risk) =>
        risk is null
            ? null
            : new FindingRiskAssessment(risk.Impact, risk.Likelihood, risk.ImpactReason, risk.LikelihoodReason, risk.Source, risk.RubricVersion);

    /// <summary>
    ///     Collapses near-identical findings anchored to the SAME file into a single comment, keeping the
    ///     first occurrence. Two comments collapse when they share a file path and severity and their
    ///     messages exceed <see cref="SameFileDuplicateThreshold" /> token-set Jaccard similarity — the
    ///     situation that arises when more than one review pass independently reports the same issue on the
    ///     same file. Distinct findings on different lines survive because their messages do not clear the
    ///     high similarity bar. This complements <see cref="Deduplicate" />, which merges across files and
    ///     deliberately never touches same-file findings. Input order is preserved.
    /// </summary>
    /// <param name="comments">Input comments from the review orchestrator.</param>
    /// <returns>The input list with same-file near-duplicates removed.</returns>
    public static IReadOnlyList<ReviewComment> CollapseSameFileDuplicates(IReadOnlyList<ReviewComment> comments)
    {
        return CollapseSameFileDuplicates(comments, null);
    }

    /// <summary>
    ///     Collapses same-file near-duplicates like <see cref="CollapseSameFileDuplicates(IReadOnlyList{ReviewComment})" />
    ///     and adds one merge record per surviving comment that absorbed duplicates to <paramref name="merges" />.
    /// </summary>
    /// <param name="comments">Input comments from the review orchestrator.</param>
    /// <param name="merges">Receives the merge records; <see langword="null" /> records nothing.</param>
    public static IReadOnlyList<ReviewComment> CollapseSameFileDuplicates(
        IReadOnlyList<ReviewComment> comments,
        ICollection<FindingMergeRecord>? merges)
    {
        if (comments.Count <= 1)
        {
            return comments;
        }

        var kept = new List<ReviewComment>(comments.Count);
        var absorbed = new Dictionary<ReviewComment, List<ReviewComment>>(ReferenceEqualityComparer.Instance);
        foreach (var comment in comments)
        {
            var survivor = comment.FilePath is null
                ? null
                : kept.FirstOrDefault(existing =>
                    existing.FilePath is not null
                    && string.Equals(existing.FilePath, comment.FilePath, StringComparison.OrdinalIgnoreCase)
                    && existing.Severity == comment.Severity
                    && JaccardSimilarity(existing.Message, comment.Message) >= SameFileDuplicateThreshold);
            if (survivor is null)
            {
                kept.Add(comment);
                continue;
            }

            if (!absorbed.TryGetValue(survivor, out var removed))
            {
                removed = [];
                absorbed[survivor] = removed;
            }

            removed.Add(comment);
        }

        var result = new List<ReviewComment>(kept.Count);
        foreach (var survivor in kept)
        {
            if (!absorbed.TryGetValue(survivor, out var removed))
            {
                result.Add(survivor);
                continue;
            }

            var classification = FindingTypeClassification.Merge(
                new[] { survivor.FindingClassification }.Concat(removed.Select(comment => comment.FindingClassification)));
            var retained = classification is null ? survivor : survivor with { FindingClassification = classification };
            result.Add(retained);
            merges?.Add(new FindingMergeRecord([retained], removed, FindingDeduplicationResult.TokenSimilarityReason));
        }

        return result.AsReadOnly();
    }

    /// <summary>
    ///     Computes the token-set Jaccard similarity between two strings.
    ///     Tokens are lower-cased words with punctuation stripped.
    /// </summary>
    /// <param name="a">First string.</param>
    /// <param name="b">Second string.</param>
    /// <returns>Jaccard similarity in [0, 1].</returns>
    /// <remarks>
    ///     Public so that features measuring the review rather than performing it reuse this notion of "the same
    ///     finding" instead of inventing a second one.
    /// </remarks>
    public static double JaccardSimilarity(string a, string b)
    {
        var setA = Tokenize(a);
        var setB = Tokenize(b);

        if (setA.Count == 0 && setB.Count == 0)
        {
            // Both messages have no domain tokens — not meaningfully similar.
            return 0.0;
        }

        if (setA.Count == 0 || setB.Count == 0)
        {
            return 0.0;
        }

        var intersection = setA.Intersect(setB).Count();
        var union = setA.Union(setB).Count();

        return (double)intersection / union;
    }

    /// <summary>
    ///     Splits a message into a deduplicated set of normalised tokens (lower-case, letters and digits only).
    /// </summary>
    /// <param name="text">Input text.</param>
    /// <returns>Set of tokens.</returns>
    internal static HashSet<string> Tokenize(string text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);

        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWordChar = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '\'');

            if (!isWordChar)
            {
                if (i > start)
                {
                    var token = text[start..i].ToLowerInvariant();
                    if (token.Length >= 3 && !StopWords.Contains(token))
                    {
                        tokens.Add(token);
                    }
                }

                start = i + 1;
            }
        }

        return tokens;
    }
}
