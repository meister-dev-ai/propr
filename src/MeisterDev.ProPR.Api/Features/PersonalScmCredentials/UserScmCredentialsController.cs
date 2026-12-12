// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PersonalScmCredentials;

/// <summary>Personal source-control tokens of the signed-in user.</summary>
/// <remarks>
///     ProPR uses a personal token only to post comments with the user's own account, on pull requests of the
///     user's clients. A token is stored for a host and organization that one of those clients covers, and only when
///     the client's tenant permits personal tokens. No response contains a token.
/// </remarks>
[ApiController]
[Route("users/me/scm-credentials")]
[TenantData(TenantDataAccess.None)]
public sealed class UserScmCredentialsController(PersonalScmCredentialService service) : ControllerBase
{
    /// <summary>Lists the hosts and organizations for which the user may store a personal token.</summary>
    /// <response code="200">Whether a tenant permits personal tokens, and the hosts and organizations of the user's clients.</response>
    /// <response code="401">The request is not authenticated.</response>
    [HttpGet("options")]
    [ProducesResponseType(typeof(PersonalScmCredentialOptionsResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOptions(CancellationToken ct)
    {
        if (this.RequireUser() is not { } _)
        {
            return this.Unauthorized();
        }

        var options = await service.GetOptionsAsync(this.AccessibleClientIds(), ct);
        return this.Ok(PersonalScmCredentialOptionsResponse.From(options));
    }

    /// <summary>Lists the personal tokens of the user, without the tokens.</summary>
    /// <response code="200">The stored tokens, newest first.</response>
    /// <response code="401">The request is not authenticated.</response>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PersonalScmCredentialResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        var credentials = await service.ListAsync(userId, ct);
        return this.Ok(credentials.Select(PersonalScmCredentialResponse.From).ToList());
    }

    /// <summary>Checks a token against a host and organization without storing it.</summary>
    /// <param name="request">The host, organization and token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The account of the token and the repositories of the organization that it reaches.</response>
    /// <response code="400">The request is incomplete, or the provider refused the token.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">No client of the user covers the organization in a tenant that permits personal tokens.</response>
    /// <response code="502">ProPR could not reach the host, so the host did not check the token.</response>
    [HttpPost("check")]
    [ProducesResponseType(typeof(PersonalScmTokenCheckResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Check([FromBody] CheckPersonalScmTokenRequest request, CancellationToken ct)
    {
        if (this.RequireUser() is not { } _)
        {
            return this.Unauthorized();
        }

        return await this.RunAsync(async () =>
        {
            var check = await service.CheckAsync(
                this.AccessibleClientIds(),
                request.Provider,
                request.HostBaseUrl,
                request.ScopePath,
                request.Token,
                ct);
            return this.Ok(PersonalScmTokenCheckResponse.From(check));
        });
    }

    /// <summary>Checks a token and stores it when the provider accepts it.</summary>
    /// <param name="request">The token, its label, host, organization and repository selection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="201">The stored token, without the token itself.</response>
    /// <response code="400">The request is incomplete, the provider refused the token, or a selected repository is out of reach.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">No client of the user covers the organization in a tenant that permits personal tokens.</response>
    /// <response code="502">ProPR could not reach the host, so the host did not check the token.</response>
    [HttpPost]
    [ProducesResponseType(typeof(PersonalScmCredentialResponse), StatusCodes.Status201Created)]
    public async Task<IActionResult> Create([FromBody] CreatePersonalScmCredentialRequest request, CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        if (request.RepositorySelection is not { } selection || !Enum.IsDefined(selection))
        {
            return this.MissingRepositorySelection();
        }

        return await this.RunAsync(async () =>
        {
            var created = await service.CreateAsync(
                userId,
                this.AccessibleClientIds(),
                new PersonalScmCredentialCreateRequest(
                    request.Provider,
                    request.HostBaseUrl,
                    request.ScopePath,
                    request.DisplayName,
                    request.Token,
                    selection,
                    request.RepositoryIds ?? []),
                ct);
            return this.StatusCode(StatusCodes.Status201Created, PersonalScmCredentialResponse.From(created));
        });
    }

    /// <summary>Changes the label and repository selection of a stored token, and replaces the token when one is sent.</summary>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="request">The new label, selection and optional replacement token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The changed token, without the token itself.</response>
    /// <response code="400">The request is incomplete, the provider refused the token, or a selected repository is out of reach.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">None of the user's clients still permits a personal token for the organization of the token.</response>
    /// <response code="404">The user has no such token.</response>
    /// <response code="409">The token was replaced while ProPR checked it, so the change was not saved.</response>
    /// <response code="502">ProPR could not reach the host, so the host did not check the token.</response>
    [HttpPut("{credentialId:guid}")]
    [ProducesResponseType(typeof(PersonalScmCredentialResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(Guid credentialId, [FromBody] UpdatePersonalScmCredentialRequest request, CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        if (request.RepositorySelection is not { } selection || !Enum.IsDefined(selection))
        {
            return this.MissingRepositorySelection();
        }

        return await this.RunAsync(async () =>
        {
            var updated = await service.UpdateAsync(
                userId,
                this.AccessibleClientIds(),
                credentialId,
                new PersonalScmCredentialUpdateRequest(
                    request.DisplayName,
                    selection,
                    request.RepositoryIds ?? [],
                    string.IsNullOrWhiteSpace(request.Token) ? null : request.Token),
                ct);
            return this.Ok(PersonalScmCredentialResponse.From(updated));
        });
    }

    /// <summary>Asks the provider again whether it accepts a stored token, and records the answer.</summary>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The token with the result of the verification in its verification fields.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">None of the user's clients still permits a personal token for the organization of the token.</response>
    /// <response code="404">The user has no such token.</response>
    /// <response code="502">ProPR could not reach the host, so the host did not check the token.</response>
    [HttpPost("{credentialId:guid}/verify")]
    [ProducesResponseType(typeof(PersonalScmCredentialResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Verify(Guid credentialId, CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        return await this.RunAsync(async () =>
            this.Ok(PersonalScmCredentialResponse.From(await service.VerifyAsync(userId, this.AccessibleClientIds(), credentialId, ct))));
    }

    /// <summary>Lists the repositories of the organization that a stored token reaches.</summary>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The account of the token and the repositories it reaches.</response>
    /// <response code="400">The provider refused the token.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">None of the user's clients still permits a personal token for the organization of the token.</response>
    /// <response code="404">The user has no such token.</response>
    /// <response code="502">ProPR could not reach the host, so the host did not check the token.</response>
    [HttpGet("{credentialId:guid}/repositories")]
    [ProducesResponseType(typeof(PersonalScmTokenCheckResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRepositories(Guid credentialId, CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        return await this.RunAsync(async () =>
            this.Ok(PersonalScmTokenCheckResponse.From(await service.ListRepositoriesAsync(userId, this.AccessibleClientIds(), credentialId, ct))));
    }

    /// <summary>Deletes a stored token.</summary>
    /// <param name="credentialId">The stored token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">The token is deleted.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="404">The user has no such token.</response>
    [HttpDelete("{credentialId:guid}")]
    public async Task<IActionResult> Delete(Guid credentialId, CancellationToken ct)
    {
        if (this.RequireUser() is not { } userId)
        {
            return this.Unauthorized();
        }

        return await this.RunAsync(async () =>
        {
            await service.DeleteAsync(userId, credentialId, ct);
            return this.NoContent();
        });
    }

    private Guid? RequireUser() => AuthHelpers.GetUserId(this.HttpContext);

    // The selection has no safe default: an omitted value read as All would widen the repositories a token covers,
    // so a request without it is refused.
    private BadRequestObjectResult MissingRepositorySelection() =>
        this.BadRequest(new { error = "Choose whether the token covers every repository of the organization or selected repositories." });

    // A platform administrator reaches every client; everyone else reaches the clients of their roles, including
    // viewers: a viewer reads a client's pull requests and may comment on them with their own account.
    private IReadOnlyCollection<Guid>? AccessibleClientIds() =>
        AuthHelpers.IsAdmin(this.HttpContext)
            ? null
            : AuthHelpers.GetClientRoles(this.HttpContext).Keys.ToList();

    private async Task<IActionResult> RunAsync(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PersonalScmCredentialException ex)
        {
            return ex.Failure switch
            {
                PersonalScmCredentialFailure.NotFound => this.NotFound(new { error = ex.Message }),
                PersonalScmCredentialFailure.NotPermitted or PersonalScmCredentialFailure.UnknownTarget =>
                    this.StatusCode(StatusCodes.Status403Forbidden, new { error = ex.Message }),
                PersonalScmCredentialFailure.HostUnreachable => this.StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message }),
                PersonalScmCredentialFailure.Conflict => this.Conflict(new { error = ex.Message }),
                _ => this.BadRequest(new { error = ex.Message }),
            };
        }
    }
}

/// <summary>Request to check a token without storing it.</summary>
/// <param name="Provider">The provider family of the host.</param>
/// <param name="HostBaseUrl">The address of the host.</param>
/// <param name="ScopePath">The organization.</param>
/// <param name="Token">The token.</param>
public sealed record CheckPersonalScmTokenRequest(ScmProvider Provider, string HostBaseUrl, string ScopePath, string Token)
{
    /// <summary>Renders the request without the token.</summary>
    public override string ToString() => $"{nameof(CheckPersonalScmTokenRequest)} {{ Provider = {this.Provider}, ScopePath = {this.ScopePath} }}";
}

/// <summary>Request to store a token.</summary>
/// <param name="Provider">The provider family of the host.</param>
/// <param name="HostBaseUrl">The address of the host.</param>
/// <param name="ScopePath">The organization.</param>
/// <param name="DisplayName">The label of the token.</param>
/// <param name="Token">The token.</param>
/// <param name="RepositorySelection">
///     Whether the token covers every repository of the organization or a selection. Required; a request without it
///     is refused.
/// </param>
/// <param name="RepositoryIds">The provider identifiers of the selected repositories.</param>
public sealed record CreatePersonalScmCredentialRequest(
    ScmProvider Provider,
    string HostBaseUrl,
    string ScopePath,
    string DisplayName,
    string Token,
    PersonalScmRepositorySelection? RepositorySelection,
    IReadOnlyList<string>? RepositoryIds)
{
    /// <summary>Renders the request without the token.</summary>
    public override string ToString() =>
        $"{nameof(CreatePersonalScmCredentialRequest)} {{ Provider = {this.Provider}, ScopePath = {this.ScopePath}, DisplayName = {this.DisplayName} }}";
}

/// <summary>Request to change a stored token.</summary>
/// <param name="DisplayName">The new label of the token.</param>
/// <param name="RepositorySelection">
///     Whether the token covers every repository of the organization or a selection. Required; a request without it
///     is refused, so that a request that changes only the label cannot widen the coverage.
/// </param>
/// <param name="RepositoryIds">The provider identifiers of the selected repositories.</param>
/// <param name="Token">A replacement token, or null or empty to keep the stored one.</param>
public sealed record UpdatePersonalScmCredentialRequest(
    string DisplayName,
    PersonalScmRepositorySelection? RepositorySelection,
    IReadOnlyList<string>? RepositoryIds,
    string? Token)
{
    /// <summary>Renders the request without the token.</summary>
    public override string ToString() =>
        $"{nameof(UpdatePersonalScmCredentialRequest)} {{ DisplayName = {this.DisplayName}, ReplacesToken = {!string.IsNullOrWhiteSpace(this.Token)} }}";
}

/// <summary>One repository a personal token reaches or covers.</summary>
public sealed record PersonalScmRepositoryResponse(string ExternalRepositoryId, string ProjectPath, string DisplayName)
{
    internal static PersonalScmRepositoryResponse From(PersonalScmRepository repository) =>
        new(repository.ExternalRepositoryId, repository.ProjectPath, repository.DisplayName);
}

/// <summary>A stored personal token, without the token.</summary>
public sealed record PersonalScmCredentialResponse(
    Guid Id,
    ScmProvider Provider,
    string HostBaseUrl,
    string ScopePath,
    string DisplayName,
    string AccountLogin,
    PersonalScmRepositorySelection RepositorySelection,
    IReadOnlyList<PersonalScmRepositoryResponse> Repositories,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastVerifiedAt,
    string? LastVerificationError)
{
    internal static PersonalScmCredentialResponse From(PersonalScmCredentialDto credential) =>
        new(
            credential.Id,
            credential.Provider,
            credential.HostBaseUrl,
            credential.ScopePath,
            credential.DisplayName,
            credential.AccountLogin,
            credential.RepositorySelection,
            credential.Repositories.Select(PersonalScmRepositoryResponse.From).ToList(),
            credential.CreatedAt,
            credential.UpdatedAt,
            credential.LastVerifiedAt,
            credential.LastVerificationError);
}

/// <summary>The account of a token and the repositories of its organization that it reaches.</summary>
public sealed record PersonalScmTokenCheckResponse(string AccountLogin, IReadOnlyList<PersonalScmRepositoryResponse> Repositories)
{
    internal static PersonalScmTokenCheckResponse From(PersonalScmTokenCheck check) =>
        new(check.AccountLogin, check.Repositories.Select(PersonalScmRepositoryResponse.From).ToList());
}

/// <summary>An organization for which the user may store a personal token.</summary>
public sealed record PersonalScmTargetScopeResponse(string ScopePath, string DisplayName);

/// <summary>A host that one of the user's clients connects to, with the organizations it covers.</summary>
public sealed record PersonalScmTargetResponse(ScmProvider Provider, string HostBaseUrl, IReadOnlyList<PersonalScmTargetScopeResponse> Scopes);

/// <summary>Whether the user may store personal tokens, and for which hosts and organizations.</summary>
public sealed record PersonalScmCredentialOptionsResponse(bool PersonalTokensPermitted, IReadOnlyList<PersonalScmTargetResponse> Targets)
{
    internal static PersonalScmCredentialOptionsResponse From(PersonalScmCredentialOptions options) =>
        new(
            options.PersonalTokensPermitted,
            options.Targets
                .Select(target => new PersonalScmTargetResponse(
                    target.Provider,
                    target.HostBaseUrl,
                    target.Scopes.Select(scope => new PersonalScmTargetScopeResponse(scope.ScopePath, scope.DisplayName)).ToList()))
                .ToList());
}
