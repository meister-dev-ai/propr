// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json.Serialization;
using FluentValidation;
using FluentValidation.Results;
using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Configuration;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Admin endpoints for managing crawl configurations across all clients.</summary>
[ApiController]
[Route("admin/crawl-configurations")]
[TenantData(TenantDataAccess.Metadata)]
public sealed partial class AdminCrawlConfigsController(
    ICrawlConfigurationRepository crawlConfigRepo,
    IUserRepository userRepository,
    IClientAdminService clientAdminService,
    IScmProviderRegistry providerRegistry,
    IReviewConfigurationSelectionService selections,
    IProCursorKnowledgeSourceRepository proCursorKnowledgeSourceRepository,
    ILogger<AdminCrawlConfigsController> logger,
    IProviderActivationService? providerActivationService = null,
    ILicensingCapabilityService? licensingCapabilityService = null) : ControllerBase
{
    private const string DisabledProviderMessage =
        "The selected provider family is currently disabled by system administration.";

    private static CrawlConfigResponse ToCrawlConfigResponse(CrawlConfigurationDto c)
    {
        return new CrawlConfigResponse(
            c.Id,
            c.ClientId,
            c.Provider,
            c.OrganizationScopeId,
            c.ProviderScopePath,
            c.ProviderProjectKey,
            c.CrawlIntervalSeconds,
            c.IsActive,
            c.CreatedAt,
            c.RepoFilters
                .Select(f => new CrawlRepoFilterResponse(
                    f.Id,
                    f.RepositoryName,
                    f.TargetBranchPatterns,
                    f.CanonicalSourceRef,
                    f.DisplayName))
                .ToList()
                .AsReadOnly(),
            c.ProCursorSourceScopeMode,
            c.ProCursorSourceIds,
            c.InvalidProCursorSourceIds,
            c.ReviewTemperature);
    }

    private IActionResult? Validate(ValidationResult result)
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

    private IActionResult? RequireAuth(out bool isAdmin, out Guid? userId)
    {
        isAdmin = AuthHelpers.IsAdmin(this.HttpContext);
        userId = AuthHelpers.GetUserId(this.HttpContext);
        return AuthHelpers.RequireAuthenticated(this.HttpContext);
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private async Task<bool> IsProviderEnabledAsync(ScmProvider provider, CancellationToken ct)
    {
        return providerActivationService is null || await providerActivationService.IsEnabledAsync(provider, ct);
    }

    private async Task<IActionResult?> RequireCrawlConfigsCapabilityAsync(CancellationToken ct)
    {
        var capability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(
            licensingCapabilityService,
            PremiumCapabilityKey.CrawlConfigs,
            ct);

        return capability is null ? null : new PremiumFeatureUnavailableResult(capability);
    }

    /// <summary>Authorizes a non-Admin caller against their client role, or confirms the target client exists for an Admin.</summary>
    private async Task<IActionResult?> AuthorizeCrawlConfigWriteAsync(bool isAdmin, Guid clientId, CancellationToken ct)
    {
        if (!isAdmin)
        {
            return AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientAdministrator);
        }

        return await clientAdminService.ExistsAsync(clientId, ct) ? null : this.NotFound();
    }

    private static IReadOnlyList<string> NormalizeBranchPatterns(IReadOnlyList<string>? targetBranchPatterns)
    {
        return (targetBranchPatterns ?? [])
            .Select(pattern => pattern.Trim())
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()
            .AsReadOnly();
    }

    private static string ResolveRepositoryName(CrawlRepoFilterRequest filter)
    {
        var repositoryName = NormalizeOptional(filter.RepositoryName)
                             ?? NormalizeOptional(filter.DisplayName)
                             ?? NormalizeOptional(filter.CanonicalSourceRef?.Value);

        return repositoryName
               ?? throw new InvalidOperationException("Each repository filter must include a repository name, display name, or canonical source reference.");
    }

    private Task<(Guid? OrganizationScopeId, string OrganizationUrl)> ResolveOrganizationSelectionAsync(
        Guid clientId, ScmProvider provider, Guid? organizationScopeId, string? organizationUrl, CancellationToken ct) =>
        selections.ResolveScopeAsync(clientId, provider, organizationScopeId, organizationUrl, ct);

    private Task<IReadOnlyList<CrawlRepoFilterDto>> ResolveRepoFiltersAsync(
        Guid clientId, ScmProvider provider,
        Guid? organizationScopeId, string projectId, IReadOnlyList<CrawlRepoFilterRequest>? repoFilters, CancellationToken ct) =>
        selections.ResolveFiltersAsync(
            clientId, provider, organizationScopeId, projectId,
            repoFilters?.Select(filter => new CrawlRepoFilterDto(
                Guid.Empty, filter.RepositoryName!, filter.TargetBranchPatterns ?? [], filter.CanonicalSourceRef, filter.DisplayName)).ToList(), ct);

    private async Task<IReadOnlyList<CrawlRepoFilterDto>> ResolveConnectionPatchFiltersAsync(
        CrawlConfigurationDto existing, PatchAdminCrawlConfigRequest request, CancellationToken ct)
    {
        var scopeKey = request.ScopeKey ?? throw new InvalidOperationException("ScopeKey is required for guided filter replacement.");
        await selections.ResolveConnectionSelectionAsync(
            existing.ClientId, request.ConnectionId!.Value, scopeKey,
            existing.ProviderProjectKey, existing.Provider, existing.OrganizationScopeId, existing.ProviderScopePath, ct);
        var context = await selections.GetConnectionContextAsync(existing.ClientId, request.ConnectionId.Value, ct);
        var requested = request.RepoFilters ?? [];
        var retained = requested.Select(filter => existing.RepoFilters.SingleOrDefault(saved =>
            saved.CanonicalSourceRef is null && filter.CanonicalSourceRef is null && saved.RepositoryName == filter.RepositoryName &&
            (filter.DisplayName == saved.DisplayName || saved.DisplayName is null && filter.DisplayName == saved.RepositoryName) &&
            saved.TargetBranchPatterns.SequenceEqual(filter.TargetBranchPatterns ?? []))).ToList();
        var changed = requested.Where((_, index) => retained[index] is null)
            .Select(filter => new CrawlRepoFilterDto(
                Guid.Empty, filter.RepositoryName!,
                filter.TargetBranchPatterns ?? [], filter.CanonicalSourceRef, filter.DisplayName)).ToList();
        var resolved = await selections.ResolveConnectionFiltersAsync(context, scopeKey, existing.ProviderProjectKey, changed, ct);
        var resolvedIndex = 0;
        return retained.Select(saved => saved ?? resolved[resolvedIndex++]).ToList();
    }

    private async Task<IReadOnlyList<Guid>> ValidateSelectedProCursorSourcesAsync(
        Guid clientId,
        ProCursorSourceScopeMode sourceScopeMode,
        IReadOnlyList<Guid>? proCursorSourceIds,
        CancellationToken ct)
    {
        if (sourceScopeMode == ProCursorSourceScopeMode.AllClientSources)
        {
            return [];
        }

        var selectedSourceIds = (proCursorSourceIds ?? [])
            .Where(sourceId => sourceId != Guid.Empty)
            .Distinct()
            .ToList();

        if (selectedSourceIds.Count == 0)
        {
            throw new InvalidOperationException("At least one ProCursor source must be selected when the crawl configuration uses selected sources.");
        }

        var availableSources = await proCursorKnowledgeSourceRepository.ListByClientAsync(clientId, ct);
        var invalidSourceIds = selectedSourceIds
            .Where(selectedSourceId =>
                !availableSources.Any(source => source.Id == selectedSourceId && source.IsEnabled))
            .ToList();

        if (invalidSourceIds.Count > 0)
        {
            throw new InvalidOperationException("One or more selected ProCursor sources are no longer eligible for this client.");
        }

        return selectedSourceIds.AsReadOnly();
    }

    /// <summary>
    ///     Lists all accessible crawl configurations.
    ///     Admins receive all configs; non-Admin users receive only configs for their assigned clients.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">List of crawl configurations.</response>
    /// <response code="401">No valid credentials provided.</response>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<CrawlConfigResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetCrawlConfigurations(CancellationToken ct = default)
    {
        var auth = this.RequireAuth(out var isAdmin, out var userId);
        if (auth is not null)
        {
            return auth;
        }

        var capability = await this.RequireCrawlConfigsCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        IReadOnlyList<CrawlConfigurationDto> configs;
        if (isAdmin)
        {
            configs = await crawlConfigRepo.GetAllAsync(ct);
        }
        else
        {
            var user = await userRepository.GetByIdWithAssignmentsAsync(userId!.Value, ct);
            var clientIds = user?.ClientAssignments.Select(a => a.ClientId).ToList() ?? [];
            configs = clientIds.Count > 0
                ? await crawlConfigRepo.GetByClientIdsAsync(clientIds, ct)
                : [];
        }

        return this.Ok(configs.Select(static c => ToCrawlConfigResponse(c)));
    }

    /// <summary>
    ///     Creates a new crawl configuration.
    ///     Admins may create for any client; non-Admin users may only create for their assigned clients.
    /// </summary>
    /// <param name="request">Crawl configuration details.</param>
    /// <param name="validator">Validator for the request body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">Configuration created.</response>
    /// <response code="400">Validation failure.</response>
    /// <response code="401">No valid credentials provided.</response>
    /// <response code="403">Non-Admin caller does not own the specified client.</response>
    /// <response code="404">Client not found.</response>
    /// <response code="409">Config for this org/project already exists for the client.</response>
    [HttpPost]
    [ProducesResponseType(typeof(CrawlConfigResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateCrawlConfiguration(
        [FromBody] CreateAdminCrawlConfigRequest request,
        [FromServices] IValidator<CreateAdminCrawlConfigRequest> validator,
        CancellationToken ct = default)
    {
        var auth = this.RequireAuth(out var isAdmin, out var userId);
        if (auth is not null)
        {
            return auth;
        }

        var validation = this.Validate(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        var capability = await this.RequireCrawlConfigsCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var authorization = await this.AuthorizeCrawlConfigWriteAsync(isAdmin, request.ClientId, ct);
        if (authorization is not null)
        {
            return authorization;
        }

        try
        {
            var selected = request.ConnectionId.HasValue
                ? await selections.ResolveConnectionSelectionAsync(
                    request.ClientId, request.ConnectionId.Value,
                    request.ScopeKey ?? throw new InvalidOperationException("ScopeKey is required for connection selection."),
                    request.ProviderProjectKey, request.Provider, request.OrganizationScopeId, request.ProviderScopePath, ct)
                : ((ScmProvider Provider, Guid? OrganizationScopeId, string ProviderScopePath, string ProviderProjectKey)?)null;
            var provider = (selected?.Provider ?? request.Provider)
                           ?? throw new InvalidOperationException("Specify a connection or an explicit manual provider.");
            if (!await this.IsProviderEnabledAsync(provider, ct))
            {
                return this.Conflict(new { error = DisabledProviderMessage });
            }

            var projectKey = selected?.ProviderProjectKey ?? request.ProviderProjectKey.Trim();
            var resolvedOrganization = selected.HasValue
                ? (OrganizationScopeId: selected.Value.OrganizationScopeId, OrganizationUrl: selected.Value.ProviderScopePath)
                : await this.ResolveOrganizationSelectionAsync(request.ClientId, provider, request.OrganizationScopeId, request.ProviderScopePath, ct);
            var repoFilters = request.ConnectionId.HasValue
                ? await selections.ResolveConnectionFiltersAsync(
                    await selections.GetConnectionContextAsync(request.ClientId, request.ConnectionId.Value, ct),
                    request.ScopeKey!, projectKey,
                    request.RepoFilters?.Select(filter => new CrawlRepoFilterDto(
                        Guid.Empty, filter.RepositoryName!, filter.TargetBranchPatterns ?? [], filter.CanonicalSourceRef, filter.DisplayName)).ToList(), ct)
                : await this.ResolveRepoFiltersAsync(
                    request.ClientId,
                    provider,
                    resolvedOrganization.OrganizationScopeId,
                    projectKey,
                    request.RepoFilters,
                    ct);
            var selectedProCursorSourceIds = await this.ValidateSelectedProCursorSourcesAsync(
                request.ClientId,
                request.ProCursorSourceScopeMode,
                request.ProCursorSourceIds,
                ct);

            if (await crawlConfigRepo.ExistsAsync(
                    request.ClientId,
                    resolvedOrganization.OrganizationUrl,
                    projectKey,
                    null,
                    null,
                    ct))
            {
                return this.Conflict(new { error = "A crawl configuration for this organisation and project already exists." });
            }

            var config = await crawlConfigRepo.AddAsync(
                request.ClientId,
                provider,
                resolvedOrganization.OrganizationUrl,
                projectKey,
                request.CrawlIntervalSeconds,
                resolvedOrganization.OrganizationScopeId,
                ct,
                request.ReviewTemperature);

            if (repoFilters.Count > 0)
            {
                await crawlConfigRepo.UpdateRepoFiltersAsync(config.Id, repoFilters, ct);
            }

            if (request.ProCursorSourceScopeMode != ProCursorSourceScopeMode.AllClientSources ||
                selectedProCursorSourceIds.Count > 0)
            {
                await crawlConfigRepo.UpdateSourceScopeAsync(
                    config.Id,
                    request.ProCursorSourceScopeMode,
                    selectedProCursorSourceIds,
                    ct);
            }

            var refreshed = await crawlConfigRepo.GetByIdAsync(config.Id, ct);
            if (refreshed is null)
            {
                return this.NotFound();
            }

            LogCrawlConfigCreated(logger, refreshed.Id, refreshed.ClientId);

            return this.CreatedAtAction(
                nameof(this.GetCrawlConfigurations),
                null,
                ToCrawlConfigResponse(refreshed));
        }
        catch (InvalidOperationException ex)
        {
            LogGuidedCrawlConfigCreateValidationFailed(
                logger,
                request.ClientId,
                request.ProviderProjectKey.Trim(),
                request.OrganizationScopeId,
                ex.Message);
            return this.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>
    ///     Applies partial updates to a crawl configuration.
    ///     Admins may update any config; non-Admin users may only update configs for their clients.
    /// </summary>
    /// <param name="configId">Configuration identifier.</param>
    /// <param name="request">Fields to update; omit a field to leave it unchanged.</param>
    /// <param name="validator">Validator for the request body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Configuration updated.</response>
    /// <response code="400">Validation failure.</response>
    /// <response code="401">No valid credentials provided.</response>
    /// <response code="403">Non-Admin caller does not own this config's client.</response>
    /// <response code="404">Configuration not found.</response>
    /// <response code="409">The update conflicts with the current target lifecycle or protected filters, the repository replacement is incompatible or conflicts with an existing target, or the capability is unavailable.</response>
    [HttpPatch("{configId:guid}")]
    [ProducesResponseType(typeof(CrawlConfigResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PatchCrawlConfiguration(
        Guid configId,
        [FromBody] PatchAdminCrawlConfigRequest request,
        [FromServices] IValidator<PatchAdminCrawlConfigRequest> validator,
        CancellationToken ct = default)
    {
        var auth = this.RequireAuth(out var isAdmin, out var userId);
        if (auth is not null)
        {
            return auth;
        }

        var validation = this.Validate(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        var capability = await this.RequireCrawlConfigsCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var existing = await crawlConfigRepo.GetByIdAsync(configId, ct);
        if (existing is null)
        {
            return this.NotFound();
        }

        if (!isAdmin)
        {
            // Non-Admin: require ClientAdministrator role for the config's client
            var roleCheck = AuthHelpers.RequireClientRole(
                this.HttpContext,
                existing.ClientId,
                ClientRole.ClientAdministrator);
            if (roleCheck is not null)
            {
                return roleCheck;
            }
        }

        try
        {
            var filterDtos = request.RepoFilters is not null
                ? request.ConnectionId.HasValue
                    ? await this.ResolveConnectionPatchFiltersAsync(existing, request, ct)
                    : await this.ResolveRepoFiltersAsync(
                        existing.ClientId,
                        existing.Provider,
                        existing.OrganizationScopeId,
                        existing.ProviderProjectKey,
                        request.RepoFilters,
                        ct)
                : null;

            Guid? ownerScope = isAdmin ? null : existing.ClientId;
            var updated = await crawlConfigRepo.UpdateWithResultAsync(
                configId,
                request.CrawlIntervalSeconds,
                request.IsActive,
                ownerScope,
                ct,
                request.ReviewTemperature,
                request.ShouldUpdateReviewTemperature,
                filterDtos);

            if (updated == CrawlConfigurationUpdateResult.NotFound)
            {
                return this.NotFound();
            }

            if (updated == CrawlConfigurationUpdateResult.Conflict)
            {
                return this.Conflict(new { error = "The update conflicts with the current review target state." });
            }

            await this.UpdateProCursorSourceScopeIfRequestedAsync(configId, request, existing, ct);

            var refreshed = await crawlConfigRepo.GetByIdAsync(configId, ct);
            if (refreshed is null)
            {
                return this.NotFound();
            }

            return this.Ok(ToCrawlConfigResponse(refreshed));
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return this.Conflict(new { error = "The repository replacement conflicts with an existing configuration." });
        }
        catch (InvalidOperationException ex)
        {
            LogGuidedCrawlConfigPatchValidationFailed(logger, configId, ex.Message);
            return this.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Applies a ProCursor source-scope update when the patch request explicitly targets it.</summary>
    private async Task UpdateProCursorSourceScopeIfRequestedAsync(
        Guid configId,
        PatchAdminCrawlConfigRequest request,
        CrawlConfigurationDto existing,
        CancellationToken ct)
    {
        if (!request.ProCursorSourceScopeMode.HasValue && request.ProCursorSourceIds is null)
        {
            return;
        }

        var effectiveScopeMode = request.ProCursorSourceScopeMode
                                 ?? (request.ProCursorSourceIds is not null
                                     ? ProCursorSourceScopeMode.SelectedSources
                                     : existing.ProCursorSourceScopeMode);
        var validatedSourceIds = await this.ValidateSelectedProCursorSourcesAsync(
            existing.ClientId,
            effectiveScopeMode,
            request.ProCursorSourceIds ?? existing.ProCursorSourceIds,
            ct);

        await crawlConfigRepo.UpdateSourceScopeAsync(
            configId,
            effectiveScopeMode,
            validatedSourceIds,
            ct);
    }

    /// <summary>
    ///     Deletes a generic crawl configuration. Managed canonical targets require revision-checked lifecycle removal.
    ///     Admins may delete eligible generic configurations; non-Admin users may only delete eligible configurations for their clients.
    /// </summary>
    /// <param name="configId">Configuration identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Configuration deleted.</response>
    /// <response code="401">No valid credentials provided.</response>
    /// <response code="403">Non-Admin caller does not own this config's client.</response>
    /// <response code="404">Configuration not found.</response>
    /// <response code="409">Deletion was rejected; managed canonical targets require lifecycle removal.</response>
    [HttpDelete("{configId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(string), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCrawlConfiguration(Guid configId, CancellationToken ct = default)
    {
        var auth = this.RequireAuth(out var isAdmin, out var userId);
        if (auth is not null)
        {
            return auth;
        }

        var capability = await this.RequireCrawlConfigsCapabilityAsync(ct);
        if (capability is not null)
        {
            return capability;
        }

        var existing = await crawlConfigRepo.GetByIdAsync(configId, ct);
        if (existing is null)
        {
            return this.NotFound();
        }

        if (!isAdmin)
        {
            // Non-Admin: require ClientAdministrator role for the config's client
            var roleCheck = AuthHelpers.RequireClientRole(
                this.HttpContext,
                existing.ClientId,
                ClientRole.ClientAdministrator);
            if (roleCheck is not null)
            {
                return roleCheck;
            }
        }

        if (!await crawlConfigRepo.DeleteAsync(configId, existing.ClientId, ct))
        {
            return this.Conflict("The configuration cannot be deleted. Use revision-checked lifecycle removal for managed repository targets.");
        }

        LogCrawlConfigDeleted(logger, configId);
        return this.NoContent();
    }
}

/// <summary>Request body for creating an admin-managed crawl configuration.</summary>
public sealed record CreateAdminCrawlConfigRequest(
    [property: JsonRequired] Guid ClientId,
    string ProviderProjectKey,
    ScmProvider? Provider = null,
    Guid? OrganizationScopeId = null,
    string? ProviderScopePath = null,
    int CrawlIntervalSeconds = 60,
    IReadOnlyList<CrawlRepoFilterRequest>? RepoFilters = null,
    ProCursorSourceScopeMode ProCursorSourceScopeMode = ProCursorSourceScopeMode.AllClientSources,
    IReadOnlyList<Guid>? ProCursorSourceIds = null,
    float? ReviewTemperature = null,
    Guid? ConnectionId = null,
    string? ScopeKey = null);

/// <summary>
///     Request body for patching an admin-managed crawl configuration.
///     Omit a field to leave it unchanged. Set <c>reviewTemperature</c> to <see langword="null" /> to clear the override.
/// </summary>
public sealed record PatchAdminCrawlConfigRequest
{
    private readonly float? _reviewTemperature;

    /// <summary>Optional crawl interval override in seconds.</summary>
    public int? CrawlIntervalSeconds { get; init; }

    /// <summary>Optional activation-state update.</summary>
    public bool? IsActive { get; init; }

    /// <summary>Optional full-replacement repository filter set.</summary>
    public IReadOnlyList<CrawlRepoFilterRequest>? RepoFilters { get; init; }

    /// <summary>Selected connection used to validate a guided filter replacement.</summary>
    public Guid? ConnectionId { get; init; }

    /// <summary>Native scope key used to validate a guided filter replacement.</summary>
    public string? ScopeKey { get; init; }

    /// <summary>Optional ProCursor source-scope mode update.</summary>
    public ProCursorSourceScopeMode? ProCursorSourceScopeMode { get; init; }

    /// <summary>Optional selected ProCursor source IDs.</summary>
    public IReadOnlyList<Guid>? ProCursorSourceIds { get; init; }

    /// <summary>
    ///     Optional review temperature override. Set this property explicitly to <see langword="null" /> to clear the
    ///     stored override and fall back to default behavior.
    /// </summary>
    public float? ReviewTemperature
    {
        get => this._reviewTemperature;
        init
        {
            this._reviewTemperature = value;
            this.ShouldUpdateReviewTemperature = true;
        }
    }

    /// <summary>Whether the request should apply a review-temperature update, including clearing it to null.</summary>
    [JsonIgnore]
    public bool ShouldUpdateReviewTemperature { get; private set; }
}

/// <summary>A single repo filter entry in a PATCH request.</summary>
public sealed record CrawlRepoFilterRequest(
    string? RepositoryName,
    IReadOnlyList<string> TargetBranchPatterns,
    CanonicalSourceReferenceDto? CanonicalSourceRef = null,
    string? DisplayName = null);
