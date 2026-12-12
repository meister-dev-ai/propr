// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.ProCursor.Remote;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MeisterDev.ProPR.Web;

namespace MeisterDev.ProPR.Api.Features.ProCursor.Broker.Controllers;

/// <summary>
///     Internal ProPR broker endpoints for SCM repository content, used by the extracted ProCursor runtime.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = ProCursorSharedKeyAuthenticationDefaults.Scheme)]
[Route("internal/propr/procursor/broker/scm")]
[TenantData(TenantDataAccess.ServiceChannel)]
public sealed class ProCursorScmBrokerController(
    IProCursorScmBroker scmBroker,
    ILogger<ProCursorScmBrokerController> logger) : ControllerBase
{
    /// <summary>
    ///     Materializes repository content for a tracked ProCursor branch.
    /// </summary>
    /// <param name="request">SCM materialization request payload.</param>
    /// <param name="ct">Cancellation token for the request.</param>
    /// <returns>The materialized SCM snapshot.</returns>
    /// <response code="200">The repository content was materialized.</response>
    /// <response code="404">The source or branch was not found.</response>
    /// <response code="409">The request conflicts with the current source state.</response>
    /// <response code="503">The upstream ProCursor dependency is unavailable.</response>
    [HttpPost("materialize")]
    public async Task<IActionResult> Materialize(
        [FromBody] ProCursorScmMaterializationRequest request,
        CancellationToken ct)
    {
        try
        {
            return this.Ok(await scmBroker.MaterializeAsync(request.Source, request.TrackedBranch, request.RequestedCommitSha, ct));
        }
        catch (KeyNotFoundException)
        {
            return this.NotFound();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "ProCursor SCM broker request conflicted with the current source state.");
            return this.Conflict(new { error = "The request conflicts with the current source state." });
        }
        catch (ProCursorDependencyUnavailableException ex)
        {
            logger.LogWarning(ex, "ProCursor upstream dependency was unavailable during an SCM broker request.");
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The upstream ProCursor dependency is unavailable." });
        }
    }

    /// <summary>
    ///     Resolves the latest commit SHA for a tracked ProCursor branch.
    /// </summary>
    /// <param name="request">Tracked-branch head request payload.</param>
    /// <param name="ct">Cancellation token for the request.</param>
    /// <returns>The latest commit SHA for the tracked branch.</returns>
    /// <response code="200">The latest branch head was resolved.</response>
    /// <response code="404">The source or branch was not found.</response>
    /// <response code="409">The request conflicts with the current source state.</response>
    /// <response code="503">The upstream ProCursor dependency is unavailable.</response>
    [HttpPost("branch-head")]
    public async Task<IActionResult> GetBranchHead(
        [FromBody] ProCursorTrackedBranchHeadRequest request,
        CancellationToken ct)
    {
        try
        {
            return this.Ok(new ProCursorTrackedBranchHeadResponse(await scmBroker.GetLatestCommitShaAsync(request.Source, request.TrackedBranch, ct)));
        }
        catch (KeyNotFoundException)
        {
            return this.NotFound();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "ProCursor SCM broker request conflicted with the current source state.");
            return this.Conflict(new { error = "The request conflicts with the current source state." });
        }
        catch (ProCursorDependencyUnavailableException ex)
        {
            logger.LogWarning(ex, "ProCursor upstream dependency was unavailable during an SCM broker request.");
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The upstream ProCursor dependency is unavailable." });
        }
    }
}
