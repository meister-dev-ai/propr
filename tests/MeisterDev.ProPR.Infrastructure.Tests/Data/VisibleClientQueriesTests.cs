// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;

namespace MeisterDev.ProPR.Infrastructure.Tests.Data;

public sealed class VisibleClientQueriesTests
{
    private static readonly Guid CustomerTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void WithMultiTenancy_EveryClientIsVisible()
    {
        Assert.True(VisibleClientQueries.IsClientVisible(CustomerTenant, true));
        Assert.True(VisibleClientQueries.IsClientVisible(SystemTenant.Id, true));
        Assert.True(VisibleClientQueries.IsClientVisible(Guid.Empty, true));
    }

    [Fact]
    public void WithoutMultiTenancy_OnlyClientsOfTheSystemTenantAndClientsWithoutTenantAreVisible()
    {
        Assert.True(VisibleClientQueries.IsClientVisible(SystemTenant.Id, false));
        Assert.True(VisibleClientQueries.IsClientVisible(Guid.Empty, false));
        Assert.False(VisibleClientQueries.IsClientVisible(CustomerTenant, false));
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 2)]
    public void VisibleClients_NarrowsTheQueryByTheSameRule(bool multiTenancyAvailable, int expected)
    {
        var clients = new[]
        {
            new ClientRecord { Id = Guid.NewGuid(), TenantId = SystemTenant.Id },
            new ClientRecord { Id = Guid.NewGuid(), TenantId = Guid.Empty },
            new ClientRecord { Id = Guid.NewGuid(), TenantId = CustomerTenant },
        }.AsQueryable();

        var visible = VisibleClientQueries.VisibleClients(clients, multiTenancyAvailable).ToList();

        Assert.Equal(expected, visible.Count);
        Assert.All(visible, client => Assert.True(VisibleClientQueries.IsClientVisible(client.TenantId, multiTenancyAvailable)));
    }
}
