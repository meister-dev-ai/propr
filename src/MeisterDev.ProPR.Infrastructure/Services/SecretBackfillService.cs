// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Services;

/// <summary>Rewrites legacy plaintext secret rows into protected-at-rest values.</summary>
public sealed class SecretBackfillService(
    MeisterProPRDbContext dbContext,
    ISecretProtectionCodec secretProtectionCodec)
{
    private const string AiConnectionPurpose = "AiConnectionApiKey";

    public async Task BackfillAsync(CancellationToken ct = default)
    {
        var changesMade = false;

        var aiConnectionProfiles = await dbContext.AiConnectionProfiles
            .Where(profile => !string.IsNullOrWhiteSpace(profile.ProtectedSecret))
            .ToListAsync(ct);

        foreach (var profile in aiConnectionProfiles)
        {
            if (profile.ProtectedSecret is null || secretProtectionCodec.IsProtected(profile.ProtectedSecret))
            {
                continue;
            }

            profile.ProtectedSecret = secretProtectionCodec.Protect(profile.ProtectedSecret, AiConnectionPurpose);
            changesMade = true;
        }

        var aiConnections = await dbContext.AiConnections
            .Where(connection => !string.IsNullOrWhiteSpace(connection.ApiKey))
            .ToListAsync(ct);

        foreach (var connection in aiConnections)
        {
            if (connection.ApiKey is null || secretProtectionCodec.IsProtected(connection.ApiKey))
            {
                continue;
            }

            connection.ApiKey = secretProtectionCodec.Protect(connection.ApiKey, AiConnectionPurpose);
            changesMade = true;
        }

        if (changesMade)
        {
            await dbContext.SaveChangesAsync(ct);
        }
    }
}
