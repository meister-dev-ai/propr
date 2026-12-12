// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Api.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PlatformAdminElevation;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Web;
using Microsoft.AspNetCore.Mvc;

namespace MeisterDev.ProPR.Api.Features.PullRequestView;

/// <summary>
///     The PR view of one pull request: its clients, its overview, conversation, changed files and diffs in one client, the
///     state for polling and its review jobs.
/// </summary>
/// <remarks>
///     The PR view identifies a pull request by provider, host, repository and number, the identity by which the pull
///     request list merges the copies of several clients. A client is the context through which a user looks at the
///     pull request: ProPR checks access against the role of the user in that client and keeps reviews, retained data
///     and the temporary copy per client. ProPR reads the overview, the conversation, the changed files and their diffs
///     live with the source control connection of the client when the client covers the repository, and keeps a
///     temporary copy of the read.
/// </remarks>
[ApiController]
public sealed class PullRequestViewController(PullRequestViewService? service = null, PullRequestViewContentService? content = null)
    : ControllerBase
{
    private const string OverviewResource = "the overview of a pull request";
    private const string ThreadsResource = "the conversation of a pull request";
    private const string FilesResource = "the changed files of a pull request";
    private const string FileDiffResource = "the diff of a file of a pull request";
    private const string ReviewsResource = "the reviews of a pull request";
    private const string RevisionsResource = "the revisions of a pull request";
    private const string CommitsResource = "the commits of a pull request";
    private const string NotReached = "ProPR does not know this pull request in this client.";
    private const int DefaultPageSize = 20;
    private const string IdentityRequired = "provider, host, repository and number are required, and host must be an absolute address.";
    private const string MalformedComparison = "compareTo must be a full commit hash of 40 or 64 hexadecimal characters.";

    private const string UnknownComparison =
        "compareTo is neither the head commit of a completed ProPR review of this pull request in this client, nor the head commit of a reviewed mark of the caller, nor a revision of the pull request. Use lastReviewedHeadSha of the file list, lastMarkedHeadSha of the reviewed marks or a headSha of the revisions.";

    private const string MalformedCommit = "commit must be a full commit hash of 40 or 64 hexadecimal characters.";
    private const string CommitWithComparison = "commit and compareTo cannot be combined. A commit is compared with its first parent.";

    private const string UnknownCommit =
        "commit is not in the commit list of this pull request. Use a sha of the commits of the pull request.";

    private const string MalformedMarks =
        "headSha must be a full commit hash of 40 or 64 hexadecimal characters, and files must list 1 to 3,000 files, each once, with a path of 1 to 1,024 characters.";

    private const string TooManyMarks = "A user can mark at most 10,000 files of a pull request as reviewed.";

    private const string UnknownMarkRevision =
        "headSha is neither the current head commit nor a revision of the pull request. Load the file list again and mark the files at its revision.";

    private const string MarkRevisionUnreadable =
        "ProPR could not read the revisions of the pull request to check headSha. Try again later.";

    /// <summary>Lists the clients the caller reaches that reach the pull request.</summary>
    /// <remarks>
    ///     A client reaches a pull request when its pull request list lists the pull request or when it has a review job
    ///     of it. A user reaches the clients of their roles. A platform administrator reaches every client, and the answer
    ///     marks the clients whose content the administrator may read.
    /// </remarks>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The clients ordered by name, and the client the PR view opens when the link names none.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="503">The installation has no database, so there is no pull request list.</response>
    [HttpGet("pull-requests/view/clients")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestViewClientsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Clients([FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse() is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        PullRequestHubCaller caller;
        if (PlatformAdminContent.AppliesTo(this.HttpContext))
        {
            var readable = await PlatformAdminContent.ResolveReadableAsync(this.HttpContext, ct);
            caller = PullRequestHubCaller.PlatformAdministrator(
                readable.Where(grant => grant.Kind != ContentAccessKind.Refused).Select(grant => grant.ClientId).ToHashSet());
        }
        else
        {
            caller = PullRequestHubCaller.WithRoles(AuthHelpers.GetClientRoles(this.HttpContext));
        }

        var list = await service!.ListClientsAsync(caller, identity, ct);
        return this.Ok(PullRequestViewClientsResponse.From(list));
    }

    /// <summary>Maps the coordinates that a review job of the client records to the identity of the pull request.</summary>
    /// <remarks>
    ///     Old links to the PR view name a pull request by the coordinates of a review job. The newest review job of the
    ///     client at these coordinates gives the host: the host the job recorded, or the host of its scope coordinate when
    ///     it recorded none. Without such a job, the pull request list of the client gives the host when exactly one host
    ///     lists the repository with a pull request of that number. Scope, project and repository are compared without
    ///     case.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="scope">The scope coordinate, such as the organization address.</param>
    /// <param name="project">The project coordinate.</param>
    /// <param name="repository">The repository coordinate.</param>
    /// <param name="number">The number of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The identity of the pull request.</response>
    /// <response code="400">The repository or the number is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">
    ///     No review job of the client has these coordinates, and the pull request list of the client lists the pull
    ///     request on no host or on more than one.
    /// </response>
    /// <response code="503">The installation has no database, so there is no pull request list.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/resolve")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestIdentityResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Resolve(
        Guid clientId,
        [FromQuery] string? scope,
        [FromQuery] string? project,
        [FromQuery] string? repository,
        [FromQuery] int? number,
        CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(repository) || number is not > 0)
        {
            return this.BadRequest(new PullRequestViewErrorResponse("repository and number are required."));
        }

        var identity = await service!.ResolveLegacyAsync(clientId, scope, project, repository, number.Value, ct);
        return identity is null
            ? this.NotFound(new PullRequestViewErrorResponse("ProPR does not know this pull request in this client."))
            : this.Ok(PullRequestIdentityResponse.From(identity));
    }

    /// <summary>Returns the overview of the pull request in the client.</summary>
    /// <remarks>
    ///     When the client covers the repository, ProPR reads the title, the description, the state, the author, the
    ///     branches, the revision and the linked work items or issues live with the source control connection of the
    ///     client, or takes them from the temporary copy of a read within the last minute. The build status and the votes
    ///     come from the pull request list of the client. The overview also holds the latest review job, the block and the
    ///     pause of automatic reviews, and the revision that waits for a review. Without a live read, the description and
    ///     the linked items are empty, and the title, the state, the author, the branches and the head commit are fallback
    ///     values: those of the pull request list of the client, or, when the list does not contain the pull request, those
    ///     of the newest review job of the client, which holds no state.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The overview.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = OverviewResource)]
    [ProducesResponseType(typeof(PullRequestViewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Overview(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        if (content is not null)
        {
            var live = await content.GetOverviewAsync(clientId, identity, ct);
            return live is null ? this.NotFound(new PullRequestViewErrorResponse(NotReached)) : this.Ok(PullRequestViewResponse.From(live));
        }

        var overview = await service!.GetOverviewAsync(clientId, identity, ct);
        return overview is null ? this.NotFound(new PullRequestViewErrorResponse(NotReached)) : this.Ok(PullRequestViewResponse.From(overview));
    }

    /// <summary>Returns the state of the pull request in the client without content, for polling.</summary>
    /// <remarks>
    ///     The state holds the revision, the number of threads and comments, the newest activity, the read times and a
    ///     stamp that changes whenever the overview, a value of the pull request list or the review jobs, the revision or
    ///     the conversation changes. It reads the provider when the temporary copy is older than one minute and counts as a
    ///     view of the copy. For a platform administrator who may not read the content of
    ///     the client, ProPR reads no provider and returns the state of the copy as it is.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The state.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/state")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestViewStateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> State(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var readProvider = !PlatformAdminContent.AppliesTo(this.HttpContext) ||
                           await this.ContentGrantAsync(clientId, ct) is { Kind: not ContentAccessKind.Refused };
        var state = await content!.GetStateAsync(clientId, identity, readProvider, ct);
        return state is null ? this.NotFound(new PullRequestViewErrorResponse(NotReached)) : this.Ok(PullRequestViewStateResponse.From(state));
    }

    /// <summary>Returns the conversation of the pull request in the client.</summary>
    /// <remarks>
    ///     When the client covers the repository, ProPR reads the threads, the general comments, the review summaries and
    ///     the activity entries live with the source control connection of the client, or takes them from the temporary
    ///     copy of a read within the last minute. When ProPR cannot read live, the threads come from the data it retained
    ///     for the client, and <c>liveFailure</c> contains the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The conversation.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/threads")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = ThreadsResource)]
    [ProducesResponseType(typeof(PullRequestViewThreadsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Threads(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var threads = await content!.GetThreadsAsync(clientId, identity, ct);
        return threads is null ? this.NotFound(new PullRequestViewErrorResponse(NotReached)) : this.Ok(PullRequestViewThreadsResponse.From(threads));
    }

    /// <summary>Returns the changed files of the pull request in the client at its current revision.</summary>
    /// <remarks>
    ///     When the client covers the repository, ProPR reads the file list live with the source control connection of the
    ///     client, or takes it from the temporary copy, where it stays until the pull request has a new revision. Each file
    ///     carries its change type, the old path of a renamed file and, except on Azure DevOps, its line counts. With
    ///     <c>compareTo</c>, the list holds the files that changed since that commit, which must be the head commit of a
    ///     completed ProPR review of the pull request in the client. With <c>commit</c>, the list holds the files that one
    ///     commit of the pull request changes against its first parent; Forgejo lists no line counts and no renames for a
    ///     commit. When ProPR cannot read live, the list is empty and <c>liveFailure</c> contains the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="compareTo">
    ///     The commit to compare with: the head commit of a completed ProPR review or a revision of the pull request;
    ///     omitted for every change.
    /// </param>
    /// <param name="commit">
    ///     A commit of the commit list of the pull request, as a full hash, to list the changes of that commit; omitted for the
    ///     changes of the pull request. It cannot be combined with <c>compareTo</c>.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The file list.</response>
    /// <response code="400">
    ///     A part of the identity is missing, or <c>compareTo</c> is no commit hash, or neither a reviewed head commit nor a
    ///     revision of the pull request, or <c>commit</c> is no commit hash or not in the commit list of the pull request, or
    ///     the request names both <c>commit</c> and <c>compareTo</c>.
    /// </response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/files")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = FilesResource)]
    [ProducesResponseType(typeof(PullRequestViewFilesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Files(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromQuery] string? compareTo,
        [FromQuery] string? commit,
        CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        if (this.ReadChangeSelection(compareTo, commit, out var comparison, out var selected) is { } malformed)
        {
            return malformed;
        }

        var files = selected is null
            ? await content!.GetFilesAsync(AuthHelpers.GetUserId(this.HttpContext), clientId, identity, comparison, ct)
            : await content!.GetCommitFilesAsync(clientId, identity, selected, ct);
        return files switch
        {
            null => this.NotFound(new PullRequestViewErrorResponse(NotReached)),
            { Outcome: PullRequestViewChangesOutcome.UnknownComparison } => this.BadRequest(new PullRequestViewErrorResponse(UnknownComparison)),
            { Outcome: PullRequestViewChangesOutcome.UnknownCommit } => this.BadRequest(new PullRequestViewErrorResponse(UnknownCommit)),
            _ => this.Ok(PullRequestViewFilesResponse.From(files)),
        };
    }

    /// <summary>Returns the diff of one changed file of the pull request in the client.</summary>
    /// <remarks>
    ///     The request names the revision of the file list it holds. When the pull request has a new revision, ProPR
    ///     answers 409 with the code <c>revision_changed</c> and the current revision, and the caller loads the file list
    ///     again. The diff of a renamed file compares the old path with the new one. ProPR keeps a diff of up to 2 MiB in
    ///     the temporary copy and reads a larger one live on every request. When ProPR cannot read live, the answer has
    ///     the availability <c>ProviderUnavailable</c>, and <c>liveFailure</c> contains the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="revision">The key of the revision of the file list, as the file list returns it in <c>revisionKey</c>.</param>
    /// <param name="path">The path of the file, as the file list returns it in <c>filePath</c>.</param>
    /// <param name="compareTo">The commit to compare with, as for the file list.</param>
    /// <param name="commit">
    ///     The commit of the pull request whose change of the file the diff shows against its first parent, as for the file
    ///     list; omitted for the diff of the pull request. <c>revision</c> stays the key of the revision of the pull request.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The diff.</response>
    /// <response code="400">
    ///     A part of the identity, the revision or the path is missing, or <c>compareTo</c> is no commit hash or no reviewed
    ///     head commit, or <c>commit</c> is no commit hash or not in the commit list of the pull request, or the request names
    ///     both <c>commit</c> and <c>compareTo</c>.
    /// </response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">
    ///     The client does not reach the pull request, or the pull request or the commit does not change the file in this
    ///     revision.
    /// </response>
    /// <response code="409">The pull request has a new revision; the answer holds it.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/file-diff")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = FileDiffResource)]
    [ProducesResponseType(typeof(PullRequestViewFileDiffResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestViewRevisionChangedResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> FileDiff(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromQuery] string? revision,
        [FromQuery] string? path,
        [FromQuery] string? compareTo,
        [FromQuery] string? commit,
        CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        if (string.IsNullOrWhiteSpace(revision) || string.IsNullOrEmpty(path))
        {
            return this.BadRequest(new PullRequestViewErrorResponse("revision and path are required."));
        }

        if (this.ReadChangeSelection(compareTo, commit, out var comparison, out var selected) is { } malformed)
        {
            return malformed;
        }

        var diff = selected is null
            ? await content!.GetFileDiffAsync(AuthHelpers.GetUserId(this.HttpContext), clientId, identity, revision, path, comparison, ct)
            : await content!.GetCommitFileDiffAsync(clientId, identity, revision, selected, path, ct);
        return diff switch
        {
            null => this.NotFound(new PullRequestViewErrorResponse(NotReached)),
            { Outcome: PullRequestViewChangesOutcome.UnknownComparison } => this.BadRequest(new PullRequestViewErrorResponse(UnknownComparison)),
            { Outcome: PullRequestViewChangesOutcome.UnknownCommit } => this.BadRequest(new PullRequestViewErrorResponse(UnknownCommit)),
            { Outcome: PullRequestViewChangesOutcome.FileNotChanged } => this.NotFound(
                new PullRequestViewErrorResponse(
                    selected is null ? "The pull request does not change this file in this revision." : "The commit does not change this file.")),
            { Outcome: PullRequestViewChangesOutcome.RevisionChanged } => this.Conflict(
                new PullRequestViewRevisionChangedResponse(
                    "The pull request has a new revision. Load its changes again.",
                    "revision_changed",
                    PullRequestViewRevisionResponse.From(diff.Revision))),
            _ => this.Ok(PullRequestViewFileDiffResponse.From(diff, path)),
        };
    }

    /// <summary>Reads the overview and the conversation of the pull request from the provider again.</summary>
    /// <remarks>
    ///     A refresh makes the temporary copy stale and reads the provider at once. ProPR accepts one refresh per copy every
    ///     10 seconds. A platform administrator refreshes only a client whose content the administrator may read, because
    ///     a refresh reads content from the provider.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The state after the refresh.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="429">The copy was refreshed less than 10 seconds ago; the Retry-After header gives the seconds to wait.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpPost("clients/{clientId:guid}/pull-requests/view/refresh")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestViewStateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PullRequestViewRefreshRefusedResponse), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Refresh(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        if (PlatformAdminContent.AppliesTo(this.HttpContext) && await this.ContentGrantAsync(clientId, ct) is { Kind: ContentAccessKind.Refused } refused)
        {
            return PlatformAdminContent.Refusal(refused);
        }

        var refresh = await content!.RefreshAsync(clientId, identity, ct);
        if (refresh is null)
        {
            return this.NotFound(new PullRequestViewErrorResponse(NotReached));
        }

        if (refresh.RetryAfter is { } wait)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
            this.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return this.StatusCode(
                StatusCodes.Status429TooManyRequests,
                new PullRequestViewRefreshRefusedResponse(
                    "ProPR refreshed this pull request less than 10 seconds ago. Refresh again after the wait.", "refresh_too_soon", seconds));
        }

        return this.Ok(PullRequestViewStateResponse.From(refresh.State!));
    }

    /// <summary>Lists the iterations or commits of the pull request in the client, newest first.</summary>
    /// <remarks>
    ///     ProPR reads the iterations of an Azure DevOps pull request and the commits of a GitHub, GitLab or Forgejo pull
    ///     request live with the source control connection of the client, at most 250, and keeps the list in the temporary
    ///     copy until the pull request has a new revision. The file list accepts the head commit of each revision in
    ///     <c>compareTo</c>. When ProPR cannot read live, the list is empty, and <c>liveFailure</c> contains the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The revisions.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/revisions")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = RevisionsResource)]
    [ProducesResponseType(typeof(PullRequestViewRevisionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Revisions(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var revisions = await content!.GetRevisionsAsync(clientId, identity, ct);
        return revisions is null
            ? this.NotFound(new PullRequestViewErrorResponse(NotReached))
            : this.Ok(PullRequestViewRevisionsResponse.From(revisions));
    }

    /// <summary>Returns the commits of the pull request in the client, in the order of the provider.</summary>
    /// <remarks>
    ///     ProPR reads the commits live with the source control connection of the client, or takes them from the temporary
    ///     copy until the pull request has a new revision. Each commit carries its message, its author and, where the
    ///     provider lists them, its parents. The list holds at most 250 commits; <c>truncated</c> is set when the pull request
    ///     has more. The file list and the diff accept each commit in <c>commit</c> and then show the changes of that commit
    ///     against its first parent. The retained data of past reviews holds no commits, so when ProPR cannot read live, the
    ///     list is empty and <c>liveFailure</c> contains the reason.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The commits.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller has no role in the client, or a platform administrator has no elevation that covers it.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database, so there is no pull request list and no copy.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/commits")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.ClientRoute, Resource = CommitsResource)]
    [ProducesResponseType(typeof(PullRequestViewCommitsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Commits(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var commits = await content!.GetCommitsAsync(clientId, identity, ct);
        return commits is null
            ? this.NotFound(new PullRequestViewErrorResponse(NotReached))
            : this.Ok(PullRequestViewCommitsResponse.From(commits));
    }

    /// <summary>Returns the files that the calling user marked as reviewed on the pull request in the client.</summary>
    /// <remarks>
    ///     Each user reads only their own marks. A mark at the current head is valid. A mark at an earlier head commit with
    ///     a diff version stays valid while the file list of the pull request gives the file the same diff version, also
    ///     after a rebase or a force push. Azure DevOps, GitHub and GitLab list diff versions; Forgejo does not. A mark
    ///     without a diff version stays valid while the file did not change since its head commit, which ProPR reads as the
    ///     comparison of the file list, for the 10 newest such head commits. Otherwise, and when ProPR cannot read the file
    ///     list or the comparison, the mark is outdated. For a platform administrator, ProPR reads no provider, also during
    ///     an elevation, and the marks at earlier head commits are outdated. ProPR deletes the marks of a pull request 30
    ///     days after it was merged or closed.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The marks of the caller.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpGet("clients/{clientId:guid}/pull-requests/view/review-marks")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(typeof(PullRequestReviewMarksResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ReviewMarks(Guid clientId, [FromQuery] PullRequestViewIdentityQuery query, CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        // The status of a mark at an earlier head commit tells whether a file changed, so ProPR reads no provider for the
        // marks of a platform administrator, also during an elevation, whose reads the content rule records.
        var readProvider = !PlatformAdminContent.AppliesTo(this.HttpContext);
        var marks = await content!.GetReviewMarksAsync(userId, clientId, identity, readProvider, ct);
        return marks is null
            ? this.NotFound(new PullRequestViewErrorResponse(NotReached))
            : this.Ok(PullRequestReviewMarksResponse.From(marks));
    }

    /// <summary>Marks files of the pull request in the client as reviewed by the calling user, or removes their marks.</summary>
    /// <remarks>
    ///     The request names the head commit of the file list that the user marked the files in, which has to be the current
    ///     head or a revision in the revision list of the pull request. When it is the current head, ProPR stores the diff
    ///     version of each file from the file list of the pull request with the mark, so the mark stays valid while the pull
    ///     request changes the file in the same way, also after a rebase or a force push. A mark at an earlier head commit
    ///     has no diff version and stays valid while the file does not change after that commit. Marking a file again moves
    ///     its mark to the new head commit. A request that only removes marks needs no head commit check. For a platform
    ///     administrator, ProPR reads no provider and accepts only the head commit of the temporary copy.
    /// </remarks>
    /// <param name="clientId">The client.</param>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="request">The head commit and the files to mark or unmark.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">ProPR stored the change.</response>
    /// <response code="400">
    ///     A part of the identity is missing, the head commit is no commit hash or neither the current head nor a revision of
    ///     the pull request, ProPR could not read the revisions to check it, the request lists no file, more than 3,000
    ///     files, a file twice or an invalid path, or the user would hold more than 10,000 marks on the pull request.
    /// </response>
    /// <response code="401">The request is not authenticated, or it does not come from a user.</response>
    /// <response code="403">The caller has no role in the client.</response>
    /// <response code="404">The client does not reach the pull request.</response>
    /// <response code="503">The installation has no database.</response>
    [HttpPut("clients/{clientId:guid}/pull-requests/view/review-marks")]
    [TenantData(TenantDataAccess.Metadata)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SetReviewMarks(
        Guid clientId,
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromBody] PullRequestReviewMarksRequest request,
        CancellationToken ct)
    {
        if (this.Refuse(clientId, content) is { } refusal)
        {
            return refusal;
        }

        if (AuthHelpers.GetUserId(this.HttpContext) is not { } userId)
        {
            return this.Unauthorized();
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        if (!TryReadMarks(request, out var headSha, out var marked, out var unmarked))
        {
            return this.BadRequest(new PullRequestViewErrorResponse(MalformedMarks));
        }

        var readProvider = !PlatformAdminContent.AppliesTo(this.HttpContext);
        return await content!.SetReviewMarksAsync(userId, clientId, identity, headSha, marked, unmarked, readProvider, ct) switch
        {
            PullRequestReviewMarksUpdate.NotReached => this.NotFound(new PullRequestViewErrorResponse(NotReached)),
            PullRequestReviewMarksUpdate.TooManyMarks => this.BadRequest(new PullRequestViewErrorResponse(TooManyMarks)),
            PullRequestReviewMarksUpdate.UnknownRevision => this.BadRequest(new PullRequestViewErrorResponse(UnknownMarkRevision)),
            PullRequestReviewMarksUpdate.RevisionUnreadable => this.BadRequest(new PullRequestViewErrorResponse(MarkRevisionUnreadable)),
            _ => this.NoContent(),
        };
    }

    /// <summary>Lists the review jobs and thread passes of the pull request in every client the caller may read.</summary>
    /// <remarks>
    ///     A user reads the clients of their roles, and a platform administrator the clients of the System tenant and
    ///     the clients an elevation covers. A job or a thread pass counts when its provider family, repository, number and
    ///     host agree; its scope and project coordinates are not compared. A job or a pass without a stored host counts
    ///     for the host of its scope coordinate. The totals cover every job and every thread pass. The jobs come in pages,
    ///     newest first, and the answer lists the newest 50 thread passes.
    /// </remarks>
    /// <param name="query">The identity of the pull request.</param>
    /// <param name="clientId">The client whose memory records the answer holds.</param>
    /// <param name="page">The page of review jobs, from 1; 1 when omitted.</param>
    /// <param name="pageSize">The size of a page, from 1 to 100; 20 when omitted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The review jobs and thread passes.</response>
    /// <response code="400">A part of the identity is missing.</response>
    /// <response code="401">The request is not authenticated.</response>
    /// <response code="403">The caller may not read the requested client.</response>
    /// <response code="503">The installation has no database, so there is no pull request list.</response>
    [HttpGet("pull-requests/view/reviews")]
    [TenantData(TenantDataAccess.Content, Scope = ContentScopeSource.Action, Resource = ReviewsResource)]
    [ProducesResponseType(typeof(PullRequestViewReviewsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PullRequestViewErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ElevationRequiredResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Reviews(
        [FromQuery] PullRequestViewIdentityQuery query,
        [FromQuery] Guid? clientId,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        if (this.Refuse() is { } refusal)
        {
            return refusal;
        }

        if (query.ToIdentity() is not { } identity)
        {
            return this.BadRequest(new PullRequestViewErrorResponse(IdentityRequired));
        }

        var resolved = await PullRequestHubCallers.ResolveReadableAsync(this.HttpContext, clientId, ct);
        if (resolved.Refusal is not null)
        {
            return resolved.Refusal;
        }

        // The page is clamped so that the offset of its first job fits in an integer.
        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, PullRequestViewService.MaxPageSize);
        var currentPage = Math.Clamp(page ?? 1, 1, int.MaxValue / size);
        var reviews = await service!.ListReviewsAsync(resolved.Caller, identity, clientId, currentPage, size, ct);

        // The answer holds content of every client with a job or a pass, and the memory records of the requested
        // client, so each of these clients that an elevation covers counts as read.
        PlatformAdminContent.Use(
            this.HttpContext,
            resolved.Grants.Where(grant => reviews.Clients.Any(client => client.ClientId == grant.ClientId) ||
                                           grant.ClientId == reviews.Memories?.ClientId),
            ReviewsResource);
        return this.Ok(PullRequestViewReviewsResponse.From(reviews, currentPage, size));
    }

    // A comparison names a commit by its full hash: 40 characters for SHA-1 and 64 for SHA-256. The service compares it
    // with the head commits of the review jobs in lower case. An omitted comparison is valid and stays null.
    // The changes of the pull request take an optional comparison, and the changes of one commit take the commit, which
    // is compared with its first parent. A request names at most one of the two.
    private IActionResult? ReadChangeSelection(string? compareTo, string? commit, out string? comparison, out string? selected)
    {
        selected = null;
        if (!TryReadCommit(compareTo, out comparison))
        {
            return this.BadRequest(new PullRequestViewErrorResponse(MalformedComparison));
        }

        if (!TryReadCommit(commit, out selected))
        {
            return this.BadRequest(new PullRequestViewErrorResponse(MalformedCommit));
        }

        return selected is not null && comparison is not null ? this.BadRequest(new PullRequestViewErrorResponse(CommitWithComparison)) : null;
    }

    private static bool TryReadCommit(string? value, out string? commit)
    {
        commit = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
        return commit is null || (commit.Length is 40 or 64 && commit.All(char.IsAsciiHexDigit));
    }

    // A change of the marks names the head commit as a full hash and lists each file once, with a path that fits the
    // column of the marks. The paths stay as the file list gives them, without trimming.
    private static bool TryReadMarks(
        PullRequestReviewMarksRequest? request,
        out string headSha,
        out IReadOnlyCollection<string> marked,
        out IReadOnlyCollection<string> unmarked)
    {
        headSha = string.Empty;
        marked = [];
        unmarked = [];
        if (request?.Files is not { Count: > 0 and <= PullRequestReviewMarks.MaxFilesPerRequest } files ||
            !TryReadCommit(request.HeadSha, out var commit) || commit is null)
        {
            return false;
        }

        if (files.Any(file => file is null || string.IsNullOrEmpty(file.Path) || file.Path.Length > PullRequestViewCopyOptions.MaxFilePathLength) ||
            files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() != files.Count)
        {
            return false;
        }

        headSha = commit;
        marked = files.Where(file => file.Reviewed).Select(file => file.Path!).ToList();
        unmarked = files.Where(file => !file.Reviewed).Select(file => file.Path!).ToList();
        return true;
    }

    // The grant of the calling platform administrator for the client, or null when the client does not exist.
    private async Task<ContentAccessGrant?> ContentGrantAsync(Guid clientId, CancellationToken ct) =>
        (await PlatformAdminContent.ResolveAsync(this.HttpContext, [clientId], ct)).FirstOrDefault(grant => grant.ClientId == clientId);

    // The endpoints of the live view need the content service as well, which exists only with a database.
    private IActionResult? Refuse(Guid clientId, PullRequestViewContentService? required) =>
        this.Refuse(clientId) ?? (required is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null);

    // Every endpoint needs a signed-in user or a platform administrator and the database. With a client, the user needs
    // a role in it; a platform administrator passes, and the content filter applies the elevation rule to the content
    // endpoints.
    private IActionResult? Refuse(Guid? clientId = null)
    {
        if (AuthHelpers.GetUserId(this.HttpContext) is null && !AuthHelpers.IsAdmin(this.HttpContext))
        {
            return this.Unauthorized();
        }

        if (clientId is { } client && AuthHelpers.RequireClientRole(this.HttpContext, client, ClientRole.ClientViewer) is { } forbidden)
        {
            return forbidden;
        }

        return service is null ? this.StatusCode(StatusCodes.Status503ServiceUnavailable) : null;
    }
}
