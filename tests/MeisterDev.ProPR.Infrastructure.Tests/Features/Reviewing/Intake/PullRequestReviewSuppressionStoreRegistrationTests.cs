// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Intake.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;
using MeisterDev.ProPR.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Intake;

/// <summary>
///     The suppression store that the Reviewing.Intake registration selects. The PostgreSQL store writes PostgreSQL
///     statements, so a host selects it only when its context factory uses the Npgsql provider.
/// </summary>
public sealed class PullRequestReviewSuppressionStoreRegistrationTests
{
    [Fact]
    public void AContextFactoryWithTheNpgsqlProvider_SelectsThePostgreSqlStore()
    {
        // The connection string points to no server: selecting the store creates a context and opens no connection.
        using var provider =
            Build(options => options.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none", npgsql => npgsql.UseVector()));
        using var scope = provider.CreateScope();

        Assert.IsType<PullRequestReviewSuppressionStore>(scope.ServiceProvider.GetRequiredService<IPullRequestReviewSuppressionStore>());
    }

    [Fact]
    public void AContextFactoryWithTheEfInMemoryProvider_SelectsTheInMemoryStore()
    {
        using var provider = Build(options => options.UseInMemoryDatabase($"suppressions-{Guid.NewGuid():N}"));
        using var scope = provider.CreateScope();

        Assert.IsType<InMemoryPullRequestReviewSuppressionStore>(scope.ServiceProvider.GetRequiredService<IPullRequestReviewSuppressionStore>());
    }

    [Fact]
    public void AHostWithoutAContextFactory_SelectsTheInMemoryStore()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IJobRepository>());
        services.AddReviewingIntake();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<InMemoryPullRequestReviewSuppressionStore>(scope.ServiceProvider.GetRequiredService<IPullRequestReviewSuppressionStore>());
    }

    private static ServiceProvider Build(Action<DbContextOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IJobRepository>());
        services.AddDbContextFactory<MeisterProPRDbContext>(configure);
        services.AddReviewingIntake();
        return services.BuildServiceProvider();
    }
}
