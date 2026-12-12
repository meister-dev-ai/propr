// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Api.Extensions;
using MeisterDev.ProPR.Api.Features.Reviewing.Contracts;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.RestartReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.GetReviewJobStatus;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;

namespace MeisterDev.ProPR.Api.Features.Reviewing.Intake.Controllers;

/// <summary>Handles submission and status retrieval for review intake jobs.</summary>
[ApiController]
[TenantData(TenantDataAccess.Metadata)]
public sealed partial class ReviewJobsController(
    SubmitReviewJobHandler submitReviewJobHandler,
    RestartReviewJobHandler restartReviewJobHandler,
    StopReviewJobHandler stopReviewJobHandler,
    GetReviewJobStatusHandler getReviewJobStatusHandler,
    SubmitReviewByCoordinatesHandler submitReviewByCoordinatesHandler,
    ILogger<ReviewJobsController> logger) : ControllerBase
{
    /// <summary>Returns a review result with available impact, likelihood and confidence assessments when the specified client owns the job.</summary>
    /// <param name="clientId">The owning client.</param>
    /// <param name="jobId">The review job identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = "the status and result of a review job")]
    [HttpGet("/clients/{clientId:guid}/reviewing/jobs/{jobId:guid}/status")]
    [ProducesResponseType(typeof(ReviewStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetClientReview(Guid clientId, Guid jobId, CancellationToken ct)
    {
        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var status = await getReviewJobStatusHandler.HandleAsync(new GetReviewJobStatusQuery(jobId, clientId), ct);
        return status is null ? this.NotFound() : this.Ok(MapStatusResponse(status));
    }

    /// <summary>Get the status and result of a review job.</summary>
    /// <param name="jobId">The job identifier returned from POST /clients/{clientId}/reviewing/jobs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Job status and, once completed, its result.</response>
    /// <response code="401">Missing or invalid app authentication.</response>
    /// <response code="403">Caller lacks access to the job's owning client.</response>
    /// <response code="404">Job not found.</response>
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ReviewJob, RouteValue = "jobId", Resource = "the status and result of a review job")]
    [HttpGet("/reviewing/jobs/{jobId:guid}/status")]
    [HttpGet("reviews/{jobId:guid}")]
    [ProducesResponseType(typeof(ReviewStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReview(Guid jobId, CancellationToken ct)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        var status = await getReviewJobStatusHandler.HandleAsync(new GetReviewJobStatusQuery(jobId), ct);
        if (status is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, status.ClientId, ClientRole.ClientViewer);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        return this.Ok(MapStatusResponse(status));
    }

    /// <summary>Submit a pull request for AI review.</summary>
    /// <param name="clientId">ID of the client on whose behalf the review is triggered.</param>
    /// <param name="request">The PR details to review.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="202">Review job accepted and queued. Returns jobId and status.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks <c>ClientAdministrator</c> role for the specified client.</response>
    /// <response code="404">Client not found.</response>
    /// <response code="409">An active review job already exists for this PR iteration, or the pull request is blocked from processing.</response>
    [HttpPost("/clients/{clientId:guid}/reviewing/jobs")]
    [HttpPost("clients/{clientId:guid}/reviews")]
    [ProducesResponseType(typeof(ReviewJobAcceptedResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SubmitReview(
        Guid clientId,
        [FromBody] SubmitReviewRequest request,
        CancellationToken ct)
    {
        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientAdministrator);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (!TryMapRequest(request, out var intakeRequest, out var validationError))
        {
            return this.BadRequest(new { error = validationError });
        }

        SubmitReviewJobResult result;
        try
        {
            result = await submitReviewJobHandler.HandleAsync(new SubmitReviewJobCommand(clientId, intakeRequest, IsExplicitRequest: true), ct);
        }
        catch (InvalidOperationException ex)
        {
            return this.BadRequest(new { error = ex.Message });
        }

        if (result.IsBlocked)
        {
            return this.Conflict(new { error = "This pull request is blocked from review processing." });
        }

        var response = MapAcceptedResponse(result, intakeRequest);

        if (result.IsDuplicate)
        {
            return this.Conflict(response);
        }

        LogReviewJobCreated(logger, result.JobId, intakeRequest.CodeReview?.Number ?? intakeRequest.PullRequestId);
        return this.Accepted(response);
    }

    /// <summary>Review a pull request identified only by its coordinates.</summary>
    /// <remarks>
    ///     For callers that can address a pull request but cannot describe its commits. Review intake is
    ///     otherwise addressed by revision, which a caller looking at a pull request page has no way to know
    ///     and, without a source-control credential of its own, no way to find out. This action asks the
    ///     provider on the client's behalf, so the same request starts a first review or a re-review after
    ///     new commits. Every answer to a well-formed request is a named outcome the caller shows to a
    ///     person; a malformed one is refused with the plain validation error the rest of this controller
    ///     uses, because a caller that sent nothing usable has no outcome to render.
    ///     <para>
    ///         The coordinates must be covered by one of this client's crawl or webhook configurations. That
    ///         match is an authorization boundary as much as a lookup: it is what stops a caller aiming the
    ///         client's source-control credential at a repository the client never configured. Any user with
    ///         at least <see cref="ClientRole.ClientUser" /> for the client may trigger a review, matching
    ///         restart, which also spends money and is deliberately not administrator-gated.
    ///     </para>
    ///     <para>
    ///         When no configuration covers the coordinates, a repository that the pull request list found in
    ///         an enabled scope of an active connection of this client covers them. Such a review runs with
    ///         the client's defaults: the client's review strategy, every code-knowledge source of the client,
    ///         the model's own temperature, and the exclusions and instructions of the repository. A review
    ///         requested here also ends a pause of automatic reviews that a stop recorded for the pull request.
    ///         A request with a tenant machine credential gets no such coverage, because the repository limit of
    ///         the hosted platform counts enabled review targets only.
    ///     </para>
    /// </remarks>
    /// <param name="clientId">ID of the client on whose behalf the review is triggered.</param>
    /// <param name="request">The pull request's coordinates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="202">A review job was queued. The response carries its <c>jobId</c>.</response>
    /// <response code="400">The body cannot be read, or one of the coordinates is missing, empty or too long.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks <c>ClientUser</c> for the client, or neither a configuration nor an enabled scope covers the coordinates.</response>
    /// <response code="404">The provider reports no such pull request.</response>
    /// <response code="409">A review is already running at this revision, or the pull request cannot be reviewed.</response>
    /// <response code="500">The review could not be admitted or submitted.</response>
    /// <response code="502">The provider could not be asked for the pull request's current revision.</response>
    [HttpPost("/clients/{clientId:guid}/reviewing/jobs/by-coordinates")]
    [ReviewCoordinatesBindingError]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ReviewCoordinatesErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(typeof(ReviewByCoordinatesResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> SubmitReviewByCoordinates(
        Guid clientId,
        [FromBody] SubmitReviewByCoordinatesRequest request,
        CancellationToken ct)
    {
        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientUser);
        if (roleCheck is not null)
        {
            // Lacking the role and naming coordinates no configuration covers are both refusals this
            // caller renders, so a 403 from either carries the same named shape. An unauthenticated caller
            // still gets the shared 401 unchanged, because that is answered before any of this applies.
            return roleCheck is ObjectResult { StatusCode: StatusCodes.Status403Forbidden }
                ? this.StatusCode(
                    StatusCodes.Status403Forbidden,
                    new ReviewByCoordinatesResponse(
                        SubmitReviewByCoordinatesOutcome.NotAuthorized,
                        null,
                        "You do not have the required role for this client."))
                : roleCheck;
        }

        if (ReviewCoordinatesRequestValidation.Validate(request, out var coordinates) is { } coordinatesError)
        {
            return this.BadRequest(new ReviewCoordinatesErrorResponse(coordinatesError));
        }

        var result = await submitReviewByCoordinatesHandler.HandleAsync(
            new SubmitReviewByCoordinatesCommand(
                clientId,
                coordinates.ProviderScopePath,
                coordinates.ProviderProjectKey,
                coordinates.RepositoryId,
                coordinates.PullRequestId,
                IsCustomerRequest: this.HttpContext.Items.ContainsKey("TenantMachineAuthorized")),
            ct);

        var response = new ReviewByCoordinatesResponse(result.Outcome, result.JobId, result.Reason);

        switch (result.Outcome)
        {
            case SubmitReviewByCoordinatesOutcome.NotAuthorized:
                return this.StatusCode(StatusCodes.Status403Forbidden, response);
            case SubmitReviewByCoordinatesOutcome.PullRequestNotFound:
                return this.NotFound(response);
            case SubmitReviewByCoordinatesOutcome.RevisionUnresolvable:
                return this.StatusCode(StatusCodes.Status502BadGateway, response);
            case SubmitReviewByCoordinatesOutcome.DuplicateActiveJob:
            case SubmitReviewByCoordinatesOutcome.NotSubmittable:
                return this.Conflict(response);
            case SubmitReviewByCoordinatesOutcome.Submitted:
                LogReviewJobCreated(logger, result.JobId ?? Guid.Empty, coordinates.PullRequestId);
                return this.Accepted(response);
            case SubmitReviewByCoordinatesOutcome.SubmissionFailed:
            default:
                // An outcome this switch was never taught is a gap on our side, not a queued review.
                // Reporting it as success would hand the caller a job id that does not exist.
                return this.StatusCode(StatusCodes.Status500InternalServerError, response);
        }
    }

    /// <summary>Stop the reviews of a pull request identified by its coordinates and pause its automatic reviews.</summary>
    /// <remarks>
    ///     ProPR stops every running, queued, budget-held and admission-held review job of the pull request in this
    ///     client and records the head commit of the pull request. The crawl and the webhooks of the client create no
    ///     review of the pull request while its head commit stays the same. A new head commit ends the pause, and so
    ///     does a review that a user starts. ProPR removes the pause when the pull request is merged or closed. A
    ///     blocked pull request stays blocked; blocking is a separate action that lasts until an administrator lifts it. Any user with at least <c>ClientUser</c> for the client may stop reviews this way,
    ///     because a user with that role can also start them.
    /// </remarks>
    /// <param name="clientId">The client whose review jobs are stopped.</param>
    /// <param name="request">The pull request's coordinates.</param>
    /// <param name="stopReviewsHandler">The handler that stops the jobs and records the pause.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The jobs were stopped and the pause was recorded. The list of stopped jobs can be empty.</response>
    /// <response code="400">The body cannot be read, or one of the coordinates is missing, empty or too long.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks <c>ClientUser</c> for the client.</response>
    [HttpPost("/clients/{clientId:guid}/reviewing/jobs/by-coordinates/stop")]
    [ReviewCoordinatesBindingError]
    [ProducesResponseType(typeof(ReviewsStoppedByCoordinatesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ReviewCoordinatesErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> StopReviewsByCoordinates(
        Guid clientId,
        [FromBody] SubmitReviewByCoordinatesRequest request,
        [FromServices] StopReviewsByCoordinatesHandler stopReviewsHandler,
        CancellationToken ct)
    {
        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientUser);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (ReviewCoordinatesRequestValidation.Validate(request, out var coordinates) is { } coordinatesError)
        {
            return this.BadRequest(new ReviewCoordinatesErrorResponse(coordinatesError));
        }

        var result = await stopReviewsHandler.HandleAsync(
            new StopReviewsByCoordinatesCommand(
                clientId,
                coordinates.ProviderScopePath.Trim(),
                coordinates.ProviderProjectKey.Trim(),
                coordinates.RepositoryId.Trim(),
                coordinates.PullRequestId,
                AuthHelpers.GetUserId(this.HttpContext)),
            ct);

        foreach (var jobId in result.StoppedJobIds)
        {
            LogReviewJobStopped(logger, jobId);
        }

        return this.Ok(new ReviewsStoppedByCoordinatesResponse(result.StoppedJobIds, result.HeadSha));
    }

    /// <summary>Manually restart a failed or budget-blocked review job or thread pass.</summary>
    /// <remarks>
    ///     Failed reviews are not auto-continued (to avoid looping on deterministic failures), and budget recovery
    ///     is deliberately an operator decision, so a restart must be triggered explicitly. Any user with at least
    ///     <see cref="ClientRole.ClientUser" /> for the owning client may restart it, and administrator rights are not
    ///     required. A thread pass restarts through the same route, because both are units of work over one pull
    ///     request and an operator recovers them the same way.
    /// </remarks>
    /// <param name="jobId">The identifier of the review job or thread pass to restart.</param>
    /// <param name="threadPasses">Repository used when the identifier belongs to a thread pass.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="202">Restart accepted; the work was queued again.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks access to the job's owning client.</response>
    /// <response code="404">Job not found.</response>
    /// <response code="409">Job is not in a restartable state, or an active job already exists for this PR revision.</response>
    [HttpPost("/reviewing/jobs/{jobId:guid}/restart")]
    [HttpPost("/jobs/{jobId:guid}/restart")]
    [ProducesResponseType(typeof(ReviewJobRestartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestartReview(
        Guid jobId,
        [FromServices] IThreadPassJobRepository threadPasses,
        CancellationToken ct)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        // Resolve the owning client first so the role check happens before any mutation.
        var status = await getReviewJobStatusHandler.HandleAsync(new GetReviewJobStatusQuery(jobId), ct);
        if (status is null)
        {
            return await this.RestartThreadPassAsync(jobId, threadPasses, ct);
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, status.ClientId, ClientRole.ClientUser);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var result = await restartReviewJobHandler.HandleAsync(new RestartReviewJobCommand(jobId), ct);

        switch (result.Outcome)
        {
            case RestartReviewJobOutcome.NotFound:
                return this.NotFound();
            case RestartReviewJobOutcome.NotFailed:
                return this.Conflict(new { error = "Only failed review jobs can be restarted." });
            case RestartReviewJobOutcome.DuplicateActiveJob:
                return this.Conflict(new { error = "An active review job already exists for this pull request revision." });
            case RestartReviewJobOutcome.Restarted:
            default:
                LogReviewJobRestarted(logger, jobId, result.NewJobId ?? Guid.Empty);
                return this.Accepted(
                    new ReviewJobRestartResponse(
                        result.NewJobId ?? Guid.Empty,
                        jobId,
                        JobStatus.Pending.ToString().ToLowerInvariant()));
        }
    }

    /// <summary>
    ///     Returns a budget-blocked or failed thread pass to the queue. The restarted pass keeps its identifier,
    ///     because a pass is unique on the trigger state that created it and a clone would be refused as its own
    ///     duplicate.
    /// </summary>
    private async Task<IActionResult> RestartThreadPassAsync(
        Guid jobId,
        IThreadPassJobRepository threadPasses,
        CancellationToken ct)
    {
        var pass = await threadPasses.GetByIdAsync(jobId, ct);
        if (pass is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, pass.ClientId, ClientRole.ClientUser);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        if (!await threadPasses.TryRestartAsync(jobId, ct))
        {
            return this.Conflict(new { error = "Only failed or budget-blocked thread passes can be restarted." });
        }

        LogThreadPassRestarted(logger, jobId);
        return this.Accepted(new ReviewJobRestartResponse(jobId, jobId, JobStatus.Pending.ToString().ToLowerInvariant()));
    }

    /// <summary>Manually stop a running or queued review job.</summary>
    /// <remarks>
    ///     Lets a client administrator halt a review that should not run to completion (for example an
    ///     oversized or misbehaving pull request). Requires <see cref="ClientRole.ClientAdministrator" /> for
    ///     the job's owning client. Stopping is terminal: it does not requeue the job. Blocking a pull request
    ///     is a separate action that prevents future processing without stopping the current run.
    /// </remarks>
    /// <param name="jobId">The identifier of the review job to stop.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The job was running or queued and has been stopped.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks <c>ClientAdministrator</c> rights for the job's owning client.</response>
    /// <response code="404">Job not found.</response>
    /// <response code="409">Job has already reached a terminal state and cannot be stopped.</response>
    [HttpPost("/reviewing/jobs/{jobId:guid}/stop")]
    [HttpPost("/jobs/{jobId:guid}/stop")]
    [ProducesResponseType(typeof(ReviewJobStopResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StopReview(Guid jobId, CancellationToken ct)
    {
        var auth = AuthHelpers.RequireAuthenticated(this.HttpContext);
        if (auth is not null)
        {
            return auth;
        }

        // Resolve the owning client first so the administrator role check happens before any mutation.
        var status = await getReviewJobStatusHandler.HandleAsync(new GetReviewJobStatusQuery(jobId), ct);
        if (status is null)
        {
            return this.NotFound();
        }

        var roleCheck = AuthHelpers.RequireClientRole(this.HttpContext, status.ClientId, ClientRole.ClientAdministrator);
        if (roleCheck is not null)
        {
            return roleCheck;
        }

        var result = await stopReviewJobHandler.HandleAsync(new StopReviewJobCommand(jobId), ct);

        switch (result.Outcome)
        {
            case StopReviewJobOutcome.NotFound:
                return this.NotFound();
            case StopReviewJobOutcome.AlreadyFinished:
                return this.Conflict(new { error = "Only running or queued review jobs can be stopped." });
            case StopReviewJobOutcome.Stopped:
                LogReviewJobStopped(logger, jobId);
                return this.Ok(new ReviewJobStopResponse(jobId, JobStatus.Stopped.ToString().ToLowerInvariant()));
            default:
                return this.StatusCode(StatusCodes.Status500InternalServerError, new { error = "Unexpected stop outcome." });
        }
    }

    private static ReviewStatusResponse MapStatusResponse(ReviewJobStatusDto status)
    {
        return new ReviewStatusResponse(
            status.JobId,
            status.Status,
            status.ProviderScopePath,
            status.ProviderProjectKey,
            status.RepositoryId,
            status.PullRequestId,
            status.IterationId,
            status.SubmittedAt,
            status.CompletedAt,
            status.Result is null
                ? null
                : new ReviewResultDto(
                    status.Result.Summary,
                    status.Result.Comments.Select(comment => new ReviewCommentDto(
                            comment.FilePath,
                            comment.LineNumber,
                            comment.Severity,
                            comment.Message,
                            RiskAssessment: comment.RiskAssessment,
                            FindingClassification: comment.FindingClassification,
                            RelatedLocations: comment.RelatedLocations,
                            RootCauseGroupSize: comment.RootCauseGroupSize))
                        .ToArray()),
            status.Error)
        {
            Provider = status.Provider,
            HostBaseUrl = status.Host?.HostBaseUrl,
            Repository = MapRepository(status.Repository),
            CodeReview = MapCodeReview(status.CodeReview),
            ReviewRevision = MapReviewRevision(status.ReviewRevision),
            Workspace = status.Workspace is null
                ? null
                : new ReviewWorkspaceStatusDto(
                    status.Workspace.Attempted,
                    status.Workspace.Prepared,
                    status.Workspace.FallbackApplied,
                    status.Workspace.WorkspaceKey,
                    status.Workspace.FailureStage,
                    status.Workspace.FailureCode,
                    status.Workspace.FailureMessage),
        };
    }

    private static ReviewJobAcceptedResponse MapAcceptedResponse(
        SubmitReviewJobResult result,
        SubmitReviewJobRequestDto request)
    {
        return new ReviewJobAcceptedResponse(
            result.JobId,
            result.Status.ToString().ToLowerInvariant(),
            request.Provider,
            request.Host?.HostBaseUrl,
            MapRepository(request.Repository),
            MapCodeReview(request.CodeReview),
            MapReviewRevision(request.ReviewRevision));
    }

    private static bool TryMapRequest(
        SubmitReviewRequest request,
        out SubmitReviewJobRequestDto intakeRequest,
        out string? validationError)
    {
        intakeRequest = null!;
        validationError = null;

        var provider = request.Provider;
        if (!provider.HasValue)
        {
            validationError = "Provider is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.HostBaseUrl))
        {
            validationError = "HostBaseUrl is required.";
            return false;
        }

        ProviderHostRef host;
        try
        {
            host = new ProviderHostRef(provider.Value, request.HostBaseUrl);
        }
        catch (ArgumentException ex)
        {
            validationError = ex.Message;
            return false;
        }

        if (request.Repository is null)
        {
            validationError = "Repository information is required.";
            return false;
        }

        RepositoryRef repository;
        try
        {
            repository = new RepositoryRef(
                host,
                request.Repository.ExternalRepositoryId,
                request.Repository.OwnerOrNamespace,
                request.Repository.ProjectPath);
        }
        catch (ArgumentException ex)
        {
            validationError = ex.Message;
            return false;
        }

        if (request.CodeReview is null)
        {
            validationError = "Code review details are required.";
            return false;
        }

        CodeReviewRef codeReview;
        try
        {
            codeReview = new CodeReviewRef(
                repository,
                request.CodeReview.Platform,
                request.CodeReview.ExternalReviewId,
                request.CodeReview.Number);
        }
        catch (ArgumentException ex)
        {
            validationError = ex.Message;
            return false;
        }

        ReviewRevision? reviewRevision = null;
        if (request.ReviewRevision is not null)
        {
            try
            {
                reviewRevision = new ReviewRevision(
                    request.ReviewRevision.HeadSha,
                    request.ReviewRevision.BaseSha,
                    request.ReviewRevision.StartSha,
                    request.ReviewRevision.ProviderRevisionId,
                    request.ReviewRevision.PatchIdentity);
            }
            catch (ArgumentException ex)
            {
                validationError = ex.Message;
                return false;
            }
        }

        ReviewerIdentity? requestedReviewerIdentity = null;
        if (request.RequestedReviewerIdentity is not null)
        {
            requestedReviewerIdentity = new ReviewerIdentity(
                host,
                request.RequestedReviewerIdentity.ExternalUserId,
                request.RequestedReviewerIdentity.Login,
                request.RequestedReviewerIdentity.DisplayName,
                request.RequestedReviewerIdentity.IsBot);
        }

        var providerScopePath = host.HostBaseUrl;
        var providerProjectKey = ResolveProviderProjectKey(repository);
        var repositoryId = repository.ExternalRepositoryId;
        var pullRequestId = codeReview.Number;
        var iterationId = DeriveIterationId(reviewRevision);

        intakeRequest = new SubmitReviewJobRequestDto(
            providerScopePath,
            providerProjectKey,
            repositoryId,
            pullRequestId,
            iterationId)
        {
            Provider = provider.Value,
            Host = host,
            Repository = repository,
            CodeReview = codeReview,
            ReviewRevision = reviewRevision,
            RequestedReviewerIdentity = requestedReviewerIdentity,
        };

        return true;
    }

    private static int DeriveIterationId(ReviewRevision? reviewRevision)
    {
        if (reviewRevision is { ProviderRevisionId: not null } &&
            int.TryParse(reviewRevision.ProviderRevisionId, out var parsedIterationId) && parsedIterationId > 0)
        {
            return parsedIterationId;
        }

        return 1;
    }

    private static string ResolveProviderProjectKey(RepositoryRef repository)
    {
        if (!string.IsNullOrWhiteSpace(repository.OwnerOrNamespace))
        {
            return repository.OwnerOrNamespace;
        }

        return repository.ProjectPath;
    }

    private static ReviewRepositoryRefDto? MapRepository(RepositoryRef? repository)
    {
        return repository is null
            ? null
            : new ReviewRepositoryRefDto(
                repository.ExternalRepositoryId,
                repository.OwnerOrNamespace,
                repository.ProjectPath);
    }

    private static ReviewCodeReviewRefDto? MapCodeReview(CodeReviewRef? review)
    {
        return review is null
            ? null
            : new ReviewCodeReviewRefDto(review.Platform, review.ExternalReviewId, review.Number);
    }

    private static ReviewRevisionRefDto? MapReviewRevision(ReviewRevision? reviewRevision)
    {
        return reviewRevision is null
            ? null
            : new ReviewRevisionRefDto(
                reviewRevision.HeadSha,
                reviewRevision.BaseSha,
                reviewRevision.StartSha,
                reviewRevision.ProviderRevisionId,
                reviewRevision.PatchIdentity);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Review job {JobId} created for PR#{PrId}")]
    private static partial void LogReviewJobCreated(ILogger logger, Guid jobId, int prId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed review job {SourceJobId} restarted as new job {NewJobId}")]
    private static partial void LogReviewJobRestarted(ILogger logger, Guid sourceJobId, Guid newJobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Thread pass {ThreadPassJobId} returned to the queue")]
    private static partial void LogThreadPassRestarted(ILogger logger, Guid threadPassJobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Review job {JobId} stopped by a user")]
    private static partial void LogReviewJobStopped(ILogger logger, Guid jobId);
}
