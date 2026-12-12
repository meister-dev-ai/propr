// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.RegularExpressions;

namespace MeisterDev.ProPR.Application.Support;

/// <summary>A line of a hunk of a unified diff.</summary>
/// <param name="OldLine">The line on the old side, from 1, or null for an added line.</param>
/// <param name="NewLine">The line on the new side, from 1, or null for a removed line.</param>
/// <param name="Text">The text without the marker of the diff format.</param>
public sealed record UnifiedDiffLine(int? OldLine, int? NewLine, string Text);

/// <summary>A hunk of a unified diff, as its header gives it.</summary>
/// <param name="OldStart">The first line of the hunk on the old side; 0 when the hunk holds no line of the old side.</param>
/// <param name="OldCount">The number of removed and context lines of the hunk.</param>
/// <param name="NewStart">The first line of the hunk on the new side; 0 when the hunk holds no line of the new side.</param>
/// <param name="NewCount">The number of added and context lines of the hunk.</param>
public sealed record UnifiedDiffHunk(int OldStart, int OldCount, int NewStart, int NewCount)
{
    /// <summary>Whether the hunk holds the lines from <paramref name="first" /> to <paramref name="last" /> on one side.</summary>
    /// <param name="oldSide">True for the old side, false for the new side.</param>
    /// <param name="first">The first line.</param>
    /// <param name="last">The last line.</param>
    public bool Covers(bool oldSide, int first, int last)
    {
        var (start, count) = oldSide ? (this.OldStart, this.OldCount) : (this.NewStart, this.NewCount);
        return start > 0 && count > 0 && first >= start && first <= last && last <= (long)start + count - 1;
    }
}

/// <summary>Reads the hunk headers of a unified diff.</summary>
/// <remarks>
///     A header has the form <c>@@ -12,7 +12,9 @@</c>, where a count of 1 can be left out. The hunks cover the removed and
///     context lines on the old side and the added and context lines on the new side, so a line of the diff lies in a
///     hunk on the side on which the diff shows it.
/// </remarks>
public static partial class UnifiedDiffHunks
{
    /// <summary>The hunks of the diff in the order of the diff; none for a diff without hunks or a missing diff.</summary>
    /// <param name="unifiedDiff">The diff in unified format.</param>
    public static IEnumerable<UnifiedDiffHunk> Read(string? unifiedDiff) =>
        string.IsNullOrEmpty(unifiedDiff) ? [] : HunkHeader().Matches(unifiedDiff).Select(ToHunk);

    /// <summary>Whether one hunk of the diff holds the lines from <paramref name="first" /> to <paramref name="last" /> on one side.</summary>
    /// <param name="unifiedDiff">The diff in unified format.</param>
    /// <param name="oldSide">True for the old side, false for the new side.</param>
    /// <param name="first">The first line.</param>
    /// <param name="last">The last line.</param>
    public static bool Covers(string? unifiedDiff, bool oldSide, int first, int last) =>
        Read(unifiedDiff).Any(hunk => hunk.Covers(oldSide, first, last));

    /// <summary>The lines of the hunks in the order of the diff, without the markers of the diff format.</summary>
    /// <param name="unifiedDiff">The diff in unified format.</param>
    public static IEnumerable<UnifiedDiffLine> Lines(string? unifiedDiff)
    {
        var (oldLine, oldEnd, newLine, newEnd) = (0, 0, 0, 0);
        foreach (var line in (unifiedDiff ?? string.Empty).Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line))
        {
            // The ends come from the header, so the file headers before a hunk and the empty text after the last line of
            // the diff are no lines of a hunk.
            var inOld = oldLine < oldEnd;
            var inNew = newLine < newEnd;
            if (!inOld && !inNew)
            {
                if (HunkHeader().Match(line) is { Success: true } header)
                {
                    var hunk = ToHunk(header);
                    (oldLine, oldEnd) = (hunk.OldStart, hunk.OldStart + hunk.OldCount);
                    (newLine, newEnd) = (hunk.NewStart, hunk.NewStart + hunk.NewCount);
                }

                continue;
            }

            switch (line.FirstOrDefault(' '))
            {
                case '-':
                    yield return new UnifiedDiffLine(oldLine++, null, line[1..]);
                    break;
                case '+':
                    yield return new UnifiedDiffLine(null, newLine++, line[1..]);
                    break;
                case ' ':
                    yield return new UnifiedDiffLine(oldLine++, newLine++, line.Length == 0 ? line : line[1..]);
                    break;
            }
        }
    }

    // A number that does not fit an integer counts as 0, so the side of the hunk covers no line.
    private static UnifiedDiffHunk ToHunk(Match match) =>
        new(Number(match.Groups[1]), Count(match.Groups[2]), Number(match.Groups[3]), Count(match.Groups[4]));

    private static int Count(Group group) => group.Success ? Number(group) : 1;

    private static int Number(Group group) =>
        int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HunkHeader();
}
