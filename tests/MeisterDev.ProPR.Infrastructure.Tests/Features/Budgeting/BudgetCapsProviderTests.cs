// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Budgeting;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using FactAttribute = Xunit.SkippableFactAttribute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Budgeting;

/// <summary>
///     Integration tests for <see cref="BudgetCapsProvider" /> against a real PostgreSQL instance, covering the
///     configured caps, that enforcement of them does not depend on the Budgeting capability, and the manual-reset
///     allowance folded into the monthly caps.
/// </summary>
[Collection("PostgresIntegration4")]
public sealed class BudgetCapsProviderTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    /// <summary>
    ///     A fixed "now" shared by the provider and the fixtures, so a run that straddles a UTC month boundary
    ///     cannot flip which period a reset belongs to.
    /// </summary>
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 9, 14, 0, TimeSpan.Zero);

    private Guid _clientId;
    private Guid _tenantId;
    private MeisterProPRDbContext _dbContext = null!;
    private TestDbContextFactory _factory = null!;
    private BudgetSpendResetRepository _resetRepository = null!;

    public async Task InitializeAsync()
    {
        fixture.SkipIfUnavailable();

        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, o => o.UseVector())
            .Options;
        this._dbContext = new MeisterProPRDbContext(options);
        this._factory = new TestDbContextFactory(options);
        this._resetRepository = new BudgetSpendResetRepository(this._factory);

        this._tenantId = Guid.NewGuid();
        this._dbContext.Tenants.Add(
            new TenantRecord
            {
                Id = this._tenantId,
                Slug = $"budget-caps-{this._tenantId:N}",
                DisplayName = "Budget Caps Test Tenant",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                MonthlyBudgetSoftCapUsd = 700m,
                MonthlyBudgetHardCapUsd = 900m,
            });

        this._clientId = Guid.NewGuid();
        this._dbContext.Clients.Add(
            new ClientRecord
            {
                Id = this._clientId,
                TenantId = this._tenantId,
                DisplayName = "Budget Caps Test Client",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                MonthlyBudgetHardCapUsd = 100m,
            });
        await this._dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (this._dbContext is null)
        {
            return;
        }

        await this._dbContext.BudgetSpendResets.Where(r => r.ClientId == this._clientId).ExecuteDeleteAsync();
        await this._dbContext.Clients.Where(c => c.Id == this._clientId).ExecuteDeleteAsync();
        await this._dbContext.Tenants.Where(t => t.Id == this._tenantId).ExecuteDeleteAsync();
        await this._dbContext.DisposeAsync();
    }

    [Fact]
    public async Task GetCapsAsync_ReturnsTheConfiguredCaps()
    {
        var provider = this.CreateProvider();

        var caps = await provider.GetCapsAsync(this._clientId);

        Assert.True(caps.AnyConfigured);
        Assert.Equal(100m, caps.MonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetCapsAsync_ReturnsTheConfiguredCaps_WhenTheBudgetingCapabilityIsUnavailable()
    {
        // Caps configured while the installation was licensed keep blocking spend after the license expired
        // past its grace window. The provider is resolved from a container that holds a licensing service
        // reporting Budgeting unavailable, so a capability check re-entering the constructor would surface
        // here as no caps.
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<bool>(false));
        licensing.GetCapabilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new CapabilitySnapshot(
                        PremiumCapabilityKey.Budgeting,
                        "Budgeting",
                        RequiresCommercial: true,
                        OverrideState: PremiumCapabilityOverrideState.Default,
                        IsAvailable: false,
                        Message: "Budgeting requires a commercial license.",
                        Reason: PremiumCapabilityUnavailableReason.Reverted)));

        await using var services = new ServiceCollection()
            .AddSingleton(licensing)
            .AddSingleton<IDbContextFactory<MeisterProPRDbContext>>(this._factory)
            .AddSingleton<IBudgetSpendResetRepository>(this._resetRepository)
            .AddSingleton<TimeProvider>(new FixedTimeProvider(Now))
            .AddScoped<IBudgetCapsProvider, BudgetCapsProvider>()
            .BuildServiceProvider();

        var caps = await services.GetRequiredService<IBudgetCapsProvider>().GetCapsAsync(this._clientId);

        Assert.True(caps.AnyConfigured);
        Assert.Equal(100m, caps.MonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetCapsAsync_ReturnsTheCapsOfTheTenantTheClientBelongsTo()
    {
        var provider = this.CreateProvider();

        var caps = await provider.GetCapsAsync(this._clientId);

        Assert.Equal(700m, caps.TenantMonthlySoftCapUsd);
        Assert.Equal(900m, caps.TenantMonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetCapsAsync_LeavesTheTenantCapsOutOfTheManualResetAllowance()
    {
        // A manual reset tops up the client's monthly caps. The tenant ceiling is raised by changing it, so the
        // allowance must not move it.
        await this.GrantResetAsync(Now.UtcDateTime, topUpHardUsd: 100m);
        var provider = this.CreateProvider();

        var caps = await provider.GetCapsAsync(this._clientId);

        // The client cap absorbed the allowance, the tenant cap stayed where it was configured.
        Assert.Equal(200m, caps.MonthlyHardCapUsd);
        Assert.Equal(900m, caps.TenantMonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetCapsAsync_AddsTheAllowanceGrantedByAResetInTheCurrentPeriod()
    {
        await this.GrantResetAsync(Now.UtcDateTime, topUpHardUsd: 100m);
        var provider = this.CreateProvider();

        var caps = await provider.GetCapsAsync(this._clientId);

        Assert.Equal(200m, caps.MonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetCapsAsync_IgnoresAnAllowanceGrantedInAnotherPeriod()
    {
        await this.GrantResetAsync(Now.UtcDateTime.AddMonths(-1), topUpHardUsd: 100m);
        var provider = this.CreateProvider();

        var caps = await provider.GetCapsAsync(this._clientId);

        Assert.Equal(100m, caps.MonthlyHardCapUsd);
    }

    [Fact]
    public async Task GetConfiguredCapsAsync_ExcludesAnyGrantedAllowance()
    {
        await this.GrantResetAsync(Now.UtcDateTime, topUpHardUsd: 100m);
        var provider = this.CreateProvider();

        var caps = await provider.GetConfiguredCapsAsync(this._clientId);

        Assert.Equal(100m, caps.MonthlyHardCapUsd);
    }

    private BudgetCapsProvider CreateProvider() =>
        new(this._factory, this._resetRepository, new FixedTimeProvider(Now));

    private async Task GrantResetAsync(DateTime performedAt, decimal topUpHardUsd)
    {
        var utc = performedAt.ToUniversalTime();
        await this._resetRepository.AddAsync(
            new BudgetSpendReset
            {
                Id = Guid.NewGuid(),
                ClientId = this._clientId,
                PeriodStart = new DateOnly(utc.Year, utc.Month, 1),
                TopUpHardCapUsd = topUpHardUsd,
                EffectiveHardCapBeforeUsd = 100m,
                EffectiveHardCapAfterUsd = 100m + topUpHardUsd,
                PerformedAt = utc,
            },
            CancellationToken.None);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
