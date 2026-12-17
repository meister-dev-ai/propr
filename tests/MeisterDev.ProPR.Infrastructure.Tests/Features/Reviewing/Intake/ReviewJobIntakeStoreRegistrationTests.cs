// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Intake.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Intake;

/// <summary>The store of the review intake that the Reviewing.Intake registration creates for a host with a database.</summary>
public sealed class ReviewJobIntakeStoreRegistrationTests
{
    [Fact]
    public async Task TheRegisteredStore_ComparesRepositoriesWithTheRulesThatTheHostRegistered()
    {
        var policy = Substitute.For<IReviewSourcePolicy>();
        policy.Provider.Returns(ScmProvider.AzureDevOps);
        policy.GetRepositoryIdentityKey(default!, default!, default!, default, default).ReturnsForAnyArgs("same-repository");
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IJobRepository>());
        services.AddDbContext<MeisterProPRDbContext>(options => options.UseInMemoryDatabase("intake-registration"));
        services.AddScmProviderLocalDeclarations();
        services.RemoveAll<IReviewSourcePolicy>();
        services.AddSingleton(policy);
        services.AddReviewingIntake();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewJobIntakeStore>();
        var client = Guid.NewGuid();

        var job = await store.CreatePendingJobAsync(client, Request("native"));

        Assert.Same(job, await store.FindActiveJobAsync(client, Request("alias")));
    }

    private static SubmitReviewJobRequestDto Request(string repository) =>
        new("https://dev.azure.com/org", "project", repository, 42, 1) { Provider = ScmProvider.AzureDevOps };
}
