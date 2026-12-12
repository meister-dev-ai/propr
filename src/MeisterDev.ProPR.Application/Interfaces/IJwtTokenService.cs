// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Claims;
using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Application.Interfaces;

/// <summary>Issues and validates short-lived JWT access tokens.</summary>
public interface IJwtTokenService
{
    /// <summary>Generates a 15-minute JWT access token for the given user.</summary>
    string GenerateAccessToken(AppUser user);

    /// <summary>Issues access limited to extension operations and an active website session and consent grant.</summary>
    string GenerateExtensionAccessToken(AppUser user, Guid grantId, Guid sessionId);

    /// <summary>
    ///     Validates an access token and returns the associated <see cref="ClaimsPrincipal" />,
    ///     or <see langword="null" /> if the token is invalid or expired.
    /// </summary>
    ClaimsPrincipal? ValidateAccessToken(string token);
}
