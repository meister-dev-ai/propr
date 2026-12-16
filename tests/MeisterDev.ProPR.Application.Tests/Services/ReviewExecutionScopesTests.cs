// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Extensibility.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace MeisterDev.ProPR.Application.Tests.Services;

public sealed class ReviewExecutionScopesTests
{
    private static readonly ReviewSpendBaseline NoSpend =
        new(ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None, ReviewScopeSpend.None);

    private readonly IBudgetCapsProvider caps = Substitute.For<IBudgetCapsProvider>();
    private readonly IReviewSpendAccumulator spend = Substitute.For<IReviewSpendAccumulator>();
    private readonly IBudgetScopeAccessor budgetScopes = Substitute.For<IBudgetScopeAccessor>();
    private readonly IBudgetEventPublisher budgetEvents = Substitute.For<IBudgetEventPublisher>();
    private readonly IExecutionAdmission admission = Substitute.For<IExecutionAdmission>();
    private readonly IExecutionScopeAccessor executionScopes = Substitute.For<IExecutionScopeAccessor>();
    private readonly IClientRegistry clients = Substitute.For<IClientRegistry>();
    private readonly IReviewJobExecutionStore jobs = Substitute.For<IReviewJobExecutionStore>();
    private readonly ReviewJob job = new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "proj", "repo", 7, 3);
    private readonly List<string> lifecycle = [];

    public ReviewExecutionScopesTests()
    {
        this.caps.GetCapsAsync(default, default).ReturnsForAnyArgs(BudgetCaps.None);
        this.spend.GetBaselineAsync(default!, default, default).ReturnsForAnyArgs(NoSpend);
        this.budgetScopes.BeginScope(Arg.Any<BudgetScope>()).Returns(_ => this.Handle("budget"));
        this.executionScopes.BeginScope(Arg.Any<ExecutionScope>()).Returns(_ => this.Handle("execution"));
    }

    [Fact]
    public async Task WithoutCapsAndWithoutAnExecutionAuthorityNoScopeIsOpened()
    {
        var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        using (scopes)
        {
            scopes.Enter();
            Assert.Null(scopes.Budget);
            Assert.Null(scopes.Execution);
            Assert.False(scopes.StopRequested);
            Assert.Equal(string.Empty, scopes.StopMessage);
        }

        await this.spend.DidNotReceiveWithAnyArgs().GetBaselineAsync(default!, default, default);
        await this.clients.DidNotReceiveWithAnyArgs().GetTenantIdAsync(default, default);
        Assert.Empty(this.lifecycle);
    }

    [Fact]
    public async Task OpensTheBudgetScopeAndThenTheExecutionScopeAndClosesThemInReverse()
    {
        var tenant = Guid.NewGuid();
        this.job.RetryCount = 2;
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        this.admission.IsActive.Returns(true);
        this.clients.GetTenantIdAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(tenant);

        var dayBefore = DateOnly.FromDateTime(DateTime.UtcNow);
        var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        var dayAfter = DateOnly.FromDateTime(DateTime.UtcNow);
        using (scopes)
        {
            Assert.Empty(this.lifecycle);
            scopes.Enter();
            Assert.NotNull(scopes.Budget);
            Assert.Equal(5m, scopes.Budget.Caps.IncrementHardCapUsd);
            Assert.Same(NoSpend, scopes.Budget.Baseline);
            Assert.NotNull(scopes.Execution);
            Assert.Equal(new ExecutionIdentity(ExecutionKind.Review, this.job.Id, 3), scopes.Execution.Identity);
            Assert.Equal(tenant, scopes.Execution.TenantId);
            Assert.Equal(this.job.ClientId, scopes.Execution.ClientId);
            Assert.Equal(["open budget", "open execution"], this.lifecycle);
        }

        Assert.Equal(["open budget", "open execution", "close execution", "close budget"], this.lifecycle);
        // The service reads the UTC date itself. A run across midnight sees one of the two dates around the call.
        await this.spend.Received(1).GetBaselineAsync(
            Arg.Is<ReviewSpendSubject>(subject => subject == ReviewSpendSubject.For(this.job)),
            Arg.Is<DateOnly>(day => day == dayBefore || day == dayAfter),
            Arg.Any<CancellationToken>());
    }

    // Both accessors keep their scope in an AsyncLocal value. The scopes are entered in the test method itself, the way
    // the orchestrator enters them, so the assertions read the values the calling method sees.
    [Fact]
    public async Task TheCallerRunsInBothScopesUntilItClosesThem()
    {
        var budgetAccessor = new BudgetScopeAccessor();
        var executionAccessor = new ExecutionScopeAccessor();
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        this.admission.IsActive.Returns(true);
        this.clients.GetTenantIdAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var scopes = await this.Scopes(budgetAccessor, executionAccessor).CreateAsync(this.job, CancellationToken.None);
        scopes.Enter();

        Assert.NotNull(scopes.Budget);
        Assert.Same(scopes.Budget, budgetAccessor.Current);
        Assert.NotNull(scopes.Execution);
        Assert.Same(scopes.Execution, executionAccessor.Current);

        scopes.Dispose();

        Assert.Null(budgetAccessor.Current);
        Assert.Null(executionAccessor.Current);
    }

    [Fact]
    public async Task AClientWithoutATenantHasNoExecutionScope()
    {
        this.admission.IsActive.Returns(true);
        this.clients.GetTenantIdAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns((Guid?)null);

        using var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        scopes.Enter();

        Assert.Null(scopes.Execution);
        this.executionScopes.DidNotReceiveWithAnyArgs().BeginScope(default!);
    }

    [Fact]
    public async Task AFailedTenantLookupOpensNoScope()
    {
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        this.admission.IsActive.Returns(true);
        this.clients.GetTenantIdAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("registry down"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => this.Scopes().CreateAsync(this.job, CancellationToken.None));

        Assert.Empty(this.lifecycle);
    }

    [Fact]
    public async Task AFailureToOpenTheExecutionScopeClosesTheBudgetScope()
    {
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        this.admission.IsActive.Returns(true);
        this.clients.GetTenantIdAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        this.executionScopes.BeginScope(Arg.Any<ExecutionScope>()).Throws(new InvalidOperationException("accessor refused"));
        var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);

        Assert.Throws<InvalidOperationException>(scopes.Enter);
        Assert.Equal(["open budget", "close budget"], this.lifecycle);

        scopes.Dispose();
        Assert.Equal(["open budget", "close budget"], this.lifecycle);
    }

    [Fact]
    public async Task ScopesAreEnteredOnce()
    {
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        using var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        scopes.Enter();

        Assert.Throws<InvalidOperationException>(scopes.Enter);
        Assert.Equal(["open budget"], this.lifecycle);
    }

    [Fact]
    public async Task EndingOnARefusalWithoutABreachRecordsAHardCapAndPublishesNoEvent()
    {
        await this.Scopes().EndOnBudgetAsync(this.job, null, CancellationToken.None);

        await this.jobs.Received(1).SetBudgetExceededAsync(this.job.Id, null, BudgetCapKind.Hard, null, null, Arg.Any<CancellationToken>());
        await this.budgetEvents.DidNotReceiveWithAnyArgs().PublishAsync(default!, default);
    }

    [Fact]
    public async Task EndingOnABreachRecordsItAndPublishesItsEvent()
    {
        var breach = new BudgetBreach(BudgetScopeKind.PullRequest, BudgetCapKind.Hard, 10m, 12m);

        await this.Scopes().EndOnBudgetAsync(this.job, breach, CancellationToken.None);

        await this.jobs.Received(1).SetBudgetExceededAsync(
            this.job.Id, BudgetScopeKind.PullRequest, BudgetCapKind.Hard, 10m, 12m, Arg.Any<CancellationToken>());
        await this.budgetEvents.Received(1).PublishAsync(
            BudgetEventNotification.FromBreach(breach, this.job.ClientId, this.job.Id, this.job.PullRequestId, this.job.IterationId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AJobWhoseBudgetDidNotTripIsNotEnded()
    {
        using var withoutBudget = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 5m));
        using var untripped = await this.Scopes().CreateAsync(this.job, CancellationToken.None);

        Assert.False(await this.Scopes().TryEndOnTrippedBudgetAsync(this.job, withoutBudget, CancellationToken.None));
        Assert.False(await this.Scopes().TryEndOnTrippedBudgetAsync(this.job, untripped, CancellationToken.None));
        await this.Scopes().PublishIncrementSoftCapEventAsync(this.job, untripped, CancellationToken.None);
        await this.Scopes().PublishIncrementSoftCapEventAsync(this.job, withoutBudget, CancellationToken.None);

        await this.jobs.DidNotReceiveWithAnyArgs().SetBudgetExceededAsync(default, default, default, default, default, default);
        await this.budgetEvents.DidNotReceiveWithAnyArgs().PublishAsync(default!, default);
    }

    [Fact]
    public async Task AJobWhoseBudgetTrippedIsEndedWithTheTrippedBreach()
    {
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, null, 1m));
        using var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        scopes.Budget!.RecordCall(2m);
        Assert.Throws<BudgetHardCapReachedException>(scopes.Budget.ThrowIfHardCapReached);

        Assert.True(await this.Scopes().TryEndOnTrippedBudgetAsync(this.job, scopes, CancellationToken.None));

        await this.jobs.Received(1).SetBudgetExceededAsync(this.job.Id, BudgetScopeKind.Increment, BudgetCapKind.Hard, 1m, 2m, Arg.Any<CancellationToken>());
        await this.budgetEvents.ReceivedWithAnyArgs(1).PublishAsync(default!, default);
    }

    [Fact]
    public async Task AReachedIncrementSoftCapPublishesItsEvent()
    {
        this.caps.GetCapsAsync(this.job.ClientId, Arg.Any<CancellationToken>()).Returns(new BudgetCaps(null, null, null, null, 1m, null));
        using var scopes = await this.Scopes().CreateAsync(this.job, CancellationToken.None);
        scopes.Budget!.RecordCall(2m);
        Assert.True(scopes.Budget.IsIncrementSoftCapReached());

        await this.Scopes().PublishIncrementSoftCapEventAsync(this.job, scopes, CancellationToken.None);

        await this.budgetEvents.Received(1).PublishAsync(
            Arg.Is<BudgetEventNotification>(notification =>
                notification.Scope == BudgetScopeKind.Increment && notification.JobId == this.job.Id && notification.ThresholdUsd == 1m),
            Arg.Any<CancellationToken>());
    }

    private IDisposable Handle(string name)
    {
        this.lifecycle.Add("open " + name);
        var handle = Substitute.For<IDisposable>();
        handle.When(h => h.Dispose()).Do(_ => this.lifecycle.Add("close " + name));
        return handle;
    }

    private ReviewExecutionScopes Scopes(IBudgetScopeAccessor? budgetAccessor = null, IExecutionScopeAccessor? executionAccessor = null)
    {
        return new ReviewExecutionScopes(
            this.caps,
            this.spend,
            budgetAccessor ?? this.budgetScopes,
            this.budgetEvents,
            this.admission,
            executionAccessor ?? this.executionScopes,
            this.clients,
            this.jobs,
            NullLogger<ReviewExecutionScopes>.Instance);
    }
}
