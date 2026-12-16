// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using TheoryAttribute = Xunit.SkippableTheoryAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Data;

[Collection("PostgresIntegration1")]
public sealed class VisibleClientQueriesPostgresTests(PostgresContainerFixture fixture)
{
    // The foreign key to the tenants refuses a client without a tenant, so the stored rows cover the System tenant and
    // a customer tenant. The transaction is never committed, because the container is shared.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VisibleClients_NarrowsTheStoredClients(bool multiTenancyAvailable)
    {
        fixture.SkipIfUnavailable();
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, npgsql => npgsql.UseVector()).Options;
        await using var db = new MeisterProPRDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = new TenantRecord
        {
            Id = Guid.NewGuid(), Slug = $"visible-{Guid.NewGuid():N}", DisplayName = "Customer", CreatedAt = now, UpdatedAt = now,
        };
        var systemClient = new ClientRecord { Id = Guid.NewGuid(), TenantId = SystemTenant.Id, DisplayName = "System client", CreatedAt = now };
        var customerClient = new ClientRecord { Id = Guid.NewGuid(), TenantId = tenant.Id, DisplayName = "Customer client", CreatedAt = now };
        db.Tenants.Add(tenant);
        db.Clients.AddRange(systemClient, customerClient);
        await db.SaveChangesAsync();
        Guid[] stored = [systemClient.Id, customerClient.Id];

        var visible = await VisibleClientQueries.VisibleClients(db.Clients.AsNoTracking(), multiTenancyAvailable)
            .Where(client => stored.Contains(client.Id))
            .Select(client => client.Id)
            .ToListAsync();

        Guid[] expected = multiTenancyAvailable ? stored : [systemClient.Id];
        Assert.Equal(expected.Order(), visible.Order());
    }
}
