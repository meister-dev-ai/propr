// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Extensibility.Execution;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Creates the ambient scopes the AI calls of a review job run under, and ends a job whose budget scope reached a
///     cap.
/// </summary>
/// <remarks>
///     The budget scope refuses a model call once the spend of the client reached a hard cap, and records a reached
///     soft cap. The execution scope attributes the usage of each call to the job and refuses a call after the
///     execution authority stopped the job. A client without a configured cap has no budget scope, and an installation
///     without a registered execution authority has no execution scope.
/// </remarks>
public sealed partial class ReviewExecutionScopes(
    IBudgetCapsProvider budgetCapsProvider,
    IReviewSpendAccumulator spendAccumulator,
    IBudgetScopeAccessor budgetScopeAccessor,
    IBudgetEventPublisher budgetEventPublisher,
    IExecutionAdmission executionAdmission,
    IExecutionScopeAccessor executionScopeAccessor,
    IClientRegistry clientRegistry,
    IReviewJobExecutionStore jobs,
    ILogger<ReviewExecutionScopes> logger)
{
    /// <summary>
    ///     Creates the budget scope and the execution scope of <paramref name="job" /> without entering them. The caller
    ///     enters them with <see cref="ReviewJobScopes.Enter" />, and disposing the returned handle closes them.
    /// </summary>
    /// <remarks>
    ///     Both scopes are AsyncLocal values. An async method restores the execution context of its caller when it
    ///     returns, so a scope entered in this method would be gone again when the caller resumes.
    /// </remarks>
    public async Task<ReviewJobScopes> CreateAsync(ReviewJob job, CancellationToken ct)
    {
        var budget = await this.TryCreateBudgetScopeAsync(job, ct);
        var execution = await this.TryCreateExecutionScopeAsync(job, ct);
        return new ReviewJobScopes(budget, budgetScopeAccessor, execution, executionScopeAccessor);
    }

    /// <summary>
    ///     Finalises the job as budget-exceeded when its budget scope tripped a hard cap, and returns whether it did.
    /// </summary>
    public async Task<bool> TryEndOnTrippedBudgetAsync(ReviewJob job, ReviewJobScopes scopes, CancellationToken ct)
    {
        if (scopes.Budget?.TrippedBreach is not { } breach)
        {
            return false;
        }

        await this.EndOnBudgetAsync(job, breach, ct);
        return true;
    }

    /// <summary>
    ///     Finalises the job as budget-exceeded. A null <paramref name="breach" /> means the refusal reached
    ///     this replica without naming a cap, and the job then records that a budget stopped it with no scope,
    ///     threshold or spend beside it.
    /// </summary>
    public async Task EndOnBudgetAsync(ReviewJob job, BudgetBreach? breach, CancellationToken ct)
    {
        LogBudgetHardCapReached(logger, job.Id, breach?.Scope, breach?.ThresholdUsd, breach?.SpentUsd);
        await jobs.SetBudgetExceededAsync(
            job.Id,
            breach?.Scope,
            breach?.CapKind ?? BudgetCapKind.Hard,
            breach?.ThresholdUsd,
            breach?.SpentUsd,
            ct);

        if (breach is null)
        {
            // No event for a cap nothing here read. An event row names a scope, a threshold and a spend, and
            // inventing the three would report a cap the client never configured. The replica that refused
            // enforces the cap it holds and records the event for it.
            return;
        }

        await this.PublishBudgetEventAsync(job, breach, ct);
    }

    /// <summary>
    ///     Publishes the soft-cap event of a completed run that stopped scanning at the per-increment soft cap. A job
    ///     that a hard cap ended publishes its event in <see cref="EndOnBudgetAsync" />, so at most one event is
    ///     published per job.
    /// </summary>
    public async Task PublishIncrementSoftCapEventAsync(ReviewJob job, ReviewJobScopes scopes, CancellationToken ct)
    {
        if (scopes.Budget?.IncrementSoftCapBreach is { } incrementSoftCapBreach)
        {
            await this.PublishBudgetEventAsync(job, incrementSoftCapBreach, ct);
        }
    }

    private async Task<BudgetScope?> TryCreateBudgetScopeAsync(ReviewJob job, CancellationToken ct)
    {
        var caps = await budgetCapsProvider.GetCapsAsync(job.ClientId, ct);
        if (!caps.AnyConfigured)
        {
            return null;
        }

        var baseline = await spendAccumulator.GetBaselineAsync(
            ReviewSpendSubject.For(job),
            DateOnly.FromDateTime(DateTime.UtcNow),
            ct);
        return new BudgetScope(caps, baseline);
    }

    // Only an installation with a registered execution authority opens an execution scope.
    private async Task<ExecutionScope?> TryCreateExecutionScopeAsync(ReviewJob job, CancellationToken ct)
    {
        if (!executionAdmission.IsActive)
        {
            return null;
        }

        var tenantId = await clientRegistry.GetTenantIdAsync(job.ClientId, ct);
        return tenantId is { } tenant
            ? new ExecutionScope(new ExecutionIdentity(ExecutionKind.Review, job.Id, job.RetryCount + 1), tenant, job.ClientId)
            : null;
    }

    // Publishes a budget event for a reached cap, for a downstream alerting capability. Never throws.
    private async Task PublishBudgetEventAsync(ReviewJob job, BudgetBreach breach, CancellationToken ct)
    {
        await budgetEventPublisher.PublishAsync(
            BudgetEventNotification.FromBreach(breach, job.ClientId, job.Id, job.PullRequestId, job.IterationId),
            ct);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review job {JobId} reached the {Scope} hard budget cap of {ThresholdUsd} USD (spent {SpentUsd} USD) — stopping and marking budget-exceeded")]
    private static partial void LogBudgetHardCapReached(ILogger logger, Guid jobId, BudgetScopeKind? scope, decimal? thresholdUsd, decimal? spentUsd);
}

/// <summary>
///     The budget scope and the execution scope of a review job, as <see cref="ReviewExecutionScopes" /> created them.
///     <see cref="Enter" /> opens the budget scope and then the execution scope for the calling method, and disposing it
///     closes the execution scope and then the budget scope.
/// </summary>
public sealed class ReviewJobScopes : IDisposable
{
    private readonly IBudgetScopeAccessor budgetAccessor;
    private readonly IExecutionScopeAccessor executionAccessor;
    private IDisposable? budgetHandle;
    private IDisposable? executionHandle;
    private bool entered;

    internal ReviewJobScopes(
        BudgetScope? budget,
        IBudgetScopeAccessor budgetAccessor,
        ExecutionScope? execution,
        IExecutionScopeAccessor executionAccessor)
    {
        this.Budget = budget;
        this.budgetAccessor = budgetAccessor;
        this.Execution = execution;
        this.executionAccessor = executionAccessor;
    }

    /// <summary>The budget scope of the job, or null when the client configured no cap.</summary>
    public BudgetScope? Budget { get; }

    /// <summary>The execution scope of the job, or null when no execution authority is registered.</summary>
    public ExecutionScope? Execution { get; }

    /// <summary>Whether the execution authority stopped the job.</summary>
    public bool StopRequested => this.Execution?.StopRequested == true;

    /// <summary>The message of the stop, or an empty string.</summary>
    public string StopMessage => this.Execution?.StopMessage ?? string.Empty;

    /// <summary>
    ///     Opens the budget scope and then the execution scope in the execution context of the caller. If the execution
    ///     scope cannot be opened, the budget scope is closed again before the exception propagates.
    /// </summary>
    /// <remarks>
    ///     The method is synchronous because both scopes are AsyncLocal values: a value set in a synchronous method stays
    ///     set for the method that called it, and a value set in an async method does not.
    /// </remarks>
    public void Enter()
    {
        if (this.entered)
        {
            throw new InvalidOperationException("The scopes of the review job are already entered.");
        }

        this.entered = true;
        this.budgetHandle = this.Budget is null ? null : this.budgetAccessor.BeginScope(this.Budget);

        try
        {
            this.executionHandle = this.Execution is null ? null : this.executionAccessor.BeginScope(this.Execution);
        }
        catch
        {
            this.budgetHandle?.Dispose();
            this.budgetHandle = null;
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this.executionHandle?.Dispose();
        this.executionHandle = null;
        this.budgetHandle?.Dispose();
        this.budgetHandle = null;
    }
}
