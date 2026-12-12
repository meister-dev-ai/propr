// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Extensibility.Execution;

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Opens the ambient scopes of a run, which the decorators of the chat client read on each model call.</summary>
/// <remarks>
///     The budget scope refuses a model call once the spend reached a hard cap. The execution scope attributes the usage of
///     each call to the turn and refuses a call after the execution authority stopped the turn. The services are optional,
///     because a host without budgeting or without an execution authority does not register all of them.
/// </remarks>
public sealed class ChatExecutionScopes(
    IBudgetScopeAccessor? budgets = null,
    IExecutionScopeAccessor? executions = null,
    IExecutionAdmission? admission = null)
{
    /// <summary>Opens the scopes of a run for the current call context and returns a handle that closes them.</summary>
    /// <param name="claim">The claim of the worker.</param>
    /// <param name="budget">The budget scope of the run, or null when no cap applies.</param>
    public IDisposable Begin(ChatTurnClaim claim, BudgetScope? budget)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var budgetHandle = budget is null ? null : budgets?.BeginScope(budget);

        // A turn that continues after the loss of an instance keeps its attempt, as at its admission.
        var executionHandle = admission is { IsActive: true }
            ? executions?.BeginScope(new ExecutionScope(new ExecutionIdentity(ExecutionKind.ChatTurn, claim.TurnId, 1), claim.TenantId, claim.ClientId))
            : null;
        return new Handle(budgetHandle, executionHandle);
    }

    private sealed class Handle(IDisposable? budget, IDisposable? execution) : IDisposable
    {
        public void Dispose()
        {
            execution?.Dispose();
            budget?.Dispose();
        }
    }
}
