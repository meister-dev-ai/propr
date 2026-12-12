// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements license key functionality. License logic may not be moved, changed, disabled or circumvented.

using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MeisterDev.ProPR.Infrastructure.Features.Licensing.Persistence;

/// <summary>EF Core-backed installation licensing policy store.</summary>
public sealed class LicensingPolicyRepository(
    MeisterProPRDbContext dbContext,
    IPremiumCapabilityCatalog capabilityCatalog) : ILicensingPolicyStore
{
    private const int SingletonPolicyId = 1;
    private const string PostgresProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    public async Task<InstallationLicensingPolicy> GetAsync(CancellationToken cancellationToken = default)
    {
        await this.EnsureSeededAsync(cancellationToken);

        var editionRecord = await dbContext.InstallationEditions
            .AsNoTracking()
            .SingleAsync(record => record.Id == SingletonPolicyId, cancellationToken);
        var overrides = await dbContext.PremiumCapabilityOverrides
            .AsNoTracking()
            .ToDictionaryAsync(
                record => record.CapabilityKey,
                record => record.OverrideState,
                StringComparer.OrdinalIgnoreCase,
                cancellationToken);

        return ToPolicy(editionRecord, overrides);
    }

    public async Task<InstallationLicensingPolicy> UpdateAsync(
        IReadOnlyCollection<CapabilityOverrideMutation> capabilityOverrides,
        Guid? actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capabilityOverrides);

        await this.EnsureSeededAsync(cancellationToken);

        var editionRecord = await dbContext.InstallationEditions
            .SingleAsync(record => record.Id == SingletonPolicyId, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        // The row is stamped with who last changed the installation's capability policy. Its edition and
        // activation columns are left as they are: what the installation is entitled to comes from the license
        // it has activated, which this write path has no part in.
        editionRecord.UpdatedAt = now;
        editionRecord.UpdatedByUserId = actorUserId;

        foreach (var overrideMutation in capabilityOverrides)
        {
            if (capabilityCatalog.Get(overrideMutation.Key) is null)
            {
                throw new KeyNotFoundException($"Unknown premium capability '{overrideMutation.Key}'.");
            }

            var existingRecord = await dbContext.PremiumCapabilityOverrides
                .FirstOrDefaultAsync(
                    record => record.CapabilityKey == overrideMutation.Key,
                    cancellationToken);

            if (overrideMutation.OverrideState == PremiumCapabilityOverrideState.Default)
            {
                if (existingRecord is not null)
                {
                    dbContext.PremiumCapabilityOverrides.Remove(existingRecord);
                }

                continue;
            }

            if (existingRecord is null)
            {
                dbContext.PremiumCapabilityOverrides.Add(
                    new PremiumCapabilityOverrideRecord
                    {
                        CapabilityKey = overrideMutation.Key,
                        OverrideState = overrideMutation.OverrideState,
                        UpdatedAt = now,
                        UpdatedByUserId = actorUserId,
                    });
                continue;
            }

            existingRecord.OverrideState = overrideMutation.OverrideState;
            existingRecord.UpdatedAt = now;
            existingRecord.UpdatedByUserId = actorUserId;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return await this.GetAsync(cancellationToken);
    }

    private async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        if (string.Equals(dbContext.Database.ProviderName, PostgresProviderName, StringComparison.Ordinal))
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO installation_edition (id, edition, updated_at)
                 VALUES ({SingletonPolicyId}, {(int)InstallationEdition.Community}, {DateTimeOffset.UtcNow})
                 ON CONFLICT (id) DO NOTHING
                 """,
                cancellationToken);
            return;
        }

        if (await dbContext.InstallationEditions.AnyAsync(cancellationToken))
        {
            return;
        }

        var seededRecord = new InstallationEditionRecord
        {
            Id = SingletonPolicyId,
            Edition = InstallationEdition.Community,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        dbContext.InstallationEditions.Add(seededRecord);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsSingletonPolicyAlreadySeededViolation(ex))
        {
            dbContext.Entry(seededRecord).State = EntityState.Detached;
        }
    }

    private static bool IsSingletonPolicyAlreadySeededViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "PK_installation_edition",
        };
    }

    private static InstallationLicensingPolicy ToPolicy(
        InstallationEditionRecord editionRecord,
        IReadOnlyDictionary<string, PremiumCapabilityOverrideState> overrides)
    {
        return new InstallationLicensingPolicy(
            editionRecord.Edition,
            editionRecord.ActivatedAt,
            editionRecord.ActivatedByUserId,
            editionRecord.UpdatedAt,
            editionRecord.UpdatedByUserId,
            overrides);
    }
}
