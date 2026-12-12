// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using System.Text;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>
///     Builds the diff version of a changed file from the file list of a provider, without further reads. Two file lists
///     give a file the same diff version when the pull request changes the file in the same way, also after a rebase or a
///     force push.
/// </summary>
internal static class PullRequestViewDiffVersions
{
    /// <summary>
    ///     The diff version from the Git objects of both sides of a change, as Azure DevOps lists them: the object at the
    ///     base and the object at the head, with <c>-</c> for the missing side of an added or deleted file.
    /// </summary>
    /// <param name="changeType">The kind of change.</param>
    /// <param name="originalObjectId">The Git object of the file at the base.</param>
    /// <param name="objectId">The Git object of the file at the head.</param>
    /// <returns>The diff version, or null when a side that the change has names no valid Git object.</returns>
    internal static string? FromObjects(ChangeType changeType, string? originalObjectId, string? objectId)
    {
        var before = changeType == ChangeType.Add ? "-" : GitObject(originalObjectId);
        var after = changeType == ChangeType.Delete ? "-" : GitObject(objectId);
        return before is null || after is null ? null : $"{before}:{after}";
    }

    /// <summary>
    ///     The diff version from the patch text of a file, as GitHub and GitLab list it, with the Git object of the file
    ///     at the head in front when the provider lists it.
    /// </summary>
    /// <param name="objectId">The Git object of the file at the head, or null.</param>
    /// <param name="patch">The patch text of the file.</param>
    /// <returns>
    ///     The diff version, or null when the provider listed no patch or a patch without a hunk, for example for a binary
    ///     file or a diff that the provider collapsed or found too large.
    /// </returns>
    internal static string? FromPatch(string? objectId, string? patch)
    {
        if (patch is null || !(patch.StartsWith("@@ ", StringComparison.Ordinal) || patch.Contains("\n@@ ", StringComparison.Ordinal)))
        {
            return null;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(patch)));
        return GitObject(objectId) is { } version ? $"{version}:{hash}" : hash;
    }

    // A Git object is named by 40 or 64 hexadecimal characters. A name of zeros stands for a missing object.
    private static string? GitObject(string? id) =>
        id is { Length: 40 or 64 } && id.All(Uri.IsHexDigit) && id.Any(character => character != '0') ? id.ToLowerInvariant() : null;
}
