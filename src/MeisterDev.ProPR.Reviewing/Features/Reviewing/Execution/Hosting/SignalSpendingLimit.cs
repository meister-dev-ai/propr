// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.ReviewCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>
///     A spending limit that another host meters. The review learns only whether the limit is reached, not the amounts.
/// </summary>
/// <param name="reached">Reports whether the limit is reached.</param>
public sealed class SignalSpendingLimit(Func<bool> reached) : IReviewSpendingLimit
{
    /// <inheritdoc />
    public bool IsReached => reached();

    /// <inheritdoc />
    /// <remarks>
    ///     The host that meters the limit knows the amounts. The review reports the limit as soon as the signal is set,
    ///     also when the last file reached it.
    /// </remarks>
    public ReviewSpending? Spending => reached() ? new ReviewSpending(null, null) : null;
}
