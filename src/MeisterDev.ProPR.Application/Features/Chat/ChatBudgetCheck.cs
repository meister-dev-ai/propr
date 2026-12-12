// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Reads the monthly budgets of a client and its tenant before ProPR queues or starts a turn and during its run.</summary>
/// <remarks>
///     Chat spend reaches the daily usage samples of the client, so the monthly scopes of the client and the tenant count
///     it. The caps of a pull request and an increment bound the automatic work on one pull request and do not apply to
///     chat. Without the budgeting services, which the host registers with a database, the check finds no cap.
/// </remarks>
public sealed class ChatBudgetCheck(
    TimeProvider time,
    IBudgetCapsProvider? capsProvider = null,
    IReviewSpendAccumulator? spendAccumulator = null)
{
    /// <summary>Whether a hard cap of the client or the tenant is reached.</summary>
    /// <param name="clientId">The client that pays.</param>
    /// <param name="unitOfWorkId">The turn, or a new identifier before ProPR stores the turn.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> IsExhaustedAsync(Guid clientId, Guid unitOfWorkId, CancellationToken ct = default) =>
        IsHardCapReached(await this.OpenAsync(clientId, unitOfWorkId, ct).ConfigureAwait(false));

    /// <summary>
    ///     Returns the monthly caps of the client and the tenant with their spend so far, or null when neither has a cap.
    ///     The scope adds the cost of each model call of the run to the spend.
    /// </summary>
    /// <param name="clientId">The client that pays.</param>
    /// <param name="unitOfWorkId">The turn, or a new identifier before ProPR stores the turn.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<BudgetScope?> OpenAsync(Guid clientId, Guid unitOfWorkId, CancellationToken ct = default)
    {
        if (capsProvider is null || spendAccumulator is null)
        {
            return null;
        }

        var configured = await capsProvider.GetCapsAsync(clientId, ct).ConfigureAwait(false);
        var caps = configured with
        {
            PullRequestSoftCapUsd = null,
            PullRequestHardCapUsd = null,
            IncrementSoftCapUsd = null,
            IncrementHardCapUsd = null,
        };
        if (!caps.AnyConfigured)
        {
            return null;
        }

        var baseline = await spendAccumulator
            .GetBaselineAsync(ReviewSpendSubject.ForClient(unitOfWorkId, clientId), DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime), ct)
            .ConfigureAwait(false);
        return new BudgetScope(caps, baseline);
    }

    /// <summary>Whether the spend with the model calls of the run reached a hard cap.</summary>
    /// <param name="scope">The budget of the run, or null without a cap.</param>
    public static bool IsHardCapReached(BudgetScope? scope) =>
        scope is not null && BudgetEvaluator.FindHardCapBreach(scope.Caps, ClientSpend(scope), 0m, 0m, TenantSpend(scope)) is not null;

    /// <summary>Whether the spend with the model calls of the run reached a soft cap.</summary>
    /// <param name="scope">The budget of the run, or null without a cap.</param>
    public static bool IsSoftCapReached(BudgetScope? scope) =>
        scope is not null && BudgetEvaluator.FindSoftCapBreach(scope.Caps, ClientSpend(scope), 0m, TenantSpend(scope)) is not null;

    private static decimal ClientSpend(BudgetScope scope) => scope.Baseline.ClientMonthToDate.KnownUsd + scope.RunningUsd;

    private static decimal TenantSpend(BudgetScope scope) => scope.Baseline.TenantMonthToDate.KnownUsd + scope.RunningUsd;
}
