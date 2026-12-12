// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.RegularExpressions;
using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>Evaluates the status checks that the protection of a Forgejo branch requires, as Forgejo does before a merge.</summary>
/// <remarks>
///     <para>
///         The protection names the required checks as glob patterns in <c>status_check_contexts</c>, such as
///         <c>ci/*</c>. Forgejo takes the latest status of each context of the head commit. A pattern that matches no
///         context blocks the merge until a matching status reports, and a pattern blocks it while one of its contexts has
///         a state other than <c>success</c>. A protection that requires status checks without a pattern requires every
///         context of the head commit to succeed, and at least one status to exist. Contexts that no pattern matches do not
///         block the merge.
///     </para>
///     <para>
///         Forgejo 17 confirmed this behaviour through the merge endpoint: a pattern that matched a successful and a failed
///         context refused the merge in either order of the statuses, a context that failed and then succeeded allowed it,
///         and a failed context outside the patterns did not block it.
///     </para>
/// </remarks>
internal static partial class ForgejoRequiredStatusChecks
{
    // The status states of Forgejo from the worst to the best, in the order in which Forgejo combines them.
    private static readonly string[] StatesFromWorst = ["error", "failure", "warning", "pending", "success"];

    /// <summary>The blockers of the required status checks.</summary>
    /// <param name="patterns">The patterns of the protection; none or an empty list requires every context.</param>
    /// <param name="latest">The latest state of each context of the head commit.</param>
    public static IReadOnlyList<PullRequestReadinessBlocker> Blockers(IReadOnlyList<string>? patterns, IReadOnlyDictionary<string, string> latest)
    {
        var required = (patterns ?? []).Select(pattern => pattern.Trim()).Where(pattern => pattern.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (required.Count == 0)
        {
            return latest.Count == 0
                ? [new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, "No status check has reported yet", "expected")]
                : latest.Where(status => status.Value != "success")
                    .OrderBy(status => status.Key, StringComparer.Ordinal)
                    .Select(status => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, status.Key, status.Value))
                    .ToList();
        }

        var blockers = new List<PullRequestReadinessBlocker>();
        foreach (var pattern in required)
        {
            if (Compile(pattern) is not { } glob)
            {
                // Forgejo ignores a pattern that it cannot compile, so the pattern requires nothing.
                continue;
            }

            var matched = latest.Where(status => glob.IsMatch(status.Key)).OrderBy(status => status.Key, StringComparer.Ordinal).ToList();
            if (matched.Count == 0)
            {
                blockers.Add(new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, pattern, "expected"));
                continue;
            }

            blockers.AddRange(
                matched.Where(status => status.Value != "success")
                    .Select(status => new PullRequestReadinessBlocker(PullRequestBlockerKinds.Checks, status.Key, status.Value)));
        }

        return blockers.DistinctBy(blocker => blocker.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The combined state of the contexts, the worst of their latest states, or null without a status.</summary>
    /// <param name="latest">The latest state of each context of the head commit.</param>
    public static string? CombinedState(IReadOnlyDictionary<string, string> latest) =>
        latest.Count == 0
            ? null
            : latest.Values.MinBy(state => Array.IndexOf(StatesFromWorst, state) is var rank and >= 0 ? rank : 0);

    /// <summary>Whether the glob pattern of a protection matches the context.</summary>
    /// <param name="pattern">A pattern such as <c>ci/*</c>, <c>build-?</c>, <c>[ab]-test</c> or <c>{lint,test}</c>.</param>
    /// <param name="context">The context of a status.</param>
    public static bool Matches(string pattern, string context) => Compile(pattern)?.IsMatch(context) == true;

    // Translates the glob syntax of Forgejo into a regular expression: * and ** match any text, ? one character, [..] and
    // [!..] a character class and its negation, {a,b} one of the alternatives, and \ escapes the next character.
    private static Regex? Compile(string pattern)
    {
        try
        {
            return new Regex($"^{Translate(pattern)}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Translate(string pattern) =>
        GlobToken().Replace(
            pattern,
            token => token.Value switch
            {
                ['\\', var escaped] => Regex.Escape(escaped.ToString()),
                ['*', ..] => ".*",
                "?" => ".",
                ['[', '!', .. var negated, ']'] => $"[^{EscapeClass(negated)}]",
                ['[', .. var members, ']'] => $"[{EscapeClass(members)}]",
                ['{', .. var alternatives, '}'] => $"(?:{string.Join('|', alternatives.Split(',').Select(Translate))})",
                var literal => Regex.Escape(literal),
            });

    private static string EscapeClass(string members) => ClassSpecialCharacter().Replace(members, @"\$0");

    [GeneratedRegex(@"\\.|\*+|\?|\[!?[^\]]+\]|\{[^{}]*\}|[^\\*?\[{]+|.", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex GlobToken();

    [GeneratedRegex(@"[\\\[\]^]", RegexOptions.CultureInvariant)]
    private static partial Regex ClassSpecialCharacter();
}
