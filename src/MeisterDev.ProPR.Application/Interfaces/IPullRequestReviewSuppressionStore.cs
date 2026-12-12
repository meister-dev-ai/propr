// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>The coordinates of one pull request in one client, as review jobs of the client record them.</summary>
/// <param name="ClientId">The client.</param>
/// <param name="ProviderScopePath">The scope coordinate.</param>
/// <param name="ProviderProjectKey">The project coordinate.</param>
/// <param name="RepositoryId">The repository coordinate.</param>
/// <param name="PullRequestId">The number of the pull request.</param>
public sealed record PullRequestReviewSuppressionKey(
    Guid ClientId,
    string ProviderScopePath,
    string ProviderProjectKey,
    string RepositoryId,
    int PullRequestId)
{
    /// <summary>The length of the column that stores the scope coordinate.</summary>
    public const int MaxProviderScopePathLength = 512;

    /// <summary>The length of the column that stores the project coordinate.</summary>
    public const int MaxProviderProjectKeyLength = 512;

    /// <summary>The length of the column that stores the repository coordinate.</summary>
    public const int MaxRepositoryIdLength = 256;

    /// <summary>
    ///     Returns the key in the form the store compares: trimmed, without a trailing slash on the scope path, and in
    ///     lower case. The crawl, the webhooks and the pull request list each carry the coordinates from their own
    ///     configuration, and these can differ in case or in a trailing slash.
    /// </summary>
    public PullRequestReviewSuppressionKey Normalize() =>
        this with
        {
            ProviderScopePath = this.ProviderScopePath.Trim().TrimEnd('/').ToLowerInvariant(),
            ProviderProjectKey = this.ProviderProjectKey.Trim().ToLowerInvariant(),
            RepositoryId = this.RepositoryId.Trim().ToLowerInvariant(),
        };

    /// <summary>
    ///     Whether the repository coordinate names one repository on the host of the scope without the project
    ///     coordinate, which holds for a GUID alone.
    /// </summary>
    /// <remarks>
    ///     Azure DevOps identifies a repository by a GUID, which names one repository in the organization. GitHub,
    ///     GitLab and Forgejo identify a repository by a number, and GitLab also by the path of the project, but a
    ///     request to the API can send a bare repository name, and a name can consist of digits as well. ProPR cannot
    ///     tell such a name from a provider identifier by its form, so every coordinate other than a GUID is compared
    ///     together with the project coordinate.
    /// </remarks>
    public bool NamesOneRepositoryOnItsHost => Guid.TryParse(this.RepositoryId.Trim(), out _);
}

/// <summary>
///     A user stopped the review of a pull request, and the automatic triggers of the client create no review of the
///     pull request while its head commit stays the same.
/// </summary>
/// <param name="Key">The pull request.</param>
/// <param name="HeadSha">
///     The head commit at the time of the stop, or null when ProPR knew none. The first automatic pass that reads a
///     head records it.
/// </param>
/// <param name="SuppressedByUserId">The user who stopped the review, when known.</param>
/// <param name="SuppressedAt">When the review was stopped.</param>
public sealed record PullRequestReviewSuppression(
    PullRequestReviewSuppressionKey Key,
    string? HeadSha,
    Guid? SuppressedByUserId,
    DateTimeOffset SuppressedAt);

/// <summary>
///     Stores the suppressions of automatic reviews. A suppression differs from a block: it ends when the pull request
///     receives a new head commit or when a user starts a review, while a block stays until an administrator lifts it.
/// </summary>
public interface IPullRequestReviewSuppressionStore
{
    /// <summary>Reads the suppression of the pull request, or null when its automatic reviews are not suppressed.</summary>
    Task<PullRequestReviewSuppression?> GetAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default);

    /// <summary>Reads the suppressions of the given clients.</summary>
    Task<IReadOnlyList<PullRequestReviewSuppression>> ListAsync(IReadOnlyCollection<Guid> clientIds, CancellationToken ct = default);

    /// <summary>Records the suppression, or replaces the existing suppression of the same pull request.</summary>
    Task SuppressAsync(PullRequestReviewSuppression suppression, CancellationToken ct = default);

    /// <summary>
    ///     Records the head commit of a suppression that a stop recorded without one, while the stored suppression is
    ///     still the one that was read: it records no head and the time at which it was recorded is unchanged.
    /// </summary>
    /// <param name="read">The suppression as the caller read it.</param>
    /// <param name="headSha">The head commit to record.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the head was recorded.</returns>
    Task<bool> RecordHeadAsync(PullRequestReviewSuppression read, string headSha, CancellationToken ct = default);

    /// <summary>Removes the suppression of the pull request.</summary>
    /// <returns>True when a suppression was removed.</returns>
    Task<bool> ClearAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default);

    /// <summary>
    ///     Removes the suppression of the pull request while it is still the one that was read: it records the same
    ///     head commit and the same time. A user can stop the pull request again at the same head, and the suppression
    ///     of that later stop stays.
    /// </summary>
    /// <param name="read">The suppression as the caller read it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a suppression was removed.</returns>
    Task<bool> ClearIfUnchangedAsync(PullRequestReviewSuppression read, CancellationToken ct = default);

    /// <summary>
    ///     Removes every suppression of the pull request that the key names. For an Azure DevOps repository GUID this
    ///     includes every spelling of the project coordinate: a stop records the coordinates of its request, and a
    ///     restart or a start can carry the coordinates of a job that a configuration wrote with the project
    ///     identifier where the stop has the project name.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The client, the number of the pull request, the repository coordinate and the scope coordinate are
    ///         compared in the normalized form of the key. The scope coordinate is the host for GitHub, GitLab and
    ///         Forgejo, and the host with the organization for Azure DevOps, so a suppression on another host or in
    ///         another Azure DevOps organization stays.
    ///     </para>
    ///     <para>
    ///         An Azure DevOps repository GUID names one repository on its host, so the suppressions of every project
    ///         coordinate end (<see cref="PullRequestReviewSuppressionKey.NamesOneRepositoryOnItsHost" />). Any other
    ///         repository coordinate, a number or a name, is compared together with the project coordinate, because two
    ///         owners on one GitHub, GitLab or Forgejo host, or two projects of one Azure DevOps organization, can each
    ///         have a repository of that name.
    ///     </para>
    /// </remarks>
    /// <param name="key">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of suppressions removed.</returns>
    Task<int> ClearPullRequestAsync(PullRequestReviewSuppressionKey key, CancellationToken ct = default);
}
