// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Application.Features.Clients.Models;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;

/// <summary>
///     Offline placeholder for client-scoped SCM connections when live providers are out of scope.
/// </summary>
public sealed class NoOpClientScmConnectionRepository : IClientScmConnectionRepository
{
    public Task<IReadOnlyList<ClientScmConnectionDto>> GetOperationalSelectionCandidatesAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ClientScmConnectionDto>>([]);
    }

    public Task<IReadOnlyList<ClientScmConnectionDto>> GetByClientIdAsync(Guid clientId, CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ClientScmConnectionDto>>([]);
    }

    public Task<IReadOnlyList<ClientScmConnectionRetentionDto>> GetAllForRetentionSweepAsync(CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<ClientScmConnectionRetentionDto>>([]);
    }

    public Task<ClientScmConnectionDto?> GetByIdAsync(Guid clientId, Guid connectionId, CancellationToken ct = default)
    {
        return Task.FromResult<ClientScmConnectionDto?>(null);
    }

    public Task<ClientScmConnectionCredentialDto?> GetOperationalConnectionAsync(
        Guid clientId,
        ProviderHostRef host,
        CancellationToken ct = default)
    {
        return Task.FromResult<ClientScmConnectionCredentialDto?>(null);
    }

    public Task<ClientScmConnectionCredentialDto?> GetOperationalConnectionByIdAsync(
        Guid clientId,
        Guid connectionId,
        CancellationToken ct = default)
    {
        return Task.FromResult<ClientScmConnectionCredentialDto?>(null);
    }

    public Task<ClientScmConnectionCredentialDto?> GetConnectionForVerificationAsync(
        Guid clientId,
        Guid connectionId,
        CancellationToken ct = default)
    {
        return Task.FromResult<ClientScmConnectionCredentialDto?>(null);
    }

    public Task<ClientScmConnectionDto?> AddAsync(
        Guid clientId,
        ScmProvider providerFamily,
        string hostBaseUrl,
        ScmAuthenticationKind authenticationKind,
        string? oAuthTenantId,
        string? oAuthClientId,
        string displayName,
        string secret,
        bool isActive,
        ScmApplicationId? appId = null,
        ScmInstallationId? installationId = null,
        string? userName = null,
        bool storeThreads = false,
        bool storeDiffs = false,
        int? retentionDays = null,
        CancellationToken ct = default)
    {
        throw new InvalidOperationException("Client SCM connections are unavailable in offline review-evaluation mode.");
    }

    public Task<ClientScmConnectionDto?> UpdateAsync(
        Guid clientId,
        Guid connectionId,
        string hostBaseUrl,
        ScmAuthenticationKind authenticationKind,
        string? oAuthTenantId,
        string? oAuthClientId,
        string displayName,
        string? secret,
        bool isActive,
        ScmApplicationId? appId = null,
        ScmInstallationId? installationId = null,
        string? userName = null,
        bool storeThreads = false,
        bool storeDiffs = false,
        int? retentionDays = null,
        CancellationToken ct = default)
    {
        throw new InvalidOperationException("Client SCM connections are unavailable in offline review-evaluation mode.");
    }

    public Task<ClientScmConnectionDto?> UpdateVerificationAsync(
        Guid clientId,
        Guid connectionId,
        string verificationStatus,
        DateTimeOffset verifiedAt,
        string? verificationError,
        CancellationToken ct = default)
    {
        throw new InvalidOperationException("Client SCM connections are unavailable in offline review-evaluation mode.");
    }

    public Task<bool> DeleteAsync(Guid clientId, Guid connectionId, CancellationToken ct = default)
    {
        throw new InvalidOperationException("Client SCM connections are unavailable in offline review-evaluation mode.");
    }
}
