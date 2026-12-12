// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>Tenant membership data returned by administration flows.</summary>
public sealed record TenantMembershipDto(
    Guid Id,
    Guid TenantId,
    Guid UserId,
    string Username,
    string? Email,
    bool UserIsActive,
    TenantRole Role,
    DateTimeOffset AssignedAt,
    DateTimeOffset UpdatedAt);
