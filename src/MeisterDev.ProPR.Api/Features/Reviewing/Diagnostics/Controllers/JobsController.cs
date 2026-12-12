// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.Reviewing.Contracts;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Queries.GetFileDiff;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Queries.GetReviewJobProtocol;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;
using ProtocolResponse = MeisterDev.ProPR.Api.Features.Reviewing.Contracts.ReviewJobProtocolDto;

namespace MeisterDev.ProPR.Api.Controllers;

/// <summary>Provides a global view of all review jobs across all clients (admin only).</summary>
[ApiController]
[Route("reviewing/jobs")]
public sealed class JobsController(
    IJobRepository jobRepository,
    GetReviewJobProtocolHandler getReviewJobProtocolHandler,
    GetFileDiffHandler getFileDiffHandler,
    IEnumerable<IReviewSourcePolicy> sourcePolicies) : ControllerBase
{
    private static readonly IReadOnlySet<Guid> NoWithheldClients = new HashSet<Guid>();

    private readonly IReadOnlyDictionary<ScmProvider, IReviewSourcePolicy> _sourcePolicies =
        sourcePolicies.ToDictionary(policy => policy.Provider);

    /// <summary>
    ///     Returns all review jobs across all clients, newest first.
    ///     Requires an Admin JWT or <c>X-User-Pat</c> for unrestricted access, or valid user authentication for scoped client
    ///     access.
    /// </summary>
    /// <param name="limit">Maximum number of items to return (1–1000, default 100).</param>
    /// <param name="offset">Number of items to skip for pagination (default 0).</param>
    /// <param name="status">Optional status filter: Pending, Processing, Completed, or Failed.</param>
    /// <param name="clientId">Optional client filter: only return jobs for this client.</param>
    /// <param name="pullRequestId">Optional pull request filter: only return jobs for this pull request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Paginated list of all jobs.</returns>
    /// <response code="200">Jobs returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    [TenantData(TenantDataAccess.Mixed)]
    [HttpGet]
    [HttpGet("/jobs")]
    [ProducesResponseType(typeof(JobListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAllJobs(
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] JobStatus? status = null,
        [FromQuery] Guid? clientId = null,
        [FromQuery] int? pullRequestId = null,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var scope = ResolveClientScope(this.HttpContext, clientId);
        if (scope.Denied is not null)
        {
            return scope.Denied;
        }

        if (scope.NoAccessibleClients)
        {
            return this.Ok(new JobListResponse(0, []));
        }

        limit = Math.Clamp(limit, 1, 1000);
        offset = Math.Max(offset, 0);

        var (total, items) = await jobRepository.GetJobListPageAsync(
            limit,
            offset,
            status,
            scope.ClientIds,
            pullRequestId,
            cancellationToken);

        var withheld = await this.WithheldClientsAsync(items.Select(item => item.ClientId), "the review job list", cancellationToken);
        return this.Ok(new JobListResponse(total, items.Select(item => ToListItem(item, withheld)).ToList()));
    }

    /// <summary>
    ///     Returns the clients whose content a platform administrator may not read among the given clients, and registers
    ///     the reads of the others that an elevation grants. For every other caller the set is empty.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> WithheldClientsAsync(
        IEnumerable<Guid?> clientIds,
        string resource,
        CancellationToken cancellationToken)
    {
        if (!PlatformAdminContent.AppliesTo(this.HttpContext))
        {
            return NoWithheldClients;
        }

        var ids = clientIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return NoWithheldClients;
        }

        var grants = await PlatformAdminContent.ResolveAsync(this.HttpContext, ids, cancellationToken);
        PlatformAdminContent.Use(this.HttpContext, grants, resource);
        return grants.Where(grant => grant.Kind == ContentAccessKind.Refused).Select(grant => grant.ClientId).ToHashSet();
    }

    /// <summary>
    ///     Narrows a listing to the clients the caller may read.
    ///     An administrator reads everything. A caller holding one or more clients is pinned to those. A caller
    ///     naming a client they do not hold is refused.
    /// </summary>
    private static ClientScope ResolveClientScope(HttpContext httpContext, Guid? requestedClientId)
    {
        if (AuthHelpers.IsAdmin(httpContext))
        {
            return new ClientScope(
                requestedClientId.HasValue ? (IReadOnlyList<Guid>)[requestedClientId.Value] : null,
                false,
                null);
        }

        var clientRoles = AuthHelpers.GetClientRoles(httpContext);
        if (requestedClientId.HasValue)
        {
            return clientRoles.ContainsKey(requestedClientId.Value)
                ? new ClientScope((IReadOnlyList<Guid>)[requestedClientId.Value], false, null)
                : new ClientScope(
                    null,
                    false,
                    new ObjectResult(new { error = "Access denied." }) { StatusCode = StatusCodes.Status403Forbidden });
        }

        return clientRoles.Count switch
        {
            0 => new ClientScope(null, true, null),
            _ => new ClientScope(clientRoles.Keys.ToList(), false, null),
        };
    }

    private static JobListItem ToListItem(JobListPageItemDto j, IReadOnlySet<Guid> withheld)
    {
        var item = ToListItem(j);
        return j.ClientId is { } clientId && withheld.Contains(clientId)
            ? item with { ResultSummaryExcerpt = null, ErrorMessage = null, PrTitle = null, ContentWithheld = true }
            : item;
    }

    private static JobListItem ToListItem(JobListPageItemDto j)
    {
        return new JobListItem(
            j.Id,
            j.ClientId,
            j.OrganizationUrl,
            j.ProjectId,
            j.RepositoryId,
            j.PullRequestId,
            j.IterationId,
            j.Status,
            j.SubmittedAt,
            j.ProcessingStartedAt,
            j.CompletedAt,
            j.ResultSummaryExcerpt,
            j.HasResultSummary,
            j.ErrorMessage,
            j.TotalInputTokens,
            j.TotalOutputTokens,
            j.PrTitle,
            j.PrSourceBranch,
            j.PrTargetBranch,
            j.PrRepositoryName,
            j.AiModel,
            j.FilesReviewed,
            j.FilesInScope,
            j.TotalEstimatedCostUsd,
            j.CostIsApproximate,
            j.BudgetSoftCapped,
            HasProtocol: j.HasProtocol);
    }

    /// <param name="ClientIds">The clients to filter by, or null to read across all clients.</param>
    /// <param name="NoAccessibleClients">True when the caller holds no client at all, so the answer is empty.</param>
    /// <param name="Denied">A populated result when the caller asked for a client they may not read.</param>
    private sealed record ClientScope(IReadOnlyList<Guid>? ClientIds, bool NoAccessibleClients, IActionResult? Denied);

    /// <summary>
    ///     Returns the review history grouped by pull request, most recently active first.
    ///     Requires an Admin JWT or <c>X-User-Pat</c> for unrestricted access, or valid user authentication for
    ///     scoped client access.
    /// </summary>
    /// <param name="limit">Maximum number of pull requests to return (1–100, default 10).</param>
    /// <param name="offset">Number of pull requests to skip for pagination (default 0).</param>
    /// <param name="status">Optional status filter applied to the runs before grouping.</param>
    /// <param name="clientId">Optional client filter: only return pull requests for this client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A page of pull requests with their review runs, and the total number of pull requests.</returns>
    /// <response code="200">History page returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller has no access to the requested client.</response>
    [TenantData(TenantDataAccess.Mixed)]
    [HttpGet("pull-requests")]
    [HttpGet("/jobs/pull-requests")]
    [ProducesResponseType(typeof(PullRequestHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetPullRequestHistory(
        [FromQuery] int limit = 10,
        [FromQuery] int offset = 0,
        [FromQuery] JobStatus? status = null,
        [FromQuery] Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var scope = ResolveClientScope(this.HttpContext, clientId);
        if (scope.Denied is not null)
        {
            return scope.Denied;
        }

        if (scope.NoAccessibleClients)
        {
            return this.Ok(new PullRequestHistoryResponse(0, []));
        }

        // A page holds pull requests, and every run of each one travels with it, so the ceiling is lower
        // than the flat list's: ten pull requests is already tens of runs.
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(offset, 0);

        var (total, groups) = await jobRepository.GetPullRequestHistoryPageAsync(
            limit,
            offset,
            status,
            scope.ClientIds,
            cancellationToken);

        var withheld = await this.WithheldClientsAsync(
            groups.Select(group => group.ClientId).Concat(groups.SelectMany(group => group.Jobs.Select(job => job.ClientId))),
            "the pull request history",
            cancellationToken);
        return this.Ok(
            new PullRequestHistoryResponse(
                total,
                groups.Select(g =>
                    {
                        var groupWithheld = g.ClientId is { } groupClientId && withheld.Contains(groupClientId);
                        return new PullRequestHistoryItem(
                            g.ProviderScopePath,
                            g.ProviderProjectKey,
                            g.RepositoryId,
                            g.PullRequestId,
                            g.ClientId,
                            groupWithheld ? null : g.PrTitle,
                            g.PrRepositoryName,
                            g.PrSourceBranch,
                            g.PrTargetBranch,
                            this.PullRequestUrl(g),
                            g.LatestActivityAt,
                            g.TotalInputTokens,
                            g.TotalOutputTokens,
                            g.TotalEstimatedCostUsd,
                            g.CostIsApproximate,
                            g.Jobs.Select(job => ToListItem(job, withheld)).ToList(),
                            groupWithheld);
                    })
                    .ToList()));
    }

    /// <summary>
    ///     Builds the browser address of a pull request from the coordinates its most recent run captured. Each
    ///     provider has its own page route, so the provider's source policy builds the address. The result is
    ///     null when the provider has no policy or the coordinates do not form a valid address.
    /// </summary>
    private string? PullRequestUrl(PullRequestHistoryGroupDto group)
    {
        if (!this._sourcePolicies.TryGetValue(group.Provider, out var policy))
        {
            return null;
        }

        var coordinates = new CapturedReviewUrlCoordinates(
            group.Provider,
            group.ProviderScopePath,
            group.HostBaseUrl,
            group.ProviderProjectKey,
            group.RepositoryId,
            group.RepositoryProjectPath,
            group.PullRequestId,
            group.PrRepositoryName);
        return policy.CreateCapturedReviewUrl(coordinates);
    }

    /// <summary>Returns detail for a single review job including per-tier token breakdown.</summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Job detail with token breakdown, or 404 if not found.</returns>
    /// <response code="200">Job detail returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Job not found.</response>
    [TenantData(TenantDataAccess.Mixed)]
    [HttpGet("{id:guid}")]
    [HttpGet("/jobs/{id:guid}")]
    [ProducesResponseType(typeof(JobDetailResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetJob(Guid id, CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var job = jobRepository.GetById(id);
        if (job is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, job.ClientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var breakdown = job.TokenBreakdown;
        bool? breakdownConsistent = null;
        if (breakdown.Count > 0)
        {
            var breakdownInput = breakdown.Sum(e => e.TotalInputTokens);
            var breakdownOutput = breakdown.Sum(e => e.TotalOutputTokens);
            breakdownConsistent = breakdownInput == (job.TotalInputTokensAggregated ?? 0)
                                  && breakdownOutput == (job.TotalOutputTokensAggregated ?? 0);
        }

        // Progress metric: live numerator via a projection-only count (no file-result text), fixed
        // denominator from the job's snapshotted column.
        var filesReviewed = await jobRepository.CountReviewedFilesAsync(id, cancellationToken);

        // Keyed off the cap kind, because that is what a budget block always records. A stop whose cap was
        // never named carries the kind alone, and reporting no budget status at all for it would read as a
        // job no budget touched.
        var withheld = (await this.WithheldClientsAsync([job.ClientId], "the details of a review job", cancellationToken))
            .Contains(job.ClientId);

        var budgetStatus = job.BudgetBlockCapKind is not null || job.BudgetBlockScope is not null
            ? new BudgetStatusDto(
                job.BudgetBlockScope,
                job.BudgetBlockCapKind ?? BudgetCapKind.Hard,
                job.BudgetBlockThresholdUsd,
                job.BudgetBlockSpentUsd)
            : null;

        return this.Ok(
            new JobDetailResponse(
                job.Id,
                job.ClientId,
                job.Status,
                job.SubmittedAt,
                job.ProcessingStartedAt,
                job.CompletedAt,
                job.TotalInputTokensAggregated,
                job.TotalOutputTokensAggregated,
                withheld ? null : job.ErrorMessage,
                job.AiModel,
                job.ReviewTemperature,
                breakdown,
                breakdownConsistent,
                filesReviewed,
                job.InScopeChangedFileCount,
                job.TotalEstimatedCostUsd,
                job.CostIsApproximate,
                budgetStatus,
                withheld ? null : job.ResultSummary,
                job.AdmissionRefusalReason,
                job.HeldUntil,
                withheld,
                job.CompletionReason));
    }

    /// <summary>Returns the summary, comments, and available impact, likelihood and confidence assessments for a completed job.</summary>
    /// <param name="id">The review job identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The review result, or 404 if the job has no result yet.</returns>
    /// <response code="200">Review result returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Job not found or result not yet available.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ReviewJob, RouteValue = "id", Resource = "the result of a review job")]
    [HttpGet("{id:guid}/result")]
    [HttpGet("/jobs/{id:guid}/result")]
    [ProducesResponseType(typeof(ReviewJobResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetJobResult(Guid id, CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var job = jobRepository.GetById(id);
        if (job is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, job.ClientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (job.Result is null)
        {
            return this.NotFound();
        }

        return this.Ok(
            new ReviewJobResultDto(
                job.Id,
                job.ClientId,
                job.Status,
                job.SubmittedAt,
                job.CompletedAt,
                new ReviewResultDto(
                    job.Result.Summary,
                    job.Result.Comments.Select(ToReviewCommentDto).ToArray()),
                job.Result.WithheldFindings
                    .Select(withheld => new WithheldReviewFindingDto(withheld.ReasonCode, ToReviewCommentDto(withheld.Comment)))
                    .ToArray()));
    }

    private static ReviewCommentDto ToReviewCommentDto(ReviewComment comment)
    {
        return new ReviewCommentDto(
            comment.FilePath,
            comment.LineNumber,
            comment.Severity,
            comment.Message,
            comment.OriginPassKind,
            comment.ScopeRelation,
            comment.OriginPassIndex,
            comment.OriginPassLens,
            comment.RiskAssessment,
            comment.FindingClassification,
            comment.RelatedLocations,
            comment.RootCauseGroupSize);
    }

    /// <summary>
    ///     Returns the protocol (agentic trace) for a single unit of work: a review job, or a thread pass over
    ///     the same pull request's conversation.
    /// </summary>
    /// <remarks>
    ///     One route serves both because an operator inspecting a pull request reads one trace view. A thread
    ///     pass records one protocol per thread it evaluated, in the same shape a review pass records one per
    ///     file.
    /// </remarks>
    /// <param name="id">The review job or thread pass identifier.</param>
    /// <param name="diagnosticsReader">Diagnostics reader used to load a thread pass's trace.</param>
    /// <param name="includeEvents">When false, omits heavy per-event bodies from the list response while retaining event rows and metadata.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The protocol records with all captured events, or 404 if there are no protocols.</returns>
    /// <response code="200">Protocols returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Job not found.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ReviewJob, RouteValue = "id", Resource = "the protocol of a review job")]
    [HttpGet("{id:guid}/protocol")]
    [HttpGet("/jobs/{id:guid}/protocol")]
    [ProducesResponseType(typeof(IReadOnlyList<ProtocolResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetJobProtocol(
        Guid id,
        [FromServices] IReviewDiagnosticsReader diagnosticsReader,
        [FromQuery] bool includeEvents = true,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var protocolResult = await getReviewJobProtocolHandler.HandleAsync(
                                 new GetReviewJobProtocolQuery(id, includeEvents),
                                 cancellationToken)
                             ?? await diagnosticsReader.GetThreadPassProtocolAsync(id, includeEvents, cancellationToken);
        if (protocolResult is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, protocolResult.ClientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (protocolResult.Protocols.Count == 0)
        {
            return this.NotFound();
        }

        return this.Ok(protocolResult.Protocols.Select(ProtocolResponse.FromApplication).ToList().AsReadOnly());
    }

    /// <summary>
    ///     Returns one full protocol pass (including captured event bodies) for a single review job or thread pass.
    /// </summary>
    /// <param name="id">The review job or thread pass identifier.</param>
    /// <param name="protocolId">The protocol-pass identifier.</param>
    /// <param name="diagnosticsReader">Diagnostics reader used to load the captured protocol pass.</param>
    /// <param name="threadPasses">Repository used to resolve the owning client when the identifier is a thread pass.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Protocol pass returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Job or protocol pass not found.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ReviewJob, RouteValue = "id", Resource = "a protocol pass of a review job")]
    [HttpGet("{id:guid}/protocol/{protocolId:guid}")]
    [HttpGet("/jobs/{id:guid}/protocol/{protocolId:guid}")]
    [ProducesResponseType(typeof(ProtocolResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetJobProtocolPass(
        Guid id,
        Guid protocolId,
        [FromServices] IReviewDiagnosticsReader diagnosticsReader,
        [FromServices] IThreadPassJobRepository threadPasses,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var job = jobRepository.GetById(id);
        var owningClientId = job?.ClientId
                             ?? (await threadPasses.GetByIdAsync(id, cancellationToken))?.ClientId;
        if (owningClientId is not { } clientId)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var protocolPass = job is null
            ? await diagnosticsReader.GetThreadPassProtocolPassAsync(id, protocolId, cancellationToken)
            : await diagnosticsReader.GetJobProtocolPassAsync(id, protocolId, cancellationToken);
        return protocolPass is null ? this.NotFound() : this.Ok(ProtocolResponse.FromApplication(protocolPass));
    }

    /// <summary>
    ///     Returns the unified diff that was reviewed for a single file result on a review job.
    ///     The diff is re-fetched on demand from the source control provider using the job's stored coordinates.
    /// </summary>
    /// <param name="jobId">The review job identifier.</param>
    /// <param name="fileResultId">The file result identifier whose diff should be returned.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    ///     A <see cref="FileDiffDto" /> describing the diff and its availability, or a 404 if the job
    ///     or file result cannot be located.
    /// </returns>
    /// <response code="200">File diff (or availability) returned.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="404">Job or file result not found.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ReviewJob, RouteValue = "jobId", Resource = "the diff of a reviewed file")]
    [HttpGet("{jobId:guid}/files/{fileResultId:guid}/diff")]
    [HttpGet("/jobs/{jobId:guid}/files/{fileResultId:guid}/diff")]
    [ProducesResponseType(typeof(FileDiffDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFileDiff(
        Guid jobId,
        Guid fileResultId,
        CancellationToken cancellationToken = default)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var job = jobRepository.GetById(jobId);
        if (job is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, job.ClientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var result = await getFileDiffHandler.HandleAsync(new GetFileDiffQuery(jobId, fileResultId), cancellationToken);

        if (string.Equals(result.Availability, FileDiffAvailability.NotFound, StringComparison.Ordinal)
            && string.IsNullOrEmpty(result.FilePath))
        {
            return this.NotFound();
        }

        return this.Ok(result);
    }

    /// <summary>Single job item in the list response.</summary>
    /// <remarks>
    ///     For a platform administrator without access to the content of the client, the title of the pull request, the
    ///     excerpt of the summary and the error message are withheld and <c>ContentWithheld</c> is true.
    /// </remarks>
    /// <param name="HasProtocol">
    ///     Whether the job page can show a protocol of the job: the job recorded protocol rows, or it took over reviewed
    ///     files of an earlier attempt, whose protocol the job page shows as inherited. A job that ended before it reached
    ///     its first file has none, so the review history links no protocol for it.
    /// </param>
    public sealed record JobListItem(
        Guid Id,
        Guid? ClientId,
        string ProviderScopePath,
        string ProviderProjectKey,
        string RepositoryId,
        int PullRequestId,
        int IterationId,
        JobStatus Status,
        DateTimeOffset SubmittedAt,
        DateTimeOffset? ProcessingStartedAt,
        DateTimeOffset? CompletedAt,
        string? ResultSummaryExcerpt,
        bool HasResultSummary,
        string? ErrorMessage,
        long? TotalInputTokens,
        long? TotalOutputTokens,
        string? PrTitle = null,
        string? PrSourceBranch = null,
        string? PrTargetBranch = null,
        string? PrRepositoryName = null,
        string? AiModel = null,
        int FilesReviewed = 0,
        int? FilesInScope = null,
        decimal? TotalEstimatedCostUsd = null,
        bool CostIsApproximate = false,
        bool BudgetSoftCapped = false,
        bool ContentWithheld = false,
        bool HasProtocol = false);

    /// <summary>Response for the job list endpoint.</summary>
    public sealed record JobListResponse(int Total, IReadOnlyList<JobListItem> Items);

    /// <summary>One pull request in the grouped review history, with every review run against it.</summary>
    /// <param name="ProviderScopePath">Provider scope (organization or host) the pull request belongs to.</param>
    /// <param name="ProviderProjectKey">Provider project key.</param>
    /// <param name="RepositoryId">Repository identifier.</param>
    /// <param name="PullRequestId">Pull request number within the repository.</param>
    /// <param name="ClientId">Owning client, taken from the most recent run.</param>
    /// <param name="PrTitle">Pull request title as captured by the most recent run.</param>
    /// <param name="PrRepositoryName">Repository display name as captured by the most recent run.</param>
    /// <param name="PrSourceBranch">Source branch as captured by the most recent run.</param>
    /// <param name="PrTargetBranch">Target branch as captured by the most recent run.</param>
    /// <param name="PullRequestUrl">
    ///     Address of the pull request page on the provider host, or null when the captured coordinates do not form
    ///     a valid address.
    /// </param>
    /// <param name="LatestActivityAt">Most recent activity across the runs; the ordering key.</param>
    /// <param name="TotalInputTokens">Input tokens summed across the runs.</param>
    /// <param name="TotalOutputTokens">Output tokens summed across the runs.</param>
    /// <param name="TotalEstimatedCostUsd">Cost summed across the runs, or null when none of them is priced.</param>
    /// <param name="CostIsApproximate">True when a run is approximate or the pull request mixes priced and unpriced runs.</param>
    /// <param name="Jobs">Every run against this pull request, running work first, then most recent first.</param>
    /// <param name="ContentWithheld">
    ///     True when the caller is a platform administrator without access to the content of the client, so the title
    ///     of the pull request is withheld.
    /// </param>
    public sealed record PullRequestHistoryItem(
        string ProviderScopePath,
        string ProviderProjectKey,
        string RepositoryId,
        int PullRequestId,
        Guid? ClientId,
        string? PrTitle,
        string? PrRepositoryName,
        string? PrSourceBranch,
        string? PrTargetBranch,
        string? PullRequestUrl,
        DateTimeOffset LatestActivityAt,
        long TotalInputTokens,
        long TotalOutputTokens,
        decimal? TotalEstimatedCostUsd,
        bool CostIsApproximate,
        IReadOnlyList<JobListItem> Jobs,
        bool ContentWithheld = false);

    /// <summary>Response for the pull-request-grouped review history endpoint.</summary>
    /// <param name="Total">Total number of pull requests matching the filters, across all pages.</param>
    /// <param name="Items">The pull requests on this page.</param>
    public sealed record PullRequestHistoryResponse(int Total, IReadOnlyList<PullRequestHistoryItem> Items);

    /// <summary>
    ///     Why a budget held or stopped a review: the binding scope, whether the soft or hard cap was reached, the
    ///     USD threshold, and the scope spend that reached it. Null when no budget blocked the job.
    /// </summary>
    /// <remarks>
    ///     The scope, threshold and spend are null on a review stopped by a refusal that named no cap, which is
    ///     what a hard-cap refusal relayed from another replica can be. The cap kind is then all the job knows,
    ///     and the console says a cap was reached with the detail unavailable.
    /// </remarks>
    public sealed record BudgetStatusDto(
        BudgetScopeKind? Scope,
        BudgetCapKind CapKind,
        decimal? ThresholdUsd,
        decimal? SpentUsd);

    /// <summary>Detailed response for a single job, including the per-tier token breakdown.</summary>
    /// <remarks>
    ///     For a platform administrator without access to the content of the client, the error message and the summary
    ///     are withheld and <c>ContentWithheld</c> is true. <c>CompletionReason</c> is <c>timeLimitReached</c> for a
    ///     completed review that ended at the maximum review duration of its tenant.
    /// </remarks>
    public sealed record JobDetailResponse(
        Guid Id,
        Guid ClientId,
        JobStatus Status,
        DateTimeOffset SubmittedAt,
        DateTimeOffset? ProcessingStartedAt,
        DateTimeOffset? CompletedAt,
        long? TotalInputTokens,
        long? TotalOutputTokens,
        string? ErrorMessage,
        string? AiModel,
        float? ReviewTemperature,
        IReadOnlyList<TokenBreakdownEntry> TokenBreakdown,
        bool? BreakdownConsistent,
        int FilesReviewed = 0,
        int? FilesInScope = null,
        decimal? TotalEstimatedCostUsd = null,
        bool CostIsApproximate = false,
        BudgetStatusDto? BudgetStatus = null,
        string? ResultSummary = null,
        string? AdmissionRefusalReason = null,
        DateTimeOffset? HeldUntil = null,
        bool ContentWithheld = false,
        ReviewJobCompletionReason CompletionReason = ReviewJobCompletionReason.None);

    /// <summary>Response for the job result endpoint, combining status metadata with the review result.</summary>
    /// <param name="JobId">The review job identifier.</param>
    /// <param name="ClientId">The client the review job belongs to.</param>
    /// <param name="Status">The status of the review job.</param>
    /// <param name="SubmittedAt">When the review job was submitted.</param>
    /// <param name="CompletedAt">When the review job completed, or <see langword="null" /> while it runs.</param>
    /// <param name="Result">The summary and the findings of the review, including findings that the post configuration of the client keeps off the pull request.</param>
    /// <param name="WithheldFindings">
    ///     The findings that verification, the final gate or the synthesis step held back from publication, each with
    ///     the reason code of the step that held it back.
    /// </param>
    public sealed record ReviewJobResultDto(
        Guid JobId,
        Guid ClientId,
        JobStatus Status,
        DateTimeOffset SubmittedAt,
        DateTimeOffset? CompletedAt,
        ReviewResultDto Result,
        IReadOnlyList<WithheldReviewFindingDto> WithheldFindings);
}
