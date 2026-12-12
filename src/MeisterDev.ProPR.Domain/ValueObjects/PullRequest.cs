// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>
///     Represents a pull request and the files changed within it.
/// </summary>
/// <param name="OrganizationUrl">Organization URL containing the repository.</param>
/// <param name="ProjectId">Project identifier.</param>
/// <param name="RepositoryId">Repository identifier.</param>
/// <param name="RepositoryName">Repository display name.</param>
/// <param name="PullRequestId">Pull request numeric id.</param>
/// <param name="IterationId">Iteration id within the pull request.</param>
/// <param name="Title">Title of the pull request.</param>
/// <param name="Description">Optional description of the pull request.</param>
/// <param name="SourceBranch">Source branch name.</param>
/// <param name="TargetBranch">Target branch name.</param>
/// <param name="ChangedFiles">
///     Files to review in this pass. On a first-pass review this is all files changed in the PR.
///     On a re-review it is the delta — only files that changed since the last reviewed iteration.
/// </param>
/// <param name="Status">Current status of the pull request (defaults to <see cref="PrStatus.Active" />).</param>
/// <param name="ExistingThreads">
///     Existing comment threads on the PR fetched before the review runs.
///     Used to provide AI context and to avoid posting duplicate bot comments.
///     Defaults to <c>null</c> (treated as empty — no deduplication).
/// </param>
/// <param name="AllChangedFileSummaries">
///     Full manifest of every file changed in the PR since the target branch (path + change type only).
///     Populated on re-review passes so the AI manifest section still covers the complete PR scope
///     even though <see cref="ChangedFiles" /> holds only the delta.
///     When <c>null</c> (first-pass fetch), <see cref="AllPrFileSummaries" /> derives it from
///     <see cref="ChangedFiles" />.
/// </param>
/// <param name="AuthorizedIdentityId">
///     Provider-authenticated identity GUID when the review host exposes one: the account whose token
///     fetched this pull request and posts on it. Thread ownership falls back to this identity for a thread
///     with no recorded posting provenance. The configured reviewer identity is not consulted.
/// </param>
/// <param name="AuthorizedIdentityName">
///     Provider-native login or display name of the same authenticated connection identity, for hosts that
///     name authors that way rather than by GUID. Used on the same terms as
///     <paramref name="AuthorizedIdentityId" />.
/// </param>
/// <param name="LinkedItems">
///     Work items (Azure DevOps) or issues (GitHub, GitLab, Forgejo) linked to the pull request,
///     discovered and bounded before the review runs so the model can judge the change against its
///     intended direction. Defaults to <c>null</c> (treated as empty — no linked-item context).
/// </param>
/// <param name="Author">
///     The account that opened the pull request, as the provider reports it on the fetch. Distinct from
///     <paramref name="AuthorizedIdentityId" />, which names the connection the fetch ran as. Defaults to
///     <c>null</c>; a payload without a usable author yields <c>null</c> as well.
/// </param>
public sealed record PullRequest(
    string OrganizationUrl,
    string ProjectId,
    string RepositoryId,
    string RepositoryName,
    int PullRequestId,
    int IterationId,
    string Title,
    string? Description,
    string SourceBranch,
    string TargetBranch,
    IReadOnlyList<ChangedFile> ChangedFiles,
    PrStatus Status = PrStatus.Active,
    IReadOnlyList<PrCommentThread>? ExistingThreads = null,
    IReadOnlyList<ChangedFileSummary>? AllChangedFileSummaries = null,
    Guid? AuthorizedIdentityId = null,
    string? AuthorizedIdentityName = null,
    IReadOnlyList<LinkedItem>? LinkedItems = null,
    PullRequestAuthor? Author = null)
{
    /// <summary>The immutable source commit used to fetch changed-file content, when known.</summary>
    public string? FetchedHeadSha { get; init; }

    /// <summary>
    ///     Full manifest of all files changed in the PR since the target branch (path + change type only).
    ///     On re-review passes this covers the entire PR scope; on first-pass it mirrors
    ///     <see cref="ChangedFiles" />.
    /// </summary>
    public IReadOnlyList<ChangedFileSummary> AllPrFileSummaries =>
        this.AllChangedFileSummaries ??
        this.ChangedFiles.Select(f => new ChangedFileSummary(f.Path, f.ChangeType)).ToList().AsReadOnly();
}
