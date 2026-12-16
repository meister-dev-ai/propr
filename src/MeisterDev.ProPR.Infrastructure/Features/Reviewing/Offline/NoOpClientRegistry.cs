// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     Offline placeholder for client-scoped review settings when live provider state is unavailable.
/// </summary>
public sealed class NoOpClientRegistry : IClientRegistry
{
    public Task<ReviewerIdentity?> GetReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        return Task.FromResult<ReviewerIdentity?>(null);
    }

    public Task<ReviewerIdentity?> GetEffectiveReviewerIdentityAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        return Task.FromResult<ReviewerIdentity?>(null);
    }

    public Task<ClientReviewSettings> GetReviewSettingsAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult(ClientReviewSettings.Default);
    }

    public Task<Guid?> GetTenantIdAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<Guid?>(null);
    }
}
