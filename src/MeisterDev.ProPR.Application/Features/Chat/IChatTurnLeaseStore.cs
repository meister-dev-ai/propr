// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Claims, renews, hands back and requeues the leases of the workers on turns.</summary>
/// <remarks>
///     Each method is one conditional update in the database, and the database clock sets every expiry, so the clocks of
///     the instances do not need to agree. A claim sets a new generation, and every later write of the worker names that
///     generation, so a worker that paused past the expiry of its lease cannot write into a turn that another worker
///     continues.
/// </remarks>
public interface IChatTurnLeaseStore
{
    /// <summary>Claims the oldest queued turn that has waited for at least the given time.</summary>
    /// <remarks>
    ///     The claim returns the lease and the facts of the turn from its own update, so the claim holds the generation that
    ///     the update set, also when a later claim of the same owner raised the generation again.
    /// </remarks>
    /// <param name="owner">The worker, as <c>{MachineName}:{ProcessId}</c>.</param>
    /// <param name="leaseDuration">How long the lease lasts unless the worker renews it.</param>
    /// <param name="minimumQueueAge">How long the turn has waited at least; zero for any queued turn.</param>
    /// <param name="ct">
    ///     Cancellation token. A cancellation after the database applied the update loses the claim until the lease
    ///     expires, so the worker claims without one and hands a claim back that arrives after the stop of the host.
    /// </param>
    /// <returns>The claim, or null when no queued turn qualifies.</returns>
    Task<ChatTurnClaim?> TryClaimNextAsync(
        string owner,
        TimeSpan leaseDuration,
        TimeSpan minimumQueueAge,
        CancellationToken ct = default);

    /// <summary>Renews the lease and reads the stop flag of the turn.</summary>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="leaseDuration">How long the renewed lease lasts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     Whether the worker still holds the lease and whether the user asked to stop the turn. A turn that runs under
    ///     another owner or generation, that ended or whose conversation is deleted is lost for the worker.
    /// </returns>
    Task<ChatTurnRenewal> TryRenewAsync(ChatTurnLease lease, TimeSpan leaseDuration, CancellationToken ct = default);

    /// <summary>
    ///     Hands the turn back to the queue on a planned shutdown of the instance. The hand-back does not count as a loss of
    ///     the instance, so the number of losses of the turn stays the same.
    /// </summary>
    /// <param name="lease">The lease of the worker.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the worker still held the lease and the turn is queued again.</returns>
    Task<bool> TryReleaseAsync(ChatTurnLease lease, CancellationToken ct = default);

    /// <summary>Lists the running turns whose lease expired, by the database clock.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ChatTurnExpiredLease>> ListExpiredAsync(CancellationToken ct = default);

    /// <summary>
    ///     Moves a running turn whose lease expired back to the queue and counts the loss of its instance. At the last
    ///     allowed loss, the turn fails with <c>instance_lost</c> instead, with a failed assistant message and the event
    ///     <c>turn.failed</c>. When the user stopped the turn before the last loss, the turn ends as stopped instead, with a
    ///     stopped assistant message without text.
    /// </summary>
    /// <param name="lease">The expired lease, as <see cref="ListExpiredAsync" /> found it.</param>
    /// <param name="maxInstanceLosses">At which loss the turn fails.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    ///     What the store did. A turn whose lease was renewed, that ended or that another sweep took back first stays
    ///     unchanged.
    /// </returns>
    Task<ChatTurnRequeueOutcome> TryRequeueExpiredAsync(ChatTurnExpiredLease lease, int maxInstanceLosses, CancellationToken ct = default);
}
