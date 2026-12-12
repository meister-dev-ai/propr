// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestView;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Common;

/// <summary>The rules that every reader applies to the commits of a pull request and to the changes of one commit.</summary>
internal static class PullRequestViewCommitReads
{
    /// <summary>
    ///     The message of a commit without a parent. The PR view compares a commit with its first parent, and the first
    ///     commit of a history has none.
    /// </summary>
    internal const string NoParent = "This commit has no parent commit, so ProPR has no earlier state to compare its changes with.";

    /// <summary>
    ///     Returns the revision of the changes of a commit: the commit as head and its first parent as base. A commit without
    ///     a parent fails the read.
    /// </summary>
    /// <param name="commit">The full hash of the commit.</param>
    /// <param name="parents">The parents of the commit, the first parent first.</param>
    /// <exception cref="PullRequestViewReadException">The commit has no parent.</exception>
    internal static PullRequestViewRevision RevisionOf(string commit, IReadOnlyList<string> parents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commit);
        ArgumentNullException.ThrowIfNull(parents);
        return parents.Count == 0 || string.IsNullOrWhiteSpace(parents[0])
            ? throw new PullRequestViewReadException(PullRequestViewReadFailure.Failed, NoParent)
            : new PullRequestViewRevision(commit, parents[0]);
    }

    /// <summary>
    ///     Returns the commit that the revision of the changes of a commit names: the head as the commit and the base as its
    ///     only known parent. A reader that builds the diff of one file from the changes of the commit reads them with it.
    /// </summary>
    /// <param name="revision">The revision of the changes of the commit.</param>
    internal static PullRequestViewCommit CommitOf(PullRequestViewRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return new PullRequestViewCommit(revision.HeadSha ?? string.Empty, revision.BaseSha is { } parent ? [parent] : [], null, false, null, null);
    }

    /// <summary>The parent hashes of a listing without empty entries, in the order of the provider.</summary>
    /// <param name="parents">The parent hashes as the provider lists them, or null.</param>
    internal static IReadOnlyList<string> Parents(IEnumerable<string?>? parents) =>
        (parents ?? []).Where(parent => !string.IsNullOrWhiteSpace(parent)).Select(parent => parent!).ToList();

    /// <summary>
    ///     Returns the commit as the commit list of the PR view holds it, or null for an entry without a hash. A message of
    ///     white space alone counts as no message.
    /// </summary>
    internal static PullRequestViewCommit? Commit(
        string? sha,
        IEnumerable<string?>? parents,
        string? message,
        bool messageTruncated,
        string? authorName,
        DateTimeOffset? authoredAt) =>
        string.IsNullOrWhiteSpace(sha)
            ? null
            : new PullRequestViewCommit(
                sha.Trim(),
                Parents(parents),
                string.IsNullOrWhiteSpace(message) ? null : message.TrimEnd(),
                messageTruncated,
                string.IsNullOrWhiteSpace(authorName) ? null : authorName.Trim(),
                authoredAt);
}
