// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Json.Serialization;
using FluentValidation;
using FluentValidation.Results;
using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.Licensing;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Licensing.Models;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Licensing.Support;
using MeisterDev.ProPR.Application.Features.TenantData;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;
using MeisterDev.ProPR.ProCursor.Contracts.Sources;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Manages client registration, lookup, updates, and deletion.</summary>
[ApiController]
[Route("clients")]
[TenantData(TenantDataAccess.Metadata)]
public sealed class ClientsController(
    IClientAdminService clientAdminService,
    ITenantAdminService tenantAdminService,
    IClientTokenUsageRepository usageRepository,
    ITenantDataLifecycle dataLifecycle,
    ILicensingCapabilityService? licensingCapabilityService = null) : ControllerBase
{
    private static ClientResponse ToClientResponse(ClientDto client, long? recentUsageTokens = null)
    {
        return new ClientResponse(
            client.Id,
            client.DisplayName,
            client.IsActive,
            client.CreatedAt,
            client.CommentResolutionBehavior,
            client.CustomSystemMessage,
            client.ScmCommentPostingEnabled,
            client.EnableMultiPassUnion,
            client.IncludeLinkedItemsInContext,
            client.ReviewPassesOrEmpty
                .Select(pass => new ReviewPassEntry(
                    pass.Ordinal, pass.ConfiguredModelId, pass.Lens, pass.Scope, pass.Shadow, pass.ReasoningLevel, pass.LogicalModelName))
                .ToList(),
            client.BaselineReasoningLevel,
            client.TenantId,
            client.TenantSlug,
            client.TenantDisplayName,
            client.DefaultReviewPipelineProfileId,
            client.DefaultReviewPipelineProfileUpdatedAtUtc,
            recentUsageTokens,
            client.BudgetConfigOrEmpty,
            client.MinimumSeverityToPost,
            client.AutoResolveSeveritiesOrEmpty,
            client.CodeInsightsCollectionEnabled,
            client.OutputLanguage,
            client.ReviewEveryIncrementEnabled,
            client.WithholdOutOfScopeFindings,
            client.AdmissionPolicyOrEmpty,
            client.FindingBadgeStyle,
            client.MinimumRiskSeverityToPost,
            client.WithheldFindingTypesOrEmpty,
            client.FindingTypeDestinationsOrDefault,
            client.MaximumFindingsToPost,
            client.GroupFileReviews,
            client.GroupFileReviewMaxInputTokens);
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

    /// <summary>
    ///     Rejects a review-pass list that references a configured model the client cannot run: each entry's
    ///     <c>configuredModelId</c> must resolve to a chat-capable configured model on one of the client's own
    ///     connection profiles (any profile, active or not). An unknown id, another client's model, or an
    ///     embedding-only model yields a 400. Returns <see langword="null" /> when there is nothing to reject.
    /// </summary>
    private async Task<IActionResult?> ValidateReviewPassModelsAsync(
        Guid clientId,
        IReadOnlyList<ReviewPassEntry>? reviewPasses,
        IAiConnectionRepository aiConnectionRepository,
        ILogicalModelCatalogRepository logicalModelCatalog,
        CancellationToken ct)
    {
        if (reviewPasses is not { Count: > 0 })
        {
            return null;
        }

        IReadOnlyList<LogicalModelDto>? logicalModels = null;
        for (var index = 0; index < reviewPasses.Count; index++)
        {
            var pass = reviewPasses[index];
            var level = ReasoningLevelSelection.Normalize(pass.ReasoningLevel);

            // A name-based pass must reference a logical model configured for this client (a per-client override or a
            // tenant-catalog entry). Legacy passes must reference a chat-capable configured model on the client.
            AiConfiguredModelDto? model;
            if (!string.IsNullOrWhiteSpace(pass.LogicalModelName))
            {
                logicalModels ??= await LoadClientLogicalModelsAsync(clientId, logicalModelCatalog, ct);

                // A client override comes first and shadows the tenant entry with the same name.
                var entry = logicalModels.FirstOrDefault(candidate => string.Equals(candidate.Name, pass.LogicalModelName, StringComparison.Ordinal));
                if (entry is null)
                {
                    this.ModelState.AddModelError(
                        nameof(PatchClientRequest.ReviewPasses),
                        $"Review pass logical model '{pass.LogicalModelName}' is not configured for this client.");
                    return this.ValidationProblem();
                }

                model = level is null
                    ? null
                    : (await aiConnectionRepository.GetByIdAsync(entry.ConnectionId, ct))?.ConfiguredModels
                    .FirstOrDefault(candidate => candidate.Id == entry.ConfiguredModelId);
            }
            else
            {
                var binding = await aiConnectionRepository.GetModelBindingAsync(clientId, pass.ConfiguredModelId, ct);
                if (binding is null)
                {
                    this.ModelState.AddModelError(
                        nameof(PatchClientRequest.ReviewPasses),
                        $"Review pass model '{pass.ConfiguredModelId}' is not a chat-capable configured model on any of this client's connections.");
                    return this.ValidationProblem();
                }

                model = binding.Model;
            }

            // A level is checked where it is saved, as on a logical model and a purpose assignment.
            var refusal = model is null ? null : ReasoningLevelSelection.Refusal(level, model.ReasoningLevels, model.RemoteModelId);
            if (refusal is not null)
            {
                this.ModelState.AddModelError(nameof(PatchClientRequest.ReviewPasses), $"Review pass {index + 1}: {refusal}");
                return this.ValidationProblem();
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<LogicalModelDto>> LoadClientLogicalModelsAsync(
        Guid clientId,
        ILogicalModelCatalogRepository logicalModelCatalog,
        CancellationToken ct)
    {
        var overrides = await logicalModelCatalog.GetClientOverridesAsync(clientId, ct);
        var tenantEntries = await logicalModelCatalog.GetTenantEntriesForClientAsync(clientId, ct);
        return [.. overrides, .. tenantEntries];
    }

    /// <summary>
    ///     Returns null if the caller is a global admin.
    ///     Returns 403 Forbidden if the caller is authenticated but not admin.
    ///     Returns 401 Unauthorized if the caller is unauthenticated.
    /// </summary>
    private IActionResult? RequirePlatformAdmin()
    {
        return AuthHelpers.RequirePlatformAdmin(this.HttpContext);
    }

    private IActionResult? RequireClientAccess(Guid clientId, ClientRole minimumRole)
    {
        return AuthHelpers.RequireClientRole(this.HttpContext, clientId, minimumRole);
    }

    /// <summary>
    ///     Registers a new client. Requires a global admin JWT or <c>X-User-Pat</c>.
    /// </summary>
    /// <param name="request">Client registration details.</param>
    /// <param name="validator">Validator for the request body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">Client registered.</response>
    /// <response code="400">Validation failure.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller is not a global admin.</response>
    /// <response code="409">The creation was refused, such as by the licensed client ceiling.</response>
    [HttpPost]
    [ProducesResponseType(typeof(ClientResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateClient(
        [FromBody] CreateClientRequest request,
        [FromServices] IValidator<CreateClientRequest> validator,
        CancellationToken ct = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        if (!AuthHelpers.IsAdmin(this.HttpContext))
        {
            var tenantAuth = request.TenantId == TenantCatalog.SystemTenantId
                ? this.StatusCode(StatusCodes.Status403Forbidden, new { error = "You do not have the required role for this tenant." })
                : AuthHelpers.RequireTenantRole(
                    this.HttpContext,
                    request.TenantId,
                    TenantRole.TenantAdministrator);
            if (tenantAuth is not null)
            {
                return tenantAuth;
            }
        }

        var validation = this.ValidateRequest(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        if (await tenantAdminService.GetByIdAsync(request.TenantId, ct) is null)
        {
            return this.NotFound();
        }

        try
        {
            var client = await clientAdminService.CreateAsync(
                request.TenantId,
                request.DisplayName,
                ct);

            return this.CreatedAtAction(
                nameof(this.GetClient),
                new { clientId = client.Id },
                ToClientResponse(client));
        }
        catch (InvalidOperationException ex)
        {
            return this.Conflict(new { error = ex.Message });
        }
    }

    /// <summary>
    ///     Stops the work of a client and deletes the client once that work has ended. Each request deactivates the
    ///     client and its webhook, crawl, mention and ProCursor configurations and ends its unfinished jobs. While an
    ///     execution may still be running, or for a minute after a request stopped any work, the request answers 409
    ///     with the seconds to wait. A request after that deletes the client and every record that belongs to it,
    ///     including review jobs, protocols, retained discussions, usage reports and the ProCursor indexes.
    ///     Requires a global admin JWT or <c>X-User-Pat</c>.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Client deleted.</response>
    /// <response code="401">Missing or invalid admin credentials.</response>
    /// <response code="404">Client not found.</response>
    /// <response code="409">
    ///     The work of the client was stopped and the deletion waits for it; the Retry-After header gives the seconds to
    ///     wait.
    /// </response>
    [HttpDelete("{clientId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ClientDeletionWaitResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteClient(Guid clientId, CancellationToken ct)
    {
        var auth = this.RequirePlatformAdmin();
        if (auth is not null)
        {
            return auth;
        }

        // A client that the installation does not show, such as a client of another tenant without multi-tenancy,
        // counts as missing.
        if (!await clientAdminService.ExistsAsync(clientId, ct)
            || await dataLifecycle.DeleteClientAsync(clientId, ct) is not { } answer)
        {
            return this.NotFound();
        }

        if (answer.Pending is not { } pending)
        {
            return this.NoContent();
        }

        var seconds = Math.Max(1, (int)Math.Ceiling(pending.RetryAfter.TotalSeconds));
        this.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return this.Conflict(
            new ClientDeletionWaitResponse(
                "client_work_running",
                $"The work of the client was stopped. Request the deletion again after {seconds} seconds.",
                seconds,
                pending.Running));
    }

    /// <summary>
    ///     Gets a single client by ID.
    ///     Requires valid user authentication and access to the requested client.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Client found.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Client not found.</response>
    [HttpGet("{clientId:guid}")]
    [ProducesResponseType(typeof(ClientResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetClient(Guid clientId, CancellationToken ct = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var isAdmin = AuthHelpers.IsAdmin(this.HttpContext);
        var client = await clientAdminService.GetByIdAsync(clientId, ct);
        if (client is null)
        {
            return this.NotFound();
        }

        if (!isAdmin && !AuthHelpers.GetClientRoles(this.HttpContext).ContainsKey(clientId))
        {
            return this.StatusCode(403, new { error = "Access denied." });
        }

        return this.Ok(ToClientResponse(client));
    }

    /// <summary>
    ///     Lists registered clients.
    ///     Admins receive all clients.
    ///     Non-admin users receive only clients for their assigned roles.
    ///     Requires a valid JWT bearer token or <c>X-User-Pat</c>.
    /// </summary>
    /// <response code="200">List of clients.</response>
    /// <response code="401">No valid credentials provided.</response>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ClientResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetClients(CancellationToken ct = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        // Trailing-30-day token usage per client for the directory's "USAGE (30D)" column, summed from the
        // per-client daily usage samples (the same source the usage dashboard reads).
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var usageByClient = await usageRepository.GetRecentTotalsByClientAsync(today.AddDays(-30), today, ct);

        var isAdmin = AuthHelpers.IsAdmin(this.HttpContext);
        if (isAdmin)
        {
            var all = await clientAdminService.GetAllAsync(ct);
            return this.Ok(all.Select(c => ToClientResponse(c, usageByClient.GetValueOrDefault(c.Id))).ToList());
        }

        var clientIds = AuthHelpers.GetClientRoles(this.HttpContext).Keys.ToList();
        if (clientIds.Count == 0)
        {
            return this.Ok(Array.Empty<ClientResponse>());
        }

        var scoped = await clientAdminService.GetByIdsAsync(clientIds, ct);
        return this.Ok(scoped.Select(c => ToClientResponse(c, usageByClient.GetValueOrDefault(c.Id))).ToList());
    }

    /// <summary>
    ///     Updates a client's settings, including the grouped file review toggle and input token limit.
    ///     Requires a global admin JWT or <c>X-User-Pat</c>.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="request">Fields to update; omit a field to leave it unchanged.</param>
    /// <param name="validator">Validator for the request body.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Client updated.</response>
    /// <response code="400">Validation failure.</response>
    /// <response code="401">Missing or invalid admin credentials.</response>
    /// <response code="404">Client not found.</response>
    [HttpPatch("{clientId:guid}")]
    [ProducesResponseType(typeof(ClientResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PatchClient(
        Guid clientId,
        [FromBody] PatchClientRequest request,
        [FromServices] IValidator<PatchClientRequest> validator,
        [FromServices] IAiConnectionRepository aiConnectionRepository,
        [FromServices] ILogicalModelCatalogRepository logicalModelCatalog,
        CancellationToken ct = default)
    {
        var auth = this.RequireClientAccess(clientId, ClientRole.ClientAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        var validation = this.ValidateRequest(await validator.ValidateAsync(request, ct));
        if (validation is not null)
        {
            return validation;
        }

        var reviewPassValidation = await this.ValidateReviewPassModelsAsync(clientId, request.ReviewPasses, aiConnectionRepository, logicalModelCatalog, ct);
        if (reviewPassValidation is not null)
        {
            return reviewPassValidation;
        }

        if (request.BudgetConfig is not null)
        {
            // Budgeting is a licensed capability; setting caps requires it to be enabled for the installation.
            var budgetCapability = await LicensingCapabilityGuard.GetUnavailableCapabilityAsync(
                licensingCapabilityService,
                PremiumCapabilityKey.Budgeting,
                ct);
            if (budgetCapability is not null)
            {
                return new PremiumFeatureUnavailableResult(budgetCapability);
            }
        }

        var client = await clientAdminService.PatchAsync(clientId, ToClientChange(request), ct);
        return client is null ? this.NotFound() : this.Ok(ToClientResponse(client));
    }

    private static ClientChangeDto ToClientChange(PatchClientRequest request)
    {
        return new ClientChangeDto
        {
            IsActive = request.IsActive,
            DisplayName = request.DisplayName,
            CommentResolutionBehavior = request.CommentResolutionBehavior,
            CustomSystemMessage = request.CustomSystemMessage,
            ScmCommentPostingEnabled = request.ScmCommentPostingEnabled,
            EnableMultiPassUnion = request.EnableMultiPassUnion,
            IncludeLinkedItemsInContext = request.IncludeLinkedItemsInContext,
            ReviewPasses = request.ReviewPasses?
                .Select(pass => new ReviewPassDto(
                    pass.Ordinal, pass.ConfiguredModelId, pass.Lens, pass.Scope, pass.Shadow, pass.ReasoningLevel, pass.LogicalModelName))
                .ToList(),
            BaselineReasoningLevel = request.BaselineReasoningLevel,
            BudgetConfig = request.BudgetConfig,
            MinimumSeverityToPost = request.MinimumSeverityToPost,
            AutoResolveSeverities = request.AutoResolveSeverities,
            CodeInsightsCollectionEnabled = request.CodeInsightsCollectionEnabled,
            OutputLanguage = request.OutputLanguage,
            ReviewEveryIncrementEnabled = request.ReviewEveryIncrementEnabled,
            WithholdOutOfScopeFindings = request.WithholdOutOfScopeFindings,
            AdmissionPolicy = request.AdmissionPolicy,
            FindingBadgeStyle = request.FindingBadgeStyle,
            MinimumRiskSeverityToPost = request.MinimumRiskSeverityToPost,
            WithheldFindingTypes = request.WithheldFindingTypes,
            FindingTypeDestinations = request.FindingTypeDestinations,
            MaximumFindingsToPost = request.MaximumFindingsToPost,
            UpdateMaximumFindingsToPost = request.ShouldUpdateMaximumFindingsToPost,
            GroupFileReviews = request.GroupFileReviews,
            GroupFileReviewMaxInputTokens = request.GroupFileReviewMaxInputTokens,
        };
    }
}

/// <summary>The answer while a client deletion waits for the work of the client to end.</summary>
/// <param name="Error">Always <c>client_work_running</c>.</param>
/// <param name="Message">What the caller does next.</param>
/// <param name="RetryAfterSeconds">The seconds after which the caller requests the deletion again, as in the Retry-After header.</param>
/// <param name="Running">The executions that may still be running, by kind.</param>
public sealed record ClientDeletionWaitResponse(
    string Error,
    string Message,
    int RetryAfterSeconds,
    IReadOnlyDictionary<string, int> Running);

/// <summary>Client response — key, ADO secret, and credential metadata are never included.</summary>
/// <remarks>
///     <see cref="FindingTypeDestinations" /> maps a finding type key to its destination on the pull request:
///     <c>comment</c>, <c>summary</c> or <c>reviewOnly</c>. A key is a core finding type, for example <c>security</c>,
///     or a core finding type with a qualifier, for example <c>documentation-tests:missing</c>, and a type without an
///     entry is posted as a comment. <see cref="WithheldFindingTypes" /> lists the core finding types whose key alone has
///     the destination <c>reviewOnly</c>, for API consumers that read the setting in that form.
///     <see cref="MaximumFindingsToPost" /> is the largest number of findings posted as comments on one pull request, or
///     null when the client has no limit.
///     <see cref="GroupFileReviews" /> enables experimental grouping for file-based reviews.
///     <see cref="GroupFileReviewMaxInputTokens" /> limits the input tokens for a group and defaults to 80,000.
/// </remarks>
public sealed record ClientResponse(
    Guid Id,
    string DisplayName,
    bool IsActive,
    DateTimeOffset CreatedAt,
    CommentResolutionBehavior CommentResolutionBehavior,
    string? CustomSystemMessage,
    bool ScmCommentPostingEnabled,
    bool EnableMultiPassUnion,
    bool IncludeLinkedItemsInContext,
    IReadOnlyList<ReviewPassEntry> ReviewPasses,
    string? BaselineReasoningLevel,
    Guid? TenantId,
    string? TenantSlug,
    string? TenantDisplayName,
    string? DefaultReviewPipelineProfileId,
    DateTimeOffset? DefaultReviewPipelineProfileUpdatedAtUtc,
    long? RecentUsageTokens = null,
    BudgetConfigDto? BudgetConfig = null,
    CommentSeverity MinimumSeverityToPost = CommentSeverity.Info,
    IReadOnlyList<CommentSeverity>? AutoResolveSeverities = null,
    bool CodeInsightsCollectionEnabled = false,
    string OutputLanguage = ReviewOutputLanguage.Default,
    bool ReviewEveryIncrementEnabled = false,
    bool WithholdOutOfScopeFindings = false,
    ReviewAdmissionPolicyDto? AdmissionPolicy = null,
    FindingBadgeStyle FindingBadgeStyle = FindingBadgeStyle.ShieldsIo,
    FindingRiskSeverity MinimumRiskSeverityToPost = FindingRiskSeverity.Low,
    IReadOnlyList<string>? WithheldFindingTypes = null,
    IReadOnlyDictionary<string, FindingPostDestination>? FindingTypeDestinations = null,
    int? MaximumFindingsToPost = null,
    bool GroupFileReviews = false,
    int GroupFileReviewMaxInputTokens = FileReviewGroupingSettings.DefaultMaxInputTokens);

/// <summary>One entry in a client's ordered review-pass list: an additional multi-pass union pass bound to a model.</summary>
/// <param name="Ordinal">Zero-based position of this pass after the implicit tier baseline pass.</param>
/// <param name="ConfiguredModelId">Identifier of the configured model this pass runs on (its connection implied).</param>
/// <param name="Lens">
///     Optional specialist lens for this pass (e.g. <c>security</c>); <see langword="null" /> is an ordinary
///     resample pass. A lens pass runs a specialist prompt scoped to the files that lens targets.
/// </param>
/// <param name="Scope">
///     Optional scope for this pass; <see langword="null" /> is the per-file default and <c>pr_wide</c> runs the pass
///     at the job level rather than per file.
/// </param>
/// <param name="Shadow">Whether this pass runs in shadow mode. Additive metadata the runtime does not act on yet.</param>
/// <param name="ReasoningLevel">
///     Reasoning level this pass asks the model for, by the provider's name, for example <c>high</c> or <c>max</c>.
///     Without one, the pass takes the level of its logical model and then the default level of its configured model.
///     The model receives only a level it accepts.
/// </param>
/// <param name="LogicalModelName">
///     The named logical model this pass runs on (its connection, model and protocol come from the resolved role). When set, it takes precedence and <paramref name="ConfiguredModelId" /> is ignored. A pass
///     should set exactly one of <paramref name="LogicalModelName" /> or <paramref name="ConfiguredModelId" />.
/// </param>
public sealed record ReviewPassEntry(
    int Ordinal,
    Guid ConfiguredModelId,
    string? Lens = null,
    string? Scope = null,
    bool Shadow = false,
    string? ReasoningLevel = null,
    string? LogicalModelName = null);

/// <summary>Crawl configuration response.</summary>
public sealed record CrawlConfigResponse(
    Guid Id,
    Guid ClientId,
    ScmProvider Provider,
    Guid? OrganizationScopeId,
    string ProviderScopePath,
    string ProviderProjectKey,
    int CrawlIntervalSeconds,
    bool IsActive,
    DateTimeOffset CreatedAt,
    IReadOnlyList<CrawlRepoFilterResponse>? RepoFilters = null,
    ProCursorSourceScopeMode ProCursorSourceScopeMode = ProCursorSourceScopeMode.AllClientSources,
    IReadOnlyList<Guid>? ProCursorSourceIds = null,
    IReadOnlyList<Guid>? InvalidProCursorSourceIds = null,
    float? ReviewTemperature = null);

/// <summary>A single repo filter entry in a crawl config response.</summary>
public sealed record CrawlRepoFilterResponse(
    Guid Id,
    string RepositoryName,
    IReadOnlyList<string> TargetBranchPatterns,
    CanonicalSourceReferenceDto? CanonicalSourceRef = null,
    string? DisplayName = null);

/// <summary>Request body for creating a client.</summary>
public sealed record CreateClientRequest(string DisplayName, [property: JsonRequired] Guid TenantId);

/// <summary>
///     Request body for patching a client. All fields are optional; omitted fields are left unchanged.
///     Set <see cref="CustomSystemMessage" /> to <c>""</c> (empty string) to clear an existing value.
///     Set <see cref="AutoResolveSeverities" /> to an empty array to clear the auto-resolve set.
///     <see cref="MinimumRiskSeverityToPost" /> is low, medium, high or critical; low posts every finding.
///     <see cref="FindingTypeDestinations" /> replaces the destination per finding type. A key is a core finding type,
///     for example <c>security</c>, or a core finding type with a qualifier (<c>missing</c>, <c>incorrect</c> or
///     <c>extraneous</c>), for example <c>documentation-tests:missing</c>. A destination is <c>comment</c>,
///     <c>summary</c> or <c>reviewOnly</c>. For a finding, the key with its qualifier is looked up before the key of
///     its type, a type without an entry is posted as a comment, and a finding with several types takes the most
///     visible destination. An empty object posts every finding as a comment.
///     <see cref="WithheldFindingTypes" /> lists the core finding types that are neither posted nor listed: each listed
///     type gets the destination <c>reviewOnly</c>, and every other type that had it is posted as a comment again. A
///     listed type that did not have <c>reviewOnly</c> before loses its keys with a qualifier, and a listed type that had
///     it keeps them, so writing back the list read from the client changes nothing.
///     A request sets one of the two fields, not both.
///     <see cref="MaximumFindingsToPost" /> is at least 1; an explicit null removes the limit.
///     <see cref="OutputLanguage" /> is an IETF BCP 47 language tag; a blank value resets it to the default.
///     <see cref="EnableEvidenceBackedVerification" /> and <see cref="EnableLanguageRobustScreening" /> are removed settings:
///     a request that sets either of them is refused with 400 Bad Request, which states why the setting was removed.
///     <see cref="GroupFileReviews" /> enables experimental grouping for file-based reviews.
///     <see cref="GroupFileReviewMaxInputTokens" /> accepts whole numbers from 1,000 to 100,000.
/// </summary>
public sealed record PatchClientRequest(
    bool? IsActive = null,
    string? DisplayName = null,
    CommentResolutionBehavior? CommentResolutionBehavior = null,
    string? CustomSystemMessage = null,
    bool? ScmCommentPostingEnabled = null,
    bool? EnableMultiPassUnion = null,
    bool? IncludeLinkedItemsInContext = null,
    IReadOnlyList<ReviewPassEntry>? ReviewPasses = null,
    string? BaselineReasoningLevel = null,
    BudgetConfigDto? BudgetConfig = null,
    CommentSeverity? MinimumSeverityToPost = null,
    IReadOnlyList<CommentSeverity>? AutoResolveSeverities = null,
    bool? CodeInsightsCollectionEnabled = null,
    string? OutputLanguage = null,
    bool? ReviewEveryIncrementEnabled = null,
    bool? WithholdOutOfScopeFindings = null,
    ReviewAdmissionPolicyDto? AdmissionPolicy = null,
    bool? EnableEvidenceBackedVerification = null,
    bool? EnableLanguageRobustScreening = null,
    FindingBadgeStyle? FindingBadgeStyle = null,
    FindingRiskSeverity? MinimumRiskSeverityToPost = null,
    IReadOnlyList<string>? WithheldFindingTypes = null,
    IReadOnlyDictionary<string, FindingPostDestination>? FindingTypeDestinations = null,
    bool? GroupFileReviews = null,
    int? GroupFileReviewMaxInputTokens = null)
{
    private readonly int? _maximumFindingsToPost;

    /// <summary>
    ///     The largest number of findings posted as comments on one pull request. When more findings remain after the
    ///     other publication settings, the highest ranked ones are posted and the others stay in the ProPR review.
    ///     Findings listed in the review summary do not count towards the limit. Set this property explicitly to
    ///     <see langword="null" /> to remove the limit, and omit it to leave the limit unchanged.
    /// </summary>
    public int? MaximumFindingsToPost
    {
        get => this._maximumFindingsToPost;
        init
        {
            this._maximumFindingsToPost = value;
            this.ShouldUpdateMaximumFindingsToPost = true;
        }
    }

    /// <summary>Whether the request replaces the limit, including removing it with null.</summary>
    [JsonIgnore]
    public bool ShouldUpdateMaximumFindingsToPost { get; private set; }
}
