// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>The pull requests of the clients the signed-in user reaches.</summary>
/// <remarks>
///     ProPR lists the pull requests of the repositories that the scopes of each client cover, in every state, from an
///     index that it refreshes at most every two minutes per repository. A pull request that several clients reach is
///     listed once, with every client that reaches it. A platform administrator reaches the clients whose content the
///     administrator may read: the clients of the System tenant and the clients an elevation covers.
/// </remarks>
[ApiController]
[Route("pull-requests")]
public sealed class PullRequestsController(PullRequestHubService? service = null) : ControllerBase
{
    private const int DefaultLimit = 200;
    private const string ListResource = "the pull request list";

    /// <summary>Lists the pull requests that match the filter, newest change first.</summary>
    /// <param name="clientId">The client whose pull requests are listed; all reachable clients when omitted.</param>
    /// <param name="state">The states to list; repeat the parameter for several.</param>
    /// <param name="provider">The provider families to list; repeat the parameter for several.</param>
    /// <param name="owner">The owner, namespace or project of the repository.</param>
    /// <param name="repository">The paths of the repositories to list; repeat the parameter for several.</param>
    /// <param name="author">The logins of the authors to list; repeat the parameter for several.</param>
    /// <param name="vote">The combined votes to list; repeat the parameter for several.</param>
    /// <param name="search">Text in the title, repository, author or source branch, or the number.</param>
    /// <param name="limit">The most pull requests to return, from 1 to 1000; 200 when omitted.</param>
    /// <param name="areaPath">
    ///     An Azure DevOps area path; lists the pull requests whose linked work items lie in this path or below it.
    /// </param>
    /// <param name="team">The identifier of an Azure DevOps team; lists the pull requests whose area paths the team owns.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The pull requests, the state of the index of each client, and the filter choices.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">A platform administrator asked for a client that no elevation covers.</response>
    /// <response code="503">The installation has no database, so there is no index.</response>
    [HttpGet]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.Action, Resource = ListResource)]
    [ProducesResponseType(typeof(PullRequestHubListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(
        [FromQuery] Guid? clientId,
        [FromQuery] CodeReviewState[]? state,
        [FromQuery] ScmProvider[]? provider,
        [FromQuery] string? owner,
        [FromQuery] string[]? repository,
        [FromQuery] string[]? author,
        [FromQuery] PullRequestVoteSummary[]? vote,
        [FromQuery] string? search,
        [FromQuery] int? limit,
        [FromQuery] string? areaPath,
        [FromQuery] string? team,
        CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var caller = await PullRequestHubCallers.ResolveAsync(this.HttpContext, clientId, ct);
        if (caller.Refusal is not null)
        {
            return caller.Refusal;
        }

        var list = await service.ListAsync(
            caller.Caller,
            new PullRequestHubQuery(clientId, state, provider, owner, repository, author, vote, search, limit ?? DefaultLimit, areaPath, team),
            ct);

        // The pull requests and the filter choices come from every listed client, so each listed client that an
        // elevation covers counts as read.
        PlatformAdminContent.Use(
            this.HttpContext,
            caller.Grants.Where(grant => list.Clients.Any(client => client.ClientId == grant.ClientId)),
            ListResource);
        return this.Ok(PullRequestHubListResponse.From(list));
    }

    /// <summary>Refreshes the repositories and pull requests of one client, or of every client the user reaches, now.</summary>
    /// <remarks>
    ///     A client is refreshed this way at most once every 30 seconds. The list shows the result once the refresh
    ///     has completed.
    /// </remarks>
    /// <param name="request">The client, or none for every client.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">Per client, whether the refresh was started or when it is possible again.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">A platform administrator asked for a client that no elevation covers.</response>
    /// <response code="503">The installation has no database, so there is no index.</response>
    [HttpPost("refresh")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(IReadOnlyList<PullRequestHubRefreshResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Refresh([FromBody] PullRequestHubRefreshRequest? request, CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null)
        {
            return this.Unauthorized();
        }

        if (service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var caller = await PullRequestHubCallers.ResolveAsync(this.HttpContext, request?.ClientId, ct);
        if (caller.Refusal is not null)
        {
            return caller.Refusal;
        }

        var results = await service.ForceRefreshAsync(caller.Caller, request?.ClientId, ct);
        return this.Ok(results.Select(result => new PullRequestHubRefreshResponse(result.ClientId, result.Forced, result.RetryAt)).ToList());
    }
}
