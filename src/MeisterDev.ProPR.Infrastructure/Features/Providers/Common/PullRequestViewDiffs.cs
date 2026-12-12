// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Builds the diffs of the PR view, from the patch that the listing of a provider holds or from the content of both
///     sides of a file.
/// </summary>
/// <remarks>
///     Every diff carries file headers with the old path on the old side, so the diff of a renamed file names both paths.
///     The line counts come from the diff, so they agree with what the page shows.
/// </remarks>
internal static class PullRequestViewDiffs
{
    private const string BinaryMessage = "Binary files do not have a renderable diff.";

    // Git marks a last line without a line terminator with this line after it. The marker is no changed line.
    private const string NoFinalNewlineMarker = "\\ No newline at end of file";

    // Appended to the last line of a side without a final line terminator before the diff is built. The diff builder
    // removes one final line terminator from each side, so without the sentinel a change of the final line terminator
    // alone leaves both sides equal. Text content does not hold a NUL character followed by U+FFFF.
    private const string NoFinalNewlineSentinel = "\u0000\uFFFF";

    /// <summary>Returns the diff of a file from the patch of its listing entry, as GitHub and GitLab return it.</summary>
    /// <param name="file">The file.</param>
    /// <param name="patch">The hunks of the file without file headers, or null or empty when the listing holds none.</param>
    /// <param name="missingPatch">Why the listing holds no patch for the file, as the operator reads it.</param>
    /// <remarks>
    ///     A listing without a patch leaves the content of a changed file unknown, so the diff is unavailable. A renamed file
    ///     whose listing counts no changed line kept its content, and an added or deleted file without changed lines is
    ///     empty, such as an added <c>__init__.py</c> or <c>.gitkeep</c>. Their diff has the file headers and no hunk.
    /// </remarks>
    internal static PullRequestViewFileDiff FromPatch(PullRequestViewChangedFile file, string? patch, string missingPatch)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (patch?.StartsWith("Binary files ", StringComparison.Ordinal) == true ||
            (string.IsNullOrEmpty(patch) && BinaryFileDetector.IsBinary(file.Path)))
        {
            return Binary(file);
        }

        var oldPath = file.OriginalPath ?? file.Path;
        if (!string.IsNullOrEmpty(patch))
        {
            return Available(file, UnifiedDiffBuilder.WithHeaders(patch, oldPath, file.Path));
        }

        return file is { ChangeType: ChangeType.Rename or ChangeType.Add or ChangeType.Delete, Additions: null or 0, Deletions: null or 0 }
            ? Available(file, UnifiedDiffBuilder.WithHeaders(string.Empty, oldPath, file.Path))
            : Unavailable(file, missingPatch);
    }

    /// <summary>
    ///     Returns the diff of a file from its content at the base, under its old path for a renamed file, and its content
    ///     at the head. An added file has <see cref="PullRequestViewFileContent.None" /> at the base and a deleted file at
    ///     the head.
    /// </summary>
    /// <remarks>
    ///     Binary content on either side makes the file binary, and content that ProPR cannot show makes the diff
    ///     unavailable with its reason. The diff builder returns an empty text for equal content, such as the content of a
    ///     renamed file that did not change; that file gets a diff with file headers and without hunks. A last line without
    ///     a line terminator is followed by Git's marker line, so a change of the final line terminator alone shows as a
    ///     changed last line.
    /// </remarks>
    internal static PullRequestViewFileDiff FromContent(
        PullRequestViewChangedFile file,
        PullRequestViewFileContent baseContent,
        PullRequestViewFileContent headContent)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(baseContent);
        ArgumentNullException.ThrowIfNull(headContent);
        if (baseContent.IsBinary || headContent.IsBinary)
        {
            return Binary(file);
        }

        if ((baseContent.UnavailableReason ?? headContent.UnavailableReason) is { } reason)
        {
            return Unavailable(file, reason);
        }

        var oldPath = file.OriginalPath ?? file.Path;
        var diff = UnifiedDiffBuilder.Build(MarkNoFinalNewline(baseContent.Text!), MarkNoFinalNewline(headContent.Text!), oldPath, file.Path);
        return Available(
            file,
            diff.Length == 0
                ? UnifiedDiffBuilder.WithHeaders(string.Empty, oldPath, file.Path)
                : diff.Replace(NoFinalNewlineSentinel, "\n" + NoFinalNewlineMarker, StringComparison.Ordinal));
    }

    /// <summary>Returns the answer for a binary file, which has no diff.</summary>
    internal static PullRequestViewFileDiff Binary(PullRequestViewChangedFile file) =>
        new(file.Path, file.OriginalPath, file.ChangeType, FileDiffAvailability.Binary, null, BinaryMessage, null, null);

    /// <summary>Returns the answer for a file whose diff the provider does not return, with the reason.</summary>
    internal static PullRequestViewFileDiff Unavailable(PullRequestViewChangedFile file, string message) =>
        new(file.Path, file.OriginalPath, file.ChangeType, FileDiffAvailability.ProviderUnavailable, null, message, null, null);

    /// <summary>
    ///     Counts the added and the removed lines of a diff of one file: the lines after the first hunk header that start
    ///     with a plus or a minus sign. The file headers come before the first hunk header and do not count.
    /// </summary>
    internal static (int Additions, int Deletions) CountChangedLines(string diff)
    {
        var lines = diff.Split('\n').SkipWhile(line => !line.StartsWith("@@", StringComparison.Ordinal)).ToList();
        return (lines.Count(line => line.StartsWith('+')), lines.Count(line => line.StartsWith('-')));
    }

    private static string MarkNoFinalNewline(string content) =>
        content.Length == 0 || content.EndsWith('\n') ? content : content + NoFinalNewlineSentinel;

    private static PullRequestViewFileDiff Available(PullRequestViewChangedFile file, string diff)
    {
        var (additions, deletions) = CountChangedLines(diff);
        return new PullRequestViewFileDiff(file.Path, file.OriginalPath, file.ChangeType, FileDiffAvailability.Available, diff, null, additions, deletions);
    }
}
