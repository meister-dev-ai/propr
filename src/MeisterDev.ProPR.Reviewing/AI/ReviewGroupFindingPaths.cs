// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.AI;

internal sealed class ReviewGroupFindingPaths
{
    private readonly HashSet<string> _members = new(StringComparer.Ordinal);
    private readonly HashSet<string> _outside = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _normalized = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _basenames = new(StringComparer.Ordinal);

    public ReviewGroupFindingPaths(IEnumerable<ChangedFile> files, IReadOnlyList<ChangedFileSummary> manifest)
    {
        foreach (var file in files)
        {
            this._members.Add(file.Path);
            if (Normalize(file.Path.Trim()) is not { } normalized)
            {
                continue;
            }

            AddAlias(this._normalized, normalized, file.Path);
            AddAlias(this._basenames, GetBasename(normalized), file.Path);
        }

        foreach (var file in manifest)
        {
            if (this._members.Contains(file.Path))
            {
                continue;
            }

            this._outside.Add(file.Path);
            if (Normalize(file.Path.Trim()) is { } normalized)
            {
                BlockAlias(this._normalized, normalized);
                BlockAlias(this._basenames, GetBasename(normalized));
            }
        }
    }

    public string? Resolve(string? path)
    {
        if (path is null)
        {
            return null;
        }

        if (this._members.Contains(path))
        {
            return path;
        }

        if (this._outside.Contains(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (Normalize(trimmed) is not { } normalized)
        {
            return null;
        }

        if (this._normalized.TryGetValue(normalized, out var member))
        {
            return member;
        }

        return trimmed.IndexOfAny(['/', '\\']) < 0 ? this._basenames.GetValueOrDefault(normalized) : null;
    }

    public ReviewResult Validate(ReviewResult result)
    {
        var comments = new List<ReviewComment>(result.Comments.Count);
        foreach (var comment in result.Comments)
        {
            if (this.Resolve(comment.FilePath) is not { } path)
            {
                return result with { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
            }

            comments.Add(comment.WithAnchorAndSeverity(path, comment.LineNumber, comment.Severity));
        }

        var withheld = new List<WithheldReviewFinding>(result.WithheldFindings.Count);
        foreach (var finding in result.WithheldFindings)
        {
            if (this.Resolve(finding.Comment.FilePath) is not { } path)
            {
                return result with { GenerationDisposition = ModelGenerationDisposition.InvalidOutput };
            }

            withheld.Add(
                finding with
                {
                    Comment = finding.Comment.WithAnchorAndSeverity(path, finding.Comment.LineNumber, finding.Comment.Severity),
                });
        }

        return result with { Comments = comments, WithheldFindings = withheld };
    }

    private static void AddAlias(Dictionary<string, string?> aliases, string alias, string path)
    {
        if (!aliases.TryAdd(alias, path) && aliases[alias] != path)
        {
            aliases[alias] = null;
        }
    }

    private static string GetBasename(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static void BlockAlias(Dictionary<string, string?> aliases, string alias)
    {
        if (aliases.ContainsKey(alias))
        {
            aliases[alias] = null;
        }
    }

    private static string? Normalize(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains("..", StringComparer.Ordinal))
        {
            return null;
        }

        var normalized = string.Join('/', segments.Where(segment => segment != "."));
        return normalized.Length > 0 ? normalized : null;
    }
}
