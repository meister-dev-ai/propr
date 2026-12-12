// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>The named filter sets of the Pull Requests tab of the signed-in user.</summary>
/// <remarks>
///     A filter set belongs to its user, and no other user sees it. A set that names a client goes with the client when
///     the client or its tenant is deleted. A set can name only a client whose pull requests the user can list when the
///     user saves it; when the user later loses access to the client, the set stays and reports the client as unavailable.
/// </remarks>
[ApiController]
[Route("pull-requests/filter-sets")]
[TenantData(TenantDataAccess.None)]
public sealed class PullRequestFilterSetsController(
    IPullRequestFilterSetStore? store = null,
    PullRequestHubService? service = null,
    TimeProvider? clock = null) : ControllerBase
{
    private const string UnknownClient =
        "The filter set names a client whose pull requests you cannot list. Select another client or none.";

    /// <summary>Lists the filter sets of the signed-in user, ordered by name.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The filter sets.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PullRequestFilterSetResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (store is null || service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var sets = await store.ListAsync(userId, ct);
        var listed = await this.ListedClientsAsync(ct);
        return this.Ok(sets.Select(set => PullRequestFilterSetResponse.From(set, listed)).ToList());
    }

    /// <summary>Saves a new filter set of the signed-in user.</summary>
    /// <remarks>A user holds at most 50 filter sets, and two sets of a user differ in their names, ignoring case.</remarks>
    /// <param name="request">The name and the filters.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The saved filter set.</response>
    /// <response code="400">The name or a filter is invalid, the client is not one the user can list, or the user holds 50 sets.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="409">Another filter set of the user has the same name.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPost]
    [ProducesResponseType(typeof(PullRequestFilterSetResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Create([FromBody] PullRequestFilterSetRequest? request, CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (store is null || service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var (name, filters, refusal, listed) = await this.CheckAsync(request, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var (change, set) = await store.CreateAsync(userId, name!, filters!, (clock ?? TimeProvider.System).GetUtcNow(), ct);
        return change switch
        {
            PullRequestFilterSetChange.Stored => this.StatusCode(StatusCodes.Status201Created, PullRequestFilterSetResponse.From(set!, listed)),
            PullRequestFilterSetChange.TooMany => this.BadRequest(
                new PullRequestFilterSetErrorResponse(
                    $"You already hold {PullRequestFilterSets.MaxSetsPerUser} filter sets. Delete one before you save another.")),
            _ => this.Conflict(new PullRequestFilterSetErrorResponse("You already have a filter set with this name.")),
        };
    }

    /// <summary>Changes the name and the filters of a filter set of the signed-in user.</summary>
    /// <param name="id">The filter set.</param>
    /// <param name="request">The name and the filters.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The changed filter set.</response>
    /// <response code="400">The name or a filter is invalid, or the client is not one the user can list.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="404">The user has no filter set with this identifier.</response>
    /// <response code="409">Another filter set of the user has the same name.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(PullRequestFilterSetResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Update(Guid id, [FromBody] PullRequestFilterSetRequest? request, CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (store is null || service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var (name, filters, refusal, listed) = await this.CheckAsync(request, ct);
        if (refusal is not null)
        {
            return refusal;
        }

        var (change, set) = await store.UpdateAsync(userId, id, name!, filters!, (clock ?? TimeProvider.System).GetUtcNow(), ct);
        return change switch
        {
            PullRequestFilterSetChange.Stored => this.Ok(PullRequestFilterSetResponse.From(set!, listed)),
            PullRequestFilterSetChange.NotFound => this.NotFound(new PullRequestFilterSetErrorResponse("The filter set does not exist.")),
            _ => this.Conflict(new PullRequestFilterSetErrorResponse("You already have a filter set with this name.")),
        };
    }

    /// <summary>Deletes a filter set of the signed-in user.</summary>
    /// <param name="id">The filter set.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The filter set was deleted.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="404">The user has no filter set with this identifier.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(PullRequestFilterSetErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (store is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return await store.DeleteAsync(userId, id, ct)
            ? this.NoContent()
            : this.NotFound(new PullRequestFilterSetErrorResponse("The filter set does not exist."));
    }

    private async Task<IReadOnlySet<Guid>> ListedClientsAsync(CancellationToken ct)
    {
        var caller = await PullRequestHubCallers.ResolveAsync(this.HttpContext, null, ct);
        return await service!.GetListedClientIdsAsync(caller.Caller, ct);
    }

    private async Task<(string? Name, PullRequestFilterSetFilters? Filters, IActionResult? Refusal, IReadOnlySet<Guid> Listed)> CheckAsync(
        PullRequestFilterSetRequest? request,
        CancellationToken ct)
    {
        var (name, filters, error) = PullRequestFilterSets.Normalize(request?.Name, request?.Filters?.ToFilters());
        if (error is not null)
        {
            return (null, null, this.BadRequest(new PullRequestFilterSetErrorResponse(error)), new HashSet<Guid>());
        }

        var listed = await this.ListedClientsAsync(ct);
        return filters!.ClientId is { } clientId && !listed.Contains(clientId)
            ? (null, null, this.BadRequest(new PullRequestFilterSetErrorResponse(UnknownClient)), listed)
            : (name, filters, null, listed);
    }
}

/// <summary>The filters of a filter set. Null members do not filter.</summary>
/// <param name="ClientId">The client whose pull requests the list shows.</param>
/// <param name="Search">The search text.</param>
/// <param name="States">The states to list; null lists the open and draft pull requests.</param>
/// <param name="Provider">The provider family.</param>
/// <param name="Owner">The owner, namespace or project of the repository.</param>
/// <param name="Repositories">The paths of the repositories.</param>
/// <param name="Authors">The logins of the authors.</param>
/// <param name="Vote">The combined vote.</param>
/// <param name="AreaPath">The Azure DevOps area path.</param>
/// <param name="Team">The identifier of the Azure DevOps team.</param>
public sealed record PullRequestFilterSetFiltersDto(
    Guid? ClientId,
    string? Search,
    IReadOnlyList<CodeReviewState>? States,
    ScmProvider? Provider,
    string? Owner,
    IReadOnlyList<string>? Repositories,
    IReadOnlyList<string>? Authors,
    PullRequestVoteSummary? Vote,
    string? AreaPath,
    string? Team)
{
    internal PullRequestFilterSetFilters ToFilters() =>
        new(this.ClientId, this.Search, this.States, this.Provider, this.Owner, this.Repositories, this.Authors, this.Vote, this.AreaPath, this.Team);

    internal static PullRequestFilterSetFiltersDto From(PullRequestFilterSetFilters filters) =>
        new(
            filters.ClientId,
            filters.Search,
            filters.States,
            filters.Provider,
            filters.Owner,
            filters.Repositories,
            filters.Authors,
            filters.Vote,
            filters.AreaPath,
            filters.Team);
}

/// <summary>The request to save or change a filter set.</summary>
/// <param name="Name">The name of the set, 1 to 100 characters.</param>
/// <param name="Filters">The filters; each text holds at most 256 characters.</param>
public sealed record PullRequestFilterSetRequest(string? Name, PullRequestFilterSetFiltersDto? Filters);

/// <summary>A filter set of the signed-in user.</summary>
/// <param name="Id">The identifier of the set.</param>
/// <param name="Name">The name of the set.</param>
/// <param name="Filters">The filters.</param>
/// <param name="ClientAvailable">
///     False when the set names a client whose pull requests the user can no longer list; the list then shows no pull
///     request for the set.
/// </param>
/// <param name="CreatedAt">When the user saved the set.</param>
/// <param name="UpdatedAt">When the user last changed the set.</param>
public sealed record PullRequestFilterSetResponse(
    Guid Id,
    string Name,
    PullRequestFilterSetFiltersDto Filters,
    bool ClientAvailable,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    internal static PullRequestFilterSetResponse From(PullRequestFilterSet set, IReadOnlySet<Guid> listedClients) =>
        new(
            set.Id,
            set.Name,
            PullRequestFilterSetFiltersDto.From(set.Filters),
            set.Filters.ClientId is not { } clientId || listedClients.Contains(clientId),
            set.CreatedAt,
            set.UpdatedAt);
}

/// <summary>The answer when a filter set cannot be saved, changed or deleted.</summary>
/// <param name="Error">What went wrong, and what the user needs to do.</param>
public sealed record PullRequestFilterSetErrorResponse(string Error);
