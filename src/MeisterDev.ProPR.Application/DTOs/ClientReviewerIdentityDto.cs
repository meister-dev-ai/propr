// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Application.DTOs;

/// <summary>Client-scoped provider reviewer-trigger identity returned by admin APIs.</summary>
public sealed record ClientReviewerIdentityDto(
    Guid Id,
    Guid ClientId,
    Guid ConnectionId,
    ScmProvider ProviderFamily,
    string ExternalUserId,
    string Login,
    string DisplayName,
    bool IsBot,
    DateTimeOffset UpdatedAt);
