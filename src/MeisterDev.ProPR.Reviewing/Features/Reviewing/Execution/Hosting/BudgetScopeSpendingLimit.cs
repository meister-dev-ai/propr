// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.ReviewCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>The soft cap per review increment from the budget of the client.</summary>
/// <param name="budgetScope">The budget of the running review.</param>
public sealed class BudgetScopeSpendingLimit(IBudgetScopeAccessor budgetScope) : IReviewSpendingLimit
{
    /// <inheritdoc />
    public bool IsReached => budgetScope.Current?.IsIncrementSoftCapReached() == true;

    /// <inheritdoc />
    /// <remarks>
    ///     The amounts are those of the moment when <see cref="IsReached" /> first found the cap reached. A cap that the
    ///     last file crossed is not reported, because no file was left out because of it.
    /// </remarks>
    public ReviewSpending? Spending =>
        budgetScope.Current?.IncrementSoftCapBreach is { } breach ? new ReviewSpending(breach.ThresholdUsd, breach.SpentUsd) : null;
}
