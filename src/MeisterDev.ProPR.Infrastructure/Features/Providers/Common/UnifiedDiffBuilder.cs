// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using DiffPlex.Renderer;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

internal static class UnifiedDiffBuilder
{
    public static string Build(string oldContent, string newContent, string filePath) =>
        Build(oldContent, newContent, filePath, filePath);

    /// <summary>Builds the diff of a file whose path differs between the two sides, such as a renamed file.</summary>
    public static string Build(string oldContent, string newContent, string oldPath, string newPath)
    {
        var renderer = new UnidiffRenderer();

        return renderer.Generate(
            TrimSingleTrailingNewline(oldContent ?? string.Empty),
            TrimSingleTrailingNewline(newContent ?? string.Empty),
            $"a/{NameOf(oldPath)}",
            $"b/{NameOf(newPath)}",
            false);
    }

    /// <summary>
    ///     Puts the file headers in front of a patch that holds only hunks, as the listings of GitHub and GitLab return it,
    ///     in the format of <see cref="Build(string, string, string, string)" />.
    /// </summary>
    public static string WithHeaders(string patch, string oldPath, string newPath) =>
        $"--- a/{NameOf(oldPath)}\n+++ b/{NameOf(newPath)}\n{patch}";

    private static string NameOf(string path) => string.IsNullOrEmpty(path) ? "file" : path;

    // Real file content normally ends in a line terminator. DiffPlex's line splitter treats that
    // trailing terminator as an extra empty final line, which would surface as a phantom blank
    // +/- line and inflate the hunk line count by one. Dropping one trailing CRLF or LF makes the
    // output match what git emits for the same content.
    private static string TrimSingleTrailingNewline(string content)
    {
        if (content.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return content[..^2];
        }

        if (content.EndsWith("\n", StringComparison.Ordinal))
        {
            return content[..^1];
        }

        return content;
    }
}
