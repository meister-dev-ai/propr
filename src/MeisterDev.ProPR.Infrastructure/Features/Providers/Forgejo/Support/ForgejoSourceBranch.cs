// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Support;

/// <summary>Reads the name of the source branch from the head of a Forgejo pull request.</summary>
internal static class ForgejoSourceBranch
{
    private const string PullRequestReferencePrefix = "refs/pull/";

    /// <summary>
    ///     Returns the name of the source branch. When the source branch no longer exists, for example after a merge
    ///     that deleted it, Forgejo answers <c>refs/pull/{number}/head</c> in <c>ref</c> and keeps the name of the
    ///     branch in <c>label</c>, so the label replaces such a reference.
    /// </summary>
    internal static string? NameOf(string? reference, string? label) =>
        reference is not null
        && reference.StartsWith(PullRequestReferencePrefix, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(label)
            ? label
            : reference;
}
