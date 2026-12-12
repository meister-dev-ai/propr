// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Persistence;

/// <summary>
///     Client-scoped organization option and verification state used by guided Azure DevOps configuration.
/// </summary>
public sealed record ClientAdoOrganizationScopeDto(
    Guid Id,
    Guid ClientId,
    string OrganizationUrl,
    string? DisplayName,
    bool IsEnabled,
    AdoOrganizationVerificationStatus VerificationStatus,
    DateTimeOffset? LastVerifiedAt,
    string? LastVerificationError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
