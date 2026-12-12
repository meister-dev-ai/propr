// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Enums;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Administrative CRUD operations for tenant boundaries and tenant login policy.</summary>
public interface ITenantAdminService
{
    /// <summary>
    ///     Lists all tenants visible to the admin surface.
    /// </summary>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The tenant list.</returns>
    Task<IReadOnlyList<TenantDto>> GetAllAsync(CancellationToken ct = default);

    /// <summary>
    ///     Gets a tenant by identifier.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The tenant when found; otherwise <c>null</c>.</returns>
    Task<TenantDto?> GetByIdAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    ///     Gets a tenant by slug.
    /// </summary>
    /// <param name="tenantSlug">Tenant slug.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The tenant when found; otherwise <c>null</c>.</returns>
    Task<TenantDto?> GetBySlugAsync(string tenantSlug, CancellationToken ct = default);

    /// <summary>
    ///     Creates a tenant with the supplied login policy.
    /// </summary>
    /// <param name="slug">Tenant slug.</param>
    /// <param name="displayName">Tenant display name.</param>
    /// <param name="isActive">Whether the tenant starts active.</param>
    /// <param name="localLoginEnabled">Whether local login starts enabled.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The created tenant.</returns>
    Task<TenantDto> CreateAsync(
        string slug,
        string displayName,
        bool isActive = true,
        bool localLoginEnabled = true,
        CancellationToken ct = default);

    /// <summary>
    ///     Applies a partial update to a tenant.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="displayName">Optional replacement display name.</param>
    /// <param name="isActive">Optional replacement active flag.</param>
    /// <param name="localLoginEnabled">Optional replacement local-login flag.</param>
    /// <param name="allowedAiProviderKinds">
    ///     Optional replacement permitted-family list, by identity key; an empty list lifts the family
    ///     restriction. Entries no loaded family claims survive the write and are removed through
    ///     <paramref name="removedUnresolvedAiProviderKinds" /> alone.
    /// </param>
    /// <param name="allowedAiEndpointHosts">
    ///     Optional replacement permitted-host list; an empty list lifts the endpoint restriction.
    /// </param>
    /// <param name="removedUnresolvedAiProviderKinds">
    ///     Permitted-family entries no loaded family claims, to remove from the stored list. Naming an entry here
    ///     is what removes it, so a removal cannot happen as a side effect of saving the families. An entry the
    ///     tenant does not hold is ignored, and the returned tenant reports what remains.
    /// </param>
    /// <param name="reasoningCapturePolicy">
    ///     Optional replacement reasoning-capture policy; <c>null</c> leaves it unchanged and
    ///     <see cref="ReasoningCapturePolicy.InstallationDefault" /> clears the tenant's override.
    /// </param>
    /// <param name="budget">
    ///     Optional replacement monthly budget caps. Null leaves both caps unchanged; a cap set to null inside the
    ///     supplied value clears that cap back to no limit.
    /// </param>
    /// <param name="reviewLimits">
    ///     Optional replacement per-file byte limits. Null leaves both unchanged; a value set to null inside the
    ///     supplied record puts the installation value back in force.
    /// </param>
    /// <param name="personalScmTokensEnabled">
    ///     Optional new state of the permission for personal source-control tokens; <c>null</c> leaves it unchanged.
    /// </param>
    /// <param name="chatPolicy">
    ///     Optional new chat policy; <c>null</c> leaves it unchanged and <see cref="ChatPolicy.InstallationDefault" />
    ///     returns the decision to the installation variable.
    /// </param>
    /// <param name="chatRetentionDays">
    ///     Optional new retention period of chat conversations in days, from 1 to 365; <c>null</c> leaves it unchanged
    ///     and 0 returns the tenant to the installation value.
    /// </param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>The updated tenant when found; otherwise <c>null</c>.</returns>
    Task<TenantDto?> PatchAsync(
        Guid tenantId,
        string? displayName = null,
        bool? isActive = null,
        bool? localLoginEnabled = null,
        IReadOnlyList<string>? allowedAiProviderKinds = null,
        IReadOnlyList<string>? allowedAiEndpointHosts = null,
        IReadOnlyList<string>? removedUnresolvedAiProviderKinds = null,
        ReasoningCapturePolicy? reasoningCapturePolicy = null,
        TenantBudgetConfigDto? budget = null,
        TenantReviewLimitsDto? reviewLimits = null,
        bool? personalScmTokensEnabled = null,
        ChatPolicy? chatPolicy = null,
        int? chatRetentionDays = null,
        CancellationToken ct = default);

    /// <summary>
    ///     Determines whether a tenant exists.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns><c>true</c> when the tenant exists; otherwise <c>false</c>.</returns>
    Task<bool> ExistsAsync(Guid tenantId, CancellationToken ct = default);
}
