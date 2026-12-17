// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.Clients;
using MeisterDev.ProPR.Infrastructure.Features.Providers;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeisterDev.ProPR.Application.Tests.Features.Clients;

public sealed class ClientsModuleTests
{
    [Fact]
    public async Task PatchAsync_WithEmptyCustomSystemMessage_ClearsStoredMessage()
    {
        await using var db = CreateContext();
        var clientId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Tenants.Add(
            new TenantRecord
            {
                Id = tenantId,
                Slug = "test-tenant",
                DisplayName = "Test Tenant",
                IsActive = true,
                LocalLoginEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
        db.Clients.Add(
            new ClientRecord
            {
                Id = clientId,
                TenantId = tenantId,
                DisplayName = "Feature Client",
                IsActive = true,
                CustomSystemMessage = "keep me",
                CreatedAt = now,
            });
        await db.SaveChangesAsync();

        var sut = new ClientAdminService(db, new UnlimitedStockQuotaGate());

        var result = await sut.PatchAsync(clientId, new ClientChangeDto { CustomSystemMessage = string.Empty });

        Assert.NotNull(result);
        Assert.Null(result!.CustomSystemMessage);
        Assert.Null(
            await db.Clients.Where(record => record.Id == clientId)
                .Select(record => record.CustomSystemMessage)
                .SingleAsync());
    }

    [Fact]
    public void AddClientsModule_WithDatabaseConnectionString_RegistersProviderReadinessServices()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["DB_CONNECTION_STRING"] = "Host=localhost;Database=meisterpropr;Username=test;Password=test",
                })
            .Build();

        services.AddDataProtection();
        services.AddProvidersModule(configuration);
        services.AddClientsModule(configuration);

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IProviderReadinessProfileCatalog));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IProviderReadinessEvaluator));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IProviderOperationalStatusService));

        // The catalog requires the provider rules, which the providers module registers.
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IProviderReadinessProfileCatalog>());
    }

    private static MeisterProPRDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseInMemoryDatabase($"ClientsModuleTests_{Guid.NewGuid()}")
            .Options;

        return new MeisterProPRDbContext(options);
    }
}
