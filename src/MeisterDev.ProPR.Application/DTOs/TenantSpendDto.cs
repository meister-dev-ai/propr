// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>Aggregated USD spend for a single calendar month across a tenant.</summary>
/// <param name="Year">The calendar year.</param>
/// <param name="Month">The calendar month (1-12).</param>
/// <param name="PeriodStart">Inclusive first day of the month (UTC).</param>
/// <param name="SpentUsd">Aggregate estimated USD spent across the tenant's clients that month (month-to-date for the current month).</param>
/// <param name="EffectiveSoftCapUsd">
///     Sum of the soft caps in force for that month — each client's configured cap plus the allowance its resets
///     granted in that month — or null when no client capped that scope.
/// </param>
/// <param name="EffectiveHardCapUsd">Sum of the hard caps in force for that month, composed like <paramref name="EffectiveSoftCapUsd" />.</param>
/// <param name="ResetCount">How many manual spend resets the tenant's clients received that month, in total.</param>
public sealed record TenantSpendMonthDto(
    int Year,
    int Month,
    DateOnly PeriodStart,
    decimal SpentUsd,
    decimal? EffectiveSoftCapUsd = null,
    decimal? EffectiveHardCapUsd = null,
    int ResetCount = 0);

/// <summary>
///     Response DTO for <c>GET /admin/tenants/{tenantId}/budget/spend</c>: the tenant's aggregate USD spend for the
///     current monthly period plus a trailing per-month trend. Because budgets are configured per client, the caps
///     here are the SUM of the tenant's clients' monthly caps (a reference total, not a tenant-level cap); they are
///     null when no client in the tenant has that cap configured.
/// </summary>
/// <param name="TenantId">The tenant the spend belongs to.</param>
/// <param name="PeriodStart">Inclusive first day of the current monthly period (UTC).</param>
/// <param name="PeriodEnd">Inclusive last day of the current monthly period (UTC).</param>
/// <param name="AsOf">The UTC date spend was computed as of.</param>
/// <param name="SpentToDateUsd">Aggregate estimated USD spent across the tenant's clients this period to date.</param>
/// <param name="MonthlySoftCapUsd">
///     Sum of the caps in force for the tenant's clients this period (each client's configured soft cap plus any
///     allowance its manual resets granted), or null when none are configured.
/// </param>
/// <param name="MonthlyHardCapUsd">
///     Sum of the tenant's clients' hard caps in force this period, composed like <paramref name="MonthlySoftCapUsd" />.
/// </param>
/// <param name="ProjectedPeriodSpendUsd">The projected full-period aggregate spend on the current run-rate.</param>
/// <param name="Months">Per-month aggregate spend over the trailing window, oldest first.</param>
/// <param name="ResetCount">How many manual spend resets the tenant's clients received this period, in total.</param>
/// <param name="LastResetAt">When the most recent manual spend reset in this period was performed (UTC), or null when none.</param>
/// <param name="TenantMonthlySoftCapUsd">
///     The tenant's own monthly soft cap, or null when the tenant has no soft cap. Unlike
///     <paramref name="MonthlySoftCapUsd" /> this is a ceiling enforcement applies to the tenant's aggregate spend.
/// </param>
/// <param name="TenantMonthlyHardCapUsd">The tenant's own monthly hard cap, or null when the tenant has no hard cap.</param>
public sealed record TenantSpendDto(
    Guid TenantId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateOnly AsOf,
    decimal SpentToDateUsd,
    decimal? MonthlySoftCapUsd,
    decimal? MonthlyHardCapUsd,
    decimal? ProjectedPeriodSpendUsd,
    IReadOnlyList<TenantSpendMonthDto> Months,
    int ResetCount = 0,
    DateTime? LastResetAt = null,
    decimal? TenantMonthlySoftCapUsd = null,
    decimal? TenantMonthlyHardCapUsd = null);
