// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Features.Budgeting.Models;

/// <summary>
///     The USD budget caps resolved for a review job's client and the tenant that client belongs to. Every cap is
///     optional; a null cap means no limit for that scope and threshold. Soft and hard caps are independent dollar
///     values (e.g. $80 soft / $100 hard). The monthly, per-PR and tenant soft caps hold new jobs at admission; the
///     increment soft cap instead stops a running job from scanning further files and concludes it with a
///     synthesis. Hard caps cut further model calls.
/// </summary>
public sealed record BudgetCaps(
    decimal? MonthlySoftCapUsd,
    decimal? MonthlyHardCapUsd,
    decimal? PullRequestSoftCapUsd,
    decimal? PullRequestHardCapUsd,
    decimal? IncrementSoftCapUsd,
    decimal? IncrementHardCapUsd,
    decimal? TenantMonthlySoftCapUsd = null,
    decimal? TenantMonthlyHardCapUsd = null)
{
    /// <summary>Caps with no configured limits (the opt-in default: nothing is enforced).</summary>
    public static BudgetCaps None { get; } = new(null, null, null, null, null, null);

    /// <summary>True when at least one cap is configured, so enforcement applies to the job.</summary>
    public bool AnyConfigured =>
        this.MonthlySoftCapUsd is not null ||
        this.MonthlyHardCapUsd is not null ||
        this.PullRequestSoftCapUsd is not null ||
        this.PullRequestHardCapUsd is not null ||
        this.IncrementSoftCapUsd is not null ||
        this.IncrementHardCapUsd is not null ||
        this.TenantMonthlySoftCapUsd is not null ||
        this.TenantMonthlyHardCapUsd is not null;

    /// <summary>True when the per-increment soft cap is configured (the in-run graceful-stop threshold).</summary>
    public bool IncrementSoftCapConfigured => this.IncrementSoftCapUsd is not null;

    /// <summary>True when at least one hard cap is configured (the only kind the in-run gate enforces).</summary>
    public bool AnyHardCapConfigured =>
        this.MonthlyHardCapUsd is not null ||
        this.PullRequestHardCapUsd is not null ||
        this.IncrementHardCapUsd is not null ||
        this.TenantMonthlyHardCapUsd is not null;
}
