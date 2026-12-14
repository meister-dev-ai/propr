// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.ExecutionAuthority;

/// <summary>
///     The writes to a review job that the admission of the execution authority makes: it records the author of the pull
///     request, holds a job and refuses a job that nobody has claimed yet.
/// </summary>
public interface IReviewAdmissionJobStore
{
    /// <summary>
    ///     Holds a queued review job until <paramref name="heldUntil" />, because its pull request has already
    ///     started the number of reviews its client allows within the hour. No-op unless the job is pending.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="heldUntil">When the job becomes admissible again.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task SetAdmissionHeldAsync(Guid id, DateTimeOffset heldUntil, CancellationToken ct = default);

    /// <summary>
    ///     Ends a review job that no worker or runner has claimed yet, because the execution authority refused it.
    ///     A job in any other status keeps it: a refusal that arrives after another caller claimed the job leaves
    ///     the running review alone.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="reason">The authority's text, which is posted on the pull request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether this call was the one that refused the job.</returns>
    Task<bool> SetQueuedAdmissionRefusedAsync(Guid id, string reason, CancellationToken ct = default);

    /// <summary>
    ///     Records the author the provider reported for the reviewed pull request, overwriting whatever an
    ///     earlier fetch of the same job recorded. No-op when the job no longer exists.
    /// </summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="author">The author the fetch reported.</param>
    /// <param name="ct">The cancellation token.</param>
    Task UpdatePullRequestAuthorAsync(Guid id, PullRequestAuthor author, CancellationToken ct = default);
}
