// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Security.Cryptography;
using System.Text;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence;

/// <summary>Creates the standard JWT plus refresh-token session payload used by auth endpoints.</summary>
public sealed class SessionFactory(
    IJwtTokenService jwtTokenService,
    IRefreshTokenRepository refreshTokenRepository,
    SessionPolicy sessionPolicy) : ISessionFactory
{
    public async Task<IssuedSession> CreateAsync(AppUser user, CancellationToken ct = default)
    {
        var accessToken = jwtTokenService.GenerateAccessToken(user);
        var rawRefreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        var now = DateTimeOffset.UtcNow;
        var refreshToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = ComputeSha256(rawRefreshToken),
            ExpiresAt = now + sessionPolicy.AbsoluteLifetime,
            CreatedAt = now,
            LastUsedAt = now,
        };

        await refreshTokenRepository.AddAsync(refreshToken, ct);

        return new IssuedSession(accessToken, rawRefreshToken, refreshToken.ExpiresAt);
    }

    private static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
