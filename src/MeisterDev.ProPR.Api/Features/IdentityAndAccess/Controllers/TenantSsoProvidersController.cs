// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.Ai.Providers.Diagnostics;
using System.Text.Json.Serialization;
using FluentValidation;
using FluentValidation.Results;
using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.IdentityAndAccess;
using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MeisterDev.ProPR.Web;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>
///     Administrative CRUD endpoints for tenant-owned SSO providers. While the installation turns off the identity
///     providers of tenants, ProPR answers <c>409</c> with the code <c>tenant_sso_disabled</c> to the creation of a
///     provider and to every change that leaves a provider enabled. Reading, disabling and deleting a provider work as
///     before.
/// </summary>
[ApiController]
[Route("admin/tenants/{tenantId:guid}/sso-providers")]
[TenantData(TenantDataAccess.Metadata)]
public sealed class TenantSsoProvidersController(
    ITenantAdminService tenantAdminService,
    ITenantSsoProviderService tenantSsoProviderService,
    ILogger<TenantSsoProvidersController> logger,
    IOptions<InstallationSignInOptions> signInOptions,
    ILicensingCapabilityService? licensingCapabilityService = null) : ControllerBase
{
    private async Task<IActionResult?> RequireTenantSsoCapabilityAsync(CancellationToken ct)
    {
        var capability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(
            licensingCapabilityService,
            PremiumCapabilityKey.SsoAuthentication,
            ct);

        return capability is null ? null : new PremiumFeatureUnavailableResult(capability);
    }

    // The providers stay stored while the installation turns them off, so a provider that a request would leave enabled
    // would sign people in as soon as the installation turns the providers on again.
    private IActionResult? RefuseEnabledProviderWhileTurnedOff(Guid tenantId)
    {
        if (signInOptions.Value.TenantSsoEnabled)
        {
            return null;
        }

        logger.LogWarning("TenantSsoProviderChangeRefused TenantId={TenantId} Reason={Reason}", tenantId, TenantSsoRefusal.Code);
        return this.Conflict(new { error = TenantSsoRefusal.Code, message = TenantSsoRefusal.ProviderMessage });
    }

    /// <summary>Lists tenant-owned SSO providers for one tenant administrator view.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<TenantSsoProviderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> GetProviders(Guid tenantId, CancellationToken ct)
    {
        var auth = AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        var capability = await this.RequireTenantSsoCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        if (!await tenantAdminService.ExistsAsync(tenantId, ct))
        {
            return this.NotFound();
        }

        var providers = await tenantSsoProviderService.ListAsync(tenantId, ct);
        logger.LogInformation(
            "TenantSsoProvidersListed TenantId={TenantId} ProviderCount={ProviderCount}",
            tenantId,
            providers.Count);
        return this.Ok(providers);
    }

    /// <summary>Returns a single tenant-owned SSO provider configuration.</summary>
    [HttpGet("{providerId:guid}")]
    [ProducesResponseType(typeof(TenantSsoProviderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> GetProvider(Guid tenantId, Guid providerId, CancellationToken ct)
    {
        var auth = AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        var capability = await this.RequireTenantSsoCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var provider = await tenantSsoProviderService.GetByIdAsync(tenantId, providerId, ct);
        if (provider is not null)
        {
            logger.LogInformation(
                "TenantSsoProviderRead TenantId={TenantId} ProviderId={ProviderId}",
                tenantId,
                providerId);
        }

        return provider is null ? this.NotFound() : this.Ok(provider);
    }

    /// <summary>Creates a tenant-owned SSO provider.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(TenantSsoProviderDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateProvider(
        Guid tenantId,
        [FromBody] CreateTenantSsoProviderRequest request,
        [FromServices] IValidator<CreateTenantSsoProviderRequest> validator,
        CancellationToken ct)
    {
        var auth = AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        if (this.RefuseEnabledProviderWhileTurnedOff(tenantId) is { } refusal)
        {
            return refusal;
        }

        var capability = await this.RequireTenantSsoCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var validation = this.ValidateRequest(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        if (!await tenantAdminService.ExistsAsync(tenantId, ct))
        {
            return this.NotFound();
        }

        try
        {
            var created = await tenantSsoProviderService.CreateAsync(
                tenantId,
                request.DisplayName,
                request.ProviderKind,
                request.ProtocolKind,
                request.IssuerOrAuthorityUrl,
                request.ClientId,
                request.ClientSecret,
                request.Scopes,
                request.AllowedEmailDomains,
                request.IsEnabled,
                request.AutoCreateUsers,
                ct);

            var safeProviderKind = created.ProviderKind.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

            logger.LogInformation(
                "TenantSsoProviderCreated TenantId={TenantId} ProviderId={ProviderId} ProviderKind={ProviderKind}",
                tenantId,
                created.Id,
                safeProviderKind);

            return this.CreatedAtAction(nameof(this.GetProvider), new { tenantId, providerId = created.Id }, created);
        }
        catch (InvalidOperationException ex)
        {
            return this.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Replaces a tenant-owned SSO provider configuration.</summary>
    [HttpPut("{providerId:guid}")]
    [ProducesResponseType(typeof(TenantSsoProviderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateProvider(
        Guid tenantId,
        Guid providerId,
        [FromBody] UpdateTenantSsoProviderRequest request,
        [FromServices] IValidator<UpdateTenantSsoProviderRequest> validator,
        CancellationToken ct)
    {
        var auth = AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        // Disabling a provider and changing a disabled one stay possible, so a tenant administrator can still clean up.
        if (request.IsEnabled && this.RefuseEnabledProviderWhileTurnedOff(tenantId) is { } refusal)
        {
            return refusal;
        }

        var capability = await this.RequireTenantSsoCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var validation = this.ValidateRequest(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        try
        {
            var updated = await tenantSsoProviderService.UpdateAsync(
                tenantId,
                providerId,
                request.DisplayName,
                request.ProviderKind,
                request.ProtocolKind,
                request.IssuerOrAuthorityUrl,
                request.ClientId,
                request.ClientSecret,
                request.Scopes,
                request.AllowedEmailDomains,
                request.IsEnabled,
                request.AutoCreateUsers,
                ct);

            if (updated is not null)
            {
                logger.LogInformation(
                    "TenantSsoProviderUpdated TenantId={TenantId} ProviderId={ProviderId} IsEnabled={IsEnabled}",
                    tenantId,
                    providerId,
                    updated.IsEnabled);
            }

            return updated is null ? this.NotFound() : this.Ok(updated);
        }
        catch (InvalidOperationException ex)
        {
            return this.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Deletes a tenant-owned SSO provider.</summary>
    [HttpDelete("{providerId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PremiumFeatureUnavailablePayload), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteProvider(Guid tenantId, Guid providerId, CancellationToken ct)
    {
        var auth = AuthHelpers.RequireTenantRole(this.HttpContext, tenantId, TenantRole.TenantAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        var capability = await this.RequireTenantSsoCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        try
        {
            var deleted = await tenantSsoProviderService.DeleteAsync(tenantId, providerId, ct);
            if (deleted)
            {
                logger.LogWarning(
                    "TenantSsoProviderDeleted TenantId={TenantId} ProviderId={ProviderId}",
                    tenantId,
                    providerId);
            }

            return deleted ? this.NoContent() : this.NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return this.Conflict(new { error = ex.Message });
        }
    }

    private IActionResult? ValidateRequest(ValidationResult result)
    {
        if (result.IsValid)
        {
            return null;
        }

        foreach (var error in result.Errors)
        {
            this.ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
        }

        return this.ValidationProblem();
    }
}

/// <summary>Create-tenant-provider request payload.</summary>
public record CreateTenantSsoProviderRequest(
    string DisplayName,
    string ProviderKind,
    string ProtocolKind,
    string? IssuerOrAuthorityUrl,
    string ClientId,
    string? ClientSecret,
    IEnumerable<string>? Scopes,
    IEnumerable<string>? AllowedEmailDomains,
    [property: JsonRequired] bool IsEnabled,
    [property: JsonRequired] bool AutoCreateUsers)
{
    /// <summary>Renders the request without the client secret; see <see cref="SecretSafeRendering" />.</summary>
    /// <remarks>
    ///     Declared on this record and again on the one deriving from it. A derived record synthesizes its own
    ///     rendering whatever its base declares, so an override here does not travel down.
    /// </remarks>
    public override string ToString()
    {
        return Describe(nameof(CreateTenantSsoProviderRequest), this);
    }

    /// <summary>The shared rendering, so the two records cannot drift apart.</summary>
    /// <param name="name">Which record is being rendered.</param>
    /// <param name="request">The values to render.</param>
    protected static string Describe(string name, CreateTenantSsoProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return $"{name} {{ DisplayName = {request.DisplayName}, ProviderKind = {request.ProviderKind}, "
               + $"ProtocolKind = {request.ProtocolKind}, IssuerOrAuthorityUrl = {request.IssuerOrAuthorityUrl}, "
               + $"ClientId = {request.ClientId}, ClientSecret = {SecretSafeRendering.Elide(request.ClientSecret)}, "
               + $"IsEnabled = {request.IsEnabled}, AutoCreateUsers = {request.AutoCreateUsers} }}";
    }
}

/// <summary>Replace-tenant-provider request payload.</summary>
public sealed record UpdateTenantSsoProviderRequest(
    string DisplayName,
    string ProviderKind,
    string ProtocolKind,
    string? IssuerOrAuthorityUrl,
    string ClientId,
    string? ClientSecret,
    IEnumerable<string>? Scopes,
    IEnumerable<string>? AllowedEmailDomains,
    bool IsEnabled,
    bool AutoCreateUsers)
    : CreateTenantSsoProviderRequest(
        DisplayName,
        ProviderKind,
        ProtocolKind,
        IssuerOrAuthorityUrl,
        ClientId,
        ClientSecret,
        Scopes,
        AllowedEmailDomains,
        IsEnabled,
        AutoCreateUsers)
{
    /// <summary>Renders the request without the client secret; see <see cref="SecretSafeRendering" />.</summary>
    public override string ToString()
    {
        return Describe(nameof(UpdateTenantSsoProviderRequest), this);
    }
}
