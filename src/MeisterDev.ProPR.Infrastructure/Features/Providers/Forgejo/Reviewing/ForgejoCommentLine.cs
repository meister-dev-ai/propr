// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Text.RegularExpressions;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing;

/// <summary>
///     Reads the line of a Forgejo review comment in the revision on which the author wrote it. Forgejo stores the line in
///     the numbering of the commit that added it and returns this number as <c>position</c>. When a later commit of the pull
///     request added or removed lines above, <c>position</c> is another line of the file. The excerpt in <c>diff_hunk</c>
///     ends at the line of the comment and has the line numbers of the revision.
/// </summary>
internal static partial class ForgejoCommentLine
{
    /// <summary>Returns the line on the new side of the diff. A comment on the old side keeps its position of zero.</summary>
    /// <param name="position">The line in the numbering of the commit that added it, or zero for a comment on the old side.</param>
    /// <param name="diffHunk">The excerpt of the diff, or null when Forgejo stored the comment without one.</param>
    /// <param name="extraLines">The number of lines that the comment covers after its first line. The excerpt ends at the last one.</param>
    public static int? OnNewSide(int? position, string? diffHunk, int? extraLines = null)
    {
        if (position is not > 0)
        {
            return position;
        }

        // The note about a missing newline belongs to the line above it and is no line of the file.
        var lines = (diffHunk ?? string.Empty).TrimEnd('\n').Split('\n').Where(line => !line.StartsWith('\\')).ToArray();
        var header = Array.FindLastIndex(lines, line => HunkHeader().IsMatch(line));
        if (header < 0 || lines[^1].StartsWith('-'))
        {
            return position;
        }

        // A removed line has no number on the new side.
        var shown = lines.Skip(header + 1).Count(line => !line.StartsWith('-'));
        var start = int.Parse(HunkHeader().Match(lines[header]).Groups["start"].Value, CultureInfo.InvariantCulture);
        var line = start + shown - 1 - Math.Max(0, extraLines ?? 0);
        return shown > 0 && line > 0 ? line : position;
    }

    [GeneratedRegex(@"^@@ -\d{1,9}(,\d{1,9})? \+(?<start>\d{1,9})(,\d{1,9})? @@", RegexOptions.ExplicitCapture)]
    private static partial Regex HunkHeader();
}
