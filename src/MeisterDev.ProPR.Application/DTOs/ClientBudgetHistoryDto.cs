// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>Estimated USD spend for a single calendar month in a client's budget history.</summary>
/// <param name="Year">The calendar year.</param>
/// <param name="Month">The calendar month (1-12).</param>
/// <param name="PeriodStart">Inclusive first day of the month (UTC).</param>
/// <param name="SpentUsd">
///     Estimated USD spent in the month (month-to-date for the current, in-progress month; the full month for past
///     months). Unpriced usage is omitted, not coerced to zero.
/// </param>
/// <param name="SpendIsApproximate">
///     True when some usage in the month had no price, estimated tokens or a rate that stands in for a missing one, so the
///     total is approximate. Usage without a price adds nothing to the total.
/// </param>
/// <param name="EffectiveSoftCapUsd">
///     The soft cap in force for that month — the currently configured cap plus the allowance manual resets granted
///     in that month — or null when unset (no limit).
/// </param>
/// <param name="EffectiveHardCapUsd">
///     The hard cap in force for that month, composed like <paramref name="EffectiveSoftCapUsd" />.
/// </param>
/// <param name="ResetCount">How many manual spend resets the month received.</param>
public sealed record BudgetMonthSpendDto(
    int Year,
    int Month,
    DateOnly PeriodStart,
    decimal SpentUsd,
    bool SpendIsApproximate,
    decimal? EffectiveSoftCapUsd = null,
    decimal? EffectiveHardCapUsd = null,
    int ResetCount = 0);

/// <summary>
///     Response DTO for <c>GET /admin/clients/{clientId}/budget/history</c>: the client's estimated USD spend per
///     calendar month over a trailing window, plus the currently configured monthly caps for comparison. Because
///     caps are not snapshotted historically, the caps describe the current configuration, not the caps that were
///     in effect in each past month.
/// </summary>
/// <param name="ClientId">The client the history belongs to.</param>
/// <param name="MonthlySoftCapUsd">The currently configured monthly soft cap, or null when unset (no limit).</param>
/// <param name="MonthlyHardCapUsd">The currently configured monthly hard cap, or null when unset (no limit).</param>
/// <param name="Months">One entry per month in the window, oldest first (months with no spend are present with zero).</param>
public sealed record ClientBudgetHistoryDto(
    Guid ClientId,
    decimal? MonthlySoftCapUsd,
    decimal? MonthlyHardCapUsd,
    IReadOnlyList<BudgetMonthSpendDto> Months);
