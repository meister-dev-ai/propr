// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>
///     Provides persisted per-client review settings.
///     This no longer participates in legacy client-key lookup or rotation.
/// </summary>
public interface IClientRegistry
{
    /// <summary>
    ///     Returns the configured provider reviewer-trigger identity for the given client and provider host,
    ///     or <see langword="null" /> when no active connection or reviewer identity is configured.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="host">Normalized provider host for the active connection lookup.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ReviewerIdentity?> GetReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns the configured provider reviewer-trigger identity when present, or a provider-derived fallback identity
    ///     used only for automated trigger evaluation when the provider supports one.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="host">Normalized provider host for the active connection lookup.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ReviewerIdentity?> GetEffectiveReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default);

    /// <summary>
    ///     Returns the review settings of the given client, read together, or <see cref="ClientReviewSettings.Default" />
    ///     when the client does not exist. A review job in the host reads them once at its start. A job on a runner reads
    ///     them when ProPR dispatches it and again when the runner returns its result, so its publication follows the
    ///     settings at that time.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ClientReviewSettings> GetReviewSettingsAsync(Guid clientId, CancellationToken ct = default);

    /// <summary>
    ///     Returns the tenant owning the given client, or <see langword="null" /> when the client does not exist or
    ///     is not assigned to a tenant. Callers enforcing a tenant boundary must treat <see langword="null" /> as
    ///     "boundary cannot be established" and refuse, rather than as "no boundary applies".
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<Guid?> GetTenantIdAsync(Guid clientId, CancellationToken ct = default);
}

/// <summary>
///     The per-file byte limits a tenant states for its reviews. A null value leaves the installation value in
///     force, so a tenant that states nothing reviews exactly as the installation does.
/// </summary>
/// <param name="MaxFileSizeBytes">Largest file the reviewer may read, or null for the installation value.</param>
/// <param name="MaxStructuralParseBytes">Largest source the structural analyzer accepts, or null for the installation value.</param>
public sealed record TenantReviewLimits(int? MaxFileSizeBytes = null, int? MaxStructuralParseBytes = null)
{
    /// <summary>Limits stating nothing, so the installation values stay in force.</summary>
    public static TenantReviewLimits None { get; } = new();

    /// <summary>True when the tenant states at least one limit of its own.</summary>
    public bool AnyStated => this.MaxFileSizeBytes is not null || this.MaxStructuralParseBytes is not null;
}
