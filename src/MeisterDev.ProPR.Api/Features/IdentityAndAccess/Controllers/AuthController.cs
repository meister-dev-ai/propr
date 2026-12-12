// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.IdentityAndAccess;
using MeisterDev.ProPR.Application.Features.Licensing.Dtos;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.UsageStatistics.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using MeisterDev.ProPR.Web;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Handles username/password login and JWT refresh.</summary>
[ApiController]
[Route("auth")]
[TenantData(TenantDataAccess.None)]
public sealed class AuthController(
    IUserRepository userRepository,
    IRefreshTokenRepository refreshTokenRepository,
    IPasswordHashService passwordHashService,
    IJwtTokenService jwtTokenService,
    IAccountLockoutService accountLockoutService,
    SessionPolicy sessionPolicy,
    IOptions<InstallationSignInOptions> signInOptions,
    ILicensingCapabilityService? licensingCapabilityService = null,
    UsageStatisticsService? usageStatisticsService = null) : ControllerBase
{
    /// <summary>
    ///     Authenticate with username and password; returns a JWT access token and refresh token. An installation that
    ///     turns off the password sign-in answers <c>409</c> with the code <c>local_sign_in_disabled</c> for every
    ///     account and checks no password.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        if (!signInOptions.Value.LocalSignInEnabled)
        {
            return this.Conflict(
                new
                {
                    error = LocalSignInRefusal.SignInMessage,
                    code = LocalSignInRefusal.Code,
                });
        }

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return this.BadRequest(new { error = "Username and password are required." });
        }

        var user = await userRepository.GetByUsernameAsync(request.Username, ct);
        if (user is null || !user.IsActive || string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            return this.Unauthorized(new { error = "Invalid credentials." });
        }

        if (accountLockoutService.IsLockedOut(user))
        {
            return this.Unauthorized(
                new
                {
                    error = "Account is temporarily locked due to repeated failed sign-in attempts. Try again later.",
                    code = "account_locked",
                });
        }

        if (!passwordHashService.Verify(request.Password, user.PasswordHash))
        {
            await accountLockoutService.RecordFailureAsync(user, ct);
            return this.Unauthorized(new { error = "Invalid credentials." });
        }

        await accountLockoutService.ResetAsync(user, ct);

        var accessToken = jwtTokenService.GenerateAccessToken(user);

        var rawRefreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var tokenHash = ComputeSha256(rawRefreshToken);

        var now = DateTimeOffset.UtcNow;
        var refreshToken = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = tokenHash,
            ExpiresAt = now + sessionPolicy.AbsoluteLifetime,
            CreatedAt = now,
            LastUsedAt = now,
        };

        await refreshTokenRepository.AddAsync(refreshToken, ct);

        // Deliver the refresh token only as an httpOnly cookie (never to JS) so the session
        // survives across tabs and reloads without XSS exposure. The access token stays in the body.
        RefreshTokenCookie.Set(this.Response, rawRefreshToken, refreshToken.ExpiresAt, this.Request.IsHttps);

        await AdministratorSignIns.RecordAsync(usageStatisticsService, user, ct);

        return this.Ok(
            new
            {
                accessToken,
                expiresIn = 900,
                tokenType = "Bearer",
            });
    }

    /// <summary>Exchange the refresh-token cookie (or body, for legacy callers) for a new JWT access token.</summary>
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest? request = null, CancellationToken ct = default)
    {
        var rawRefreshToken = RefreshTokenCookie.Read(this.Request) ?? request?.RefreshToken;
        if (string.IsNullOrWhiteSpace(rawRefreshToken))
        {
            return this.Unauthorized(new { error = "No refresh token present." });
        }

        var tokenHash = ComputeSha256(rawRefreshToken);
        var token = await refreshTokenRepository.GetActiveByHashAsync(tokenHash, ct);

        if (token is null)
        {
            return this.Unauthorized(new { error = "Refresh token is invalid or expired." });
        }

        var user = await userRepository.GetByIdAsync(token.UserId, ct);
        if (user is null || !user.IsActive)
        {
            return this.Unauthorized(new { error = "User account is not active." });
        }

        // Advance the idle window so an actively-used session keeps refreshing; an abandoned session
        // stops here and lapses once the idle timeout elapses.
        await refreshTokenRepository.TouchLastUsedAsync(token.Id, DateTimeOffset.UtcNow, ct);

        var accessToken = jwtTokenService.GenerateAccessToken(user);
        return this.Ok(
            new
            {
                accessToken,
                expiresIn = 900,
                tokenType = "Bearer",
            });
    }

    /// <summary>Revokes the caller's refresh tokens and clears the session cookie.</summary>
    [AllowAnonymous]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct = default)
    {
        var rawRefreshToken = RefreshTokenCookie.Read(this.Request);
        if (!string.IsNullOrWhiteSpace(rawRefreshToken))
        {
            var token = await refreshTokenRepository.GetActiveByHashAsync(ComputeSha256(rawRefreshToken), ct);
            if (token is not null)
            {
                await refreshTokenRepository.RevokeAllForUserAsync(token.UserId, ct);
            }
        }

        RefreshTokenCookie.Clear(this.Response, this.Request.IsHttps);
        return this.NoContent();
    }

    /// <summary>Returns the current user's global role and per-client roles. Requires authentication.</summary>
    [HttpGet("me")]
    [ProducesResponseType(typeof(AuthenticatedSessionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<AuthenticatedSessionDto>> GetMe(
        [FromServices] IProCursorGateway proCursorGateway,
        CancellationToken ct = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is ObjectResult objectResult)
        {
            return this.StatusCode(
                objectResult.StatusCode ?? StatusCodes.Status401Unauthorized,
                objectResult.Value);
        }

        if (auth is StatusCodeResult statusCodeResult)
        {
            return this.StatusCode(statusCodeResult.StatusCode);
        }

        var isAdmin = AuthHelpers.IsAdmin(this.HttpContext);
        var clientRoles = AuthHelpers.GetClientRoles(this.HttpContext);
        var tenantRoles = AuthHelpers.GetTenantRoles(this.HttpContext);
        var globalRole = isAdmin ? "Admin" : "User";
        var userId = AuthHelpers.GetUserId(this.HttpContext);
        var user = userId.HasValue ? await userRepository.GetByIdAsync(userId.Value, ct) : null;
        var hasLocalPassword = user is { IsActive: true, PasswordHash.Length: > 0 };
        var licensingSummary = licensingCapabilityService is null
            ? CreateCommunityFallbackSummary()
            : await licensingCapabilityService.GetSummaryAsync(ct);

        return new AuthenticatedSessionDto(
            globalRole,
            clientRoles.ToDictionary(
                kvp => kvp.Key.ToString(),
                kvp => (int)kvp.Value),
            tenantRoles.ToDictionary(
                kvp => kvp.Key.ToString(),
                kvp => (int)kvp.Value),
            hasLocalPassword,
            licensingSummary.Edition,
            licensingSummary.Capabilities,
            proCursorGateway.IsConfigured);
    }

    private static LicensingSummaryDto CreateCommunityFallbackSummary()
    {
        return new LicensingSummaryDto(InstallationEdition.Community, null, []);
    }

    private static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>Login request payload.</summary>
public sealed record LoginRequest(string Username, string Password)
{
    /// <summary>Renders the request without the password; see <see cref="SecretSafeRendering" />.</summary>
    public override string ToString()
    {
        return $"{nameof(LoginRequest)} {{ Username = {this.Username}, "
               + $"Password = {SecretSafeRendering.Elide(this.Password)} }}";
    }
}

/// <summary>Refresh token request payload.</summary>
public sealed record RefreshRequest(string RefreshToken)
{
    /// <summary>Renders the request without the token; see <see cref="SecretSafeRendering" />.</summary>
    public override string ToString()
    {
        return $"{nameof(RefreshRequest)} {{ RefreshToken = {SecretSafeRendering.Elide(this.RefreshToken)} }}";
    }
}
