// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Drivers;
using MeisterDev.ProPR.Application.Features.Clients.Contracts;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TheoryAttribute = Xunit.SkippableTheoryAttribute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories;

[Collection("PostgresIntegration1")]
public sealed class ClientConfigurationCopyPostgresTests(PostgresContainerFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingCustomTagRollsBackEarlierCopyWork(bool retiredOnDestination)
    {
        fixture.SkipIfUnavailable();
        var options = new DbContextOptionsBuilder<MeisterProPRDbContext>()
            .UseNpgsql(fixture.ConnectionString, npgsql => npgsql.UseVector()).Options;
        await using var db = new MeisterProPRDbContext(options);
        var now = DateTimeOffset.UtcNow;
        var source = new ClientRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantCatalog.SystemTenantId, DisplayName = "Copy source",
            CreatedAt = now, CustomSystemMessage = "Source review instructions", CodeInsightsCollectionEnabled = true,
        };
        var target = new ClientRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantCatalog.SystemTenantId, DisplayName = "Copy destination", CreatedAt = now,
        };
        var connection = new ClientScmConnectionRecord
        {
            Id = Guid.NewGuid(), ClientId = source.Id, DisplayName = "Copy SCM", HostBaseUrl = "https://git.example.test",
            EncryptedSecretMaterial = "protected-scm-key", CreatedAt = now, UpdatedAt = now,
        };
        var originalDefinition = retiredOnDestination ? "Source definition" : "Destination definition";
        var targetTag = new CodeInsightCustomTag
        {
            Id = Guid.NewGuid(), ClientId = target.Id, Slug = "dependency-review", DisplayName = "Dependency review",
            Definition = originalDefinition, RetiredAt = retiredOnDestination ? now : null,
            CreatedAt = now, UpdatedAt = now,
        };
        db.Clients.AddRange(source, target);
        db.ClientScmConnections.Add(connection);
        db.CodeInsightCustomTags.AddRange(
            targetTag, new CodeInsightCustomTag
            {
                Id = Guid.NewGuid(), ClientId = source.Id, Slug = targetTag.Slug, DisplayName = targetTag.DisplayName,
                Definition = "Source definition", CreatedAt = now, UpdatedAt = now,
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        try
        {
            var licensing = Substitute.For<ILicensingCapabilityService>();
            licensing.IsEnabledAsync(PremiumCapabilityKey.MultiTenancy, Arg.Any<CancellationToken>()).Returns(new ValueTask<bool>(true));
            var copy = new ClientConfigurationCopyService(
                db, Substitute.For<IAiProviderDriverRegistry>(), Substitute.For<ITenantProviderPolicyProvider>(),
                licensing, TimeProvider.System, NullLogger<ClientConfigurationCopyService>.Instance);
            var outcome = await copy.CopyAsync(
                target.Id,
                new ClientConfigurationCopyRequest(
                    source.Id, ClientSettings: true, CodeInsightsSettings: true,
                    ScmConnections: true, ScmConnectionIds: [connection.Id]),
                new ClientConfigurationCopyAccess(true, [], [], null),
                CancellationToken.None);

            Assert.Equal(ClientConfigurationCopyError.Conflict, outcome.Error);
            db.ChangeTracker.Clear();
            var persisted = await db.Clients.SingleAsync(row => row.Id == target.Id);
            Assert.Equal(0, persisted.AiRoutingRevision);
            Assert.Null(persisted.CustomSystemMessage);
            Assert.False(persisted.CodeInsightsCollectionEnabled);
            Assert.False(await db.ClientScmConnections.AnyAsync(row => row.ClientId == target.Id));
            var tag = await db.CodeInsightCustomTags.SingleAsync(row => row.ClientId == target.Id);
            Assert.Equal(targetTag.Id, tag.Id);
            Assert.Equal(originalDefinition, tag.Definition);
            Assert.Equal(!retiredOnDestination, tag.IsActive);
        }
        finally
        {
            await db.Clients.Where(row => row.Id == source.Id || row.Id == target.Id).ExecuteDeleteAsync();
        }
    }
}
