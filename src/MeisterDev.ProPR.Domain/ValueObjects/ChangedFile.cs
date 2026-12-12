// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>
///     Represents a single changed file within a pull request.
/// </summary>
public sealed record ChangedFile
{
    /// <summary>
    ///     Creates a new <see cref="ChangedFile" />.
    /// </summary>
    public ChangedFile(
        string path,
        ChangeType changeType,
        string fullContent,
        string unifiedDiff,
        bool isBinary = false,
        string? originalPath = null,
        bool contentUnchanged = false)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new ArgumentException("Path required.", nameof(path));
        }

        this.Path = path;
        this.ChangeType = changeType;
        this.FullContent = fullContent ?? "";
        this.UnifiedDiff = unifiedDiff ?? "";
        this.IsBinary = isBinary;
        this.OriginalPath = originalPath;
        this.ContentUnchanged = contentUnchanged;
    }

    /// <summary>File path relative to the repository root.</summary>
    public string Path { get; init; }

    /// <summary>Type of change that was made to the file.</summary>
    public ChangeType ChangeType { get; init; }

    /// <summary>Full content of the file, if available.</summary>
    public string FullContent { get; init; }

    /// <summary>Unified diff for the file.</summary>
    public string UnifiedDiff { get; init; }

    /// <summary>
    ///     <see langword="true" /> when the file is detected as binary based on its extension.
    ///     Binary files are listed by name only; their content and diff are not sent to the AI.
    /// </summary>
    public bool IsBinary { get; init; }

    /// <summary>
    ///     The path of this file at the base (target-branch) commit, populated only when
    ///     <see cref="ChangeType" /> is <see cref="ChangeType.Rename" />.
    ///     <see langword="null" /> for all other change types.
    /// </summary>
    public string? OriginalPath { get; init; }

    /// <summary>
    ///     <see langword="true" /> when the source of the file confirmed that the file has the same content at
    ///     <see cref="Path" /> in the head revision as at <see cref="OriginalPath" /> in the base revision, for example
    ///     by equal blob ids. <see langword="false" /> when the content differs or the source could not confirm it,
    ///     also when a read of either side failed.
    /// </summary>
    public bool ContentUnchanged { get; init; }
}
