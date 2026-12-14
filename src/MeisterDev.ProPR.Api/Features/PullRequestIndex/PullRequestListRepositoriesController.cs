// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestIndex;

/// <summary>The repositories of an SCM connection of a client that the pull request list shows.</summary>
/// <remarks>
///     The pull request list reads only the selected repositories. A connection without a selection adds no pull request
///     to the list. The options come from the repository discovery of the provider, which runs when these endpoints are
///     called; the index reads the stored selection and makes no discovery request.
/// </remarks>
[ApiController]
[Route("clients/{clientId:guid}/provider-connections/{connectionId:guid}/pull-request-list")]
[TenantData(TenantDataAccess.Metadata)]
public sealed class PullRequestListRepositoriesController(PullRequestListRepositoryService? service = null) : ControllerBase
{
    /// <summary>Reads the repositories of the connection that the pull request list shows.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="connectionId">Provider-connection identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The selected repositories.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks required client access.</response>
    /// <response code="404">Client provider connection not found.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet]
    [ProducesResponseType(typeof(PullRequestListSelectionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Get(Guid clientId, Guid connectionId, CancellationToken ct = default) =>
        this.RunAsync(
            clientId, ClientRole.ClientViewer, async selections =>
            {
                var selection = await selections.GetAsync(clientId, connectionId, ct);
                return new PullRequestListSelectionResponse(
                    selection.ProjectLabel, selection.Repositories.Select(PullRequestListRepositoryResponse.From).ToList());
            });

    /// <summary>Lists the projects of an organization scope, for a provider with projects such as Azure DevOps.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="connectionId">Provider-connection identifier.</param>
    /// <param name="scopeId">Provider-scope identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The projects.</response>
    /// <response code="400">The scope has no projects, or the provider refused the listing.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks required client access.</response>
    /// <response code="404">Client provider connection or scope not found.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("scopes/{scopeId:guid}/projects")]
    [ProducesResponseType(typeof(IReadOnlyList<ScmDiscoveryProjectOption>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetProjects(Guid clientId, Guid connectionId, Guid scopeId, CancellationToken ct = default) =>
        this.RunAsync(clientId, ClientRole.ClientAdministrator, async selections => await selections.GetProjectsAsync(clientId, connectionId, scopeId, ct));

    /// <summary>Lists the repositories of a scope, or of one project of the scope, with their selection.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="connectionId">Provider-connection identifier.</param>
    /// <param name="scopeId">Provider-scope identifier.</param>
    /// <param name="projectId">The project, required for a provider with projects.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The repositories.</response>
    /// <response code="400">The scope needs a project, or the provider refused the listing.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks required client access.</response>
    /// <response code="404">Client provider connection, scope or project not found.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("scopes/{scopeId:guid}/repositories")]
    [ProducesResponseType(typeof(IReadOnlyList<PullRequestListRepositoryOptionResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetRepositories(
        Guid clientId,
        Guid connectionId,
        Guid scopeId,
        [FromQuery] string? projectId,
        CancellationToken ct = default) =>
        this.RunAsync(
            clientId, ClientRole.ClientAdministrator, async selections =>
                (await selections.GetOptionsAsync(clientId, connectionId, scopeId, projectId, ct))
                .Select(option => new PullRequestListRepositoryOptionResponse(
                    option.Repository.RepositoryId, option.Repository.DisplayPath, option.Repository.RepositoryName, option.IsSelected))
                .ToList());

    /// <summary>
    ///     Replaces the selected repositories of a scope, or of one project of the scope, with the given repositories. The
    ///     selections of the other projects of the scope stay.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="connectionId">Provider-connection identifier.</param>
    /// <param name="scopeId">Provider-scope identifier.</param>
    /// <param name="request">The project and the repositories to select.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The selected repositories of the connection after the change.</response>
    /// <response code="400">A repository is not in the scope, the scope needs a project, or the provider refused the listing.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks required client access.</response>
    /// <response code="404">Client provider connection, scope or project not found.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPut("scopes/{scopeId:guid}/repositories")]
    [ProducesResponseType(typeof(IReadOnlyList<PullRequestListRepositoryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> PutRepositories(
        Guid clientId,
        Guid connectionId,
        Guid scopeId,
        [FromBody] PullRequestListRepositoriesRequest request,
        CancellationToken ct = default) =>
        this.RunAsync(
            clientId, ClientRole.ClientAdministrator, async selections =>
                (await selections.SelectAsync(clientId, connectionId, scopeId, request.ProjectId, request.RepositoryIds ?? [], ct))
                .Select(PullRequestListRepositoryResponse.From)
                .ToList());

    /// <summary>Removes one repository from the pull request list.</summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="connectionId">Provider-connection identifier.</param>
    /// <param name="selectionId">The identifier of the selected repository.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The repository was removed.</response>
    /// <response code="401">Missing or invalid credentials.</response>
    /// <response code="403">Caller lacks required client access.</response>
    /// <response code="404">The repository is not selected for this connection.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpDelete("repositories/{selectionId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DeleteRepository(Guid clientId, Guid connectionId, Guid selectionId, CancellationToken ct = default)
    {
        var auth = AuthHelpers.RequireClientRole(this.HttpContext, clientId, ClientRole.ClientAdministrator);
        if (auth is not null)
        {
            return auth;
        }

        if (service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return await service.RemoveAsync(clientId, connectionId, selectionId, ct) ? this.NoContent() : this.NotFound();
    }

    // The provider listing fails with the provider's own exceptions, such as a refused credential; the answer gives the
    // administrator a message to act on and does not pass the provider's text on.
    private async Task<IActionResult> RunAsync(Guid clientId, ClientRole role, Func<PullRequestListRepositoryService, Task<object>> operation)
    {
        var auth = AuthHelpers.RequireClientRole(this.HttpContext, clientId, role);
        if (auth is not null)
        {
            return auth;
        }

        if (service is null)
        {
            return this.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            return this.Ok(await operation(service));
        }
        catch (KeyNotFoundException)
        {
            return this.NotFound(new { error = "The connection, scope or project was not found." });
        }
        catch (ArgumentException ex)
        {
            return this.BadRequest(new { error = ex.Message.Split(" (Parameter", 2)[0] });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return this.BadRequest(new { error = "The repositories could not be listed. Check the access of the connection to the scope." });
        }
    }
}

/// <summary>The repositories of a connection that the pull request list shows.</summary>
/// <param name="ProjectLabel">The name of the project level of the provider, or null when the provider has no projects.</param>
/// <param name="Repositories">The selected repositories.</param>
public sealed record PullRequestListSelectionResponse(string? ProjectLabel, IReadOnlyList<PullRequestListRepositoryResponse> Repositories);

/// <summary>A repository selected for the pull request list.</summary>
/// <param name="Id">The identifier of the selection.</param>
/// <param name="ScopeId">The scope of the connection that reaches the repository.</param>
/// <param name="ProjectKey">The project of the repository for a provider with projects, otherwise the owner.</param>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="DisplayPath">The path of the repository as the list shows it.</param>
public sealed record PullRequestListRepositoryResponse(Guid Id, Guid ScopeId, string ProjectKey, string RepositoryId, string DisplayPath)
{
    internal static PullRequestListRepositoryResponse From(PullRequestListSelection selection) =>
        new(
            selection.Id, selection.Repository.ScopeId, selection.Repository.ProviderProjectKey, selection.Repository.RepositoryId,
            selection.Repository.DisplayPath);
}

/// <summary>A repository of a scope that can be selected for the pull request list.</summary>
/// <param name="RepositoryId">The provider identifier of the repository.</param>
/// <param name="DisplayPath">The path of the repository as the list shows it.</param>
/// <param name="Name">The name of the repository.</param>
/// <param name="IsSelected">Whether the pull request list shows the repository.</param>
public sealed record PullRequestListRepositoryOptionResponse(string RepositoryId, string DisplayPath, string Name, bool IsSelected);

/// <summary>The repositories of a scope, or of one project of the scope, to select for the pull request list.</summary>
/// <param name="ProjectId">The project, required for a provider with projects.</param>
/// <param name="RepositoryIds">The provider identifiers of the repositories; an empty list removes the selection.</param>
public sealed record PullRequestListRepositoriesRequest(string? ProjectId, IReadOnlyList<string>? RepositoryIds);
