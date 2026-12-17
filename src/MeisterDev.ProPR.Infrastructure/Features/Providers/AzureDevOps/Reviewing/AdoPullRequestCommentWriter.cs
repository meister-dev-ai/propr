// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>Writes, edits and deletes comments and sets thread statuses on an Azure DevOps pull request with a user's personal token.</summary>
/// <remarks>
///     A general comment starts a thread without a file context, and a reply is a comment in the thread. Every status of
///     the Azure DevOps web interface can be set. An edit and a deletion address the comment in its thread; the thread
///     keeps its status and file context when its first comment is deleted. ProPR opens a connection with the personal
///     token for one write and disposes it afterwards, so the token does not stay in memory.
/// </remarks>
internal sealed class AdoPullRequestCommentWriter(
    VssConnectionFactory connectionFactory,
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository) : IPullRequestCommentWriter
{
    private const string ProviderName = "Azure DevOps";

    private const string PermissionAdvice =
        "Commenting needs a token with the scope Code (read and write) and an account with the permission Contribute to pull requests on the repository.";

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public PullRequestCommentCapabilities Capabilities { get; } = new(PullRequestThreadStatuses.All)
    {
        EditableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
        DeletableKinds = PullRequestCommentCapabilities.GeneralAndFileThreads,
    };

    /// <summary>
    ///     Opens the Git client of a personal token for an organization address and returns it with the identity of the
    ///     token. Tests replace it to avoid a real connection.
    /// </summary>
    internal Func<string, string, CancellationToken, Task<PersonalSession>>? PersonalSessionResolver { get; set; }

    /// <summary>Returns the identity of the connection of the target. Tests replace it to avoid a real connection.</summary>
    internal Func<PullRequestViewTarget, CancellationToken, Task<Guid?>>? ConnectionIdentityResolver { get; set; }

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> PostGeneralAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        string body,
        CancellationToken ct)
    {
        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var created = await RunAsync(
                session.Client,
                () => AdoCommentTransport.CreateGeneralThreadAsync(session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, body, ct),
                "post the comment",
                ct)
            .ConfigureAwait(false);
        var commentId = created?.Comments?.FirstOrDefault(comment => comment.Id > 0)?.Id;
        return created is { Id: > 0 } && commentId is { } id
            ? new PullRequestCommentWritten(id.ToString(CultureInfo.InvariantCulture), created.Id.ToString(CultureInfo.InvariantCulture))
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Azure DevOps resolves a thread on a file through the change of the file in an iteration, so the writer reads
    ///     the changes of the iteration of the anchor and takes the change tracking id of the file. The thread is pinned to
    ///     the diff from iteration 1 to that iteration, which is the diff of all changes that the PR view shows.
    /// </remarks>
    public async Task<PullRequestCommentWritten> PostFileThreadAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestLineAnchor anchor,
        string body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.Revision.Iteration is not { } iteration || iteration is <= 0 or > short.MaxValue)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The revision of the comment has no Azure DevOps iteration.");
        }

        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        IReadOnlyList<GitPullRequestChange> changes;
        try
        {
            changes = await RunAsync(
                    session.Client,
                    () => AdoPullRequestIterationChangePager.LoadAllAsync(
                        (top, skip, token) => session.Client.GetPullRequestIterationChangesAsync(
                            target.ProviderProjectKey, target.RepositoryId, target.Number, iteration, top, skip, null, cancellationToken: token),
                        ct),
                    "read the changes of the pull request",
                    ct)
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception) when (exception.Failure == PullRequestWriteFailure.Unconfirmed)
        {
            // Only the read failed, so the comment was not sent and the user can post it again.
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Unavailable,
                "Azure DevOps did not list the changes of the pull request.",
                providerStatus: exception.ProviderStatus,
                innerException: exception);
        }

        if (!AdoCommentPoster.BuildChangeTrackingIds(changes).TryGetValue(FilePath(anchor.Path), out var changeTrackingId))
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.AnchorRefused,
                "Azure DevOps lists no change of this file in the iteration. Load the changes again and choose the line.");
        }

        var (threadContext, pullRequestThreadContext) = BuildFileThreadContexts(anchor, changeTrackingId, iteration);
        GitPullRequestCommentThread created;
        try
        {
            created = await RunAsync(
                    session.Client,
                    () => AdoCommentTransport.CreateFileThreadAsync(
                        session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, body, threadContext, pullRequestThreadContext, ct),
                    "post the comment",
                    ct)
                .ConfigureAwait(false);
        }
        catch (PullRequestWriteException exception) when (IsRefusedPosition(exception))
        {
            throw PullRequestWriteFailures.AnchorRefused(ProviderName, exception.ProviderStatus!.Value);
        }

        var commentId = created?.Comments?.FirstOrDefault(comment => comment.Id > 0)?.Id;
        return created is { Id: > 0 } && commentId is { } id
            ? new PullRequestCommentWritten(id.ToString(CultureInfo.InvariantCulture), created.Id.ToString(CultureInfo.InvariantCulture))
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <summary>
    ///     The thread context of a comment on lines: the path with a leading slash and the start and end positions on the
    ///     right file for the new side or on the left file for the old side.
    /// </summary>
    /// <remarks>
    ///     The path is the path of the file at the head also for the left file of a renamed file, because the change
    ///     tracking id names the change of the file, whose item path is the path at the head and whose original path is
    ///     the path at the base. An offset is the column of a position from 1, and 1 without a selection.
    /// </remarks>
    /// <param name="anchor">The checked lines.</param>
    /// <param name="changeTrackingId">The change tracking id of the file in the iteration.</param>
    /// <param name="iteration">The iteration of the anchor.</param>
    internal static (CommentThreadContext ThreadContext, GitPullRequestCommentThreadContext PullRequestThreadContext) BuildFileThreadContexts(
        PullRequestLineAnchor anchor,
        int changeTrackingId,
        int iteration)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var start = new CommentPosition { Line = anchor.StartLine ?? anchor.Line, Offset = anchor.StartColumn ?? 1 };
        var end = new CommentPosition { Line = anchor.Line, Offset = anchor.EndColumn ?? 1 };
        var threadContext = anchor.Side == PullRequestDiffSide.Old
            ? new CommentThreadContext { FilePath = FilePath(anchor.Path), LeftFileStart = start, LeftFileEnd = end }
            : new CommentThreadContext { FilePath = FilePath(anchor.Path), RightFileStart = start, RightFileEnd = end };
        var pullRequestThreadContext = new GitPullRequestCommentThreadContext
        {
            ChangeTrackingId = changeTrackingId,
            IterationContext = new CommentIterationContext { FirstComparingIteration = 1, SecondComparingIteration = (short)iteration },
        };
        return (threadContext, pullRequestThreadContext);
    }

    /// <inheritdoc />
    public async Task<PullRequestCommentWritten> ReplyAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string body,
        CancellationToken ct)
    {
        var threadId = RequireThreadId(thread);
        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var created = await RunAsync(
                session.Client,
                () => AdoCommentTransport.CreateReplyAsync(session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, threadId, body, ct),
                "post the reply",
                ct)
            .ConfigureAwait(false);
        return created is { Id: > 0 }
            ? new PullRequestCommentWritten(created.Id.ToString(CultureInfo.InvariantCulture), thread.ThreadId)
            : throw PullRequestWriteFailures.NoConfirmation(ProviderName);
    }

    /// <inheritdoc />
    public async Task SetStatusAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        string status,
        CancellationToken ct)
    {
        var threadId = RequireThreadId(thread);

        // The status names of the PR view are the names of the Azure DevOps statuses. A name outside them would become
        // the status Unknown, so it is refused before any request.
        if (PullRequestThreadStatuses.Canonical(status) is null ||
            !Enum.TryParse<CommentThreadStatus>(status, ignoreCase: true, out var parsed) ||
            parsed == CommentThreadStatus.Unknown)
        {
            throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, $"Azure DevOps has no thread status {status}.");
        }

        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        await RunAsync(
                session.Client,
                () => AdoCommentTransport.UpdateStatusAsync(
                    session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, threadId, parsed, ct),
                "change the status of the thread",
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EditAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        string body,
        CancellationToken ct)
    {
        var threadId = RequireThreadId(thread);
        var commentId = RequireCommentId(comment);
        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        var updated = await RunAsync(
                session.Client,
                () => AdoCommentTransport.UpdateCommentAsync(
                    session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, threadId, commentId, body, ct),
                "edit the comment",
                ct)
            .ConfigureAwait(false);
        if (updated is null)
        {
            throw PullRequestWriteFailures.NoConfirmation(ProviderName);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(
        PullRequestViewTarget target,
        ProviderWriteCredential credential,
        PullRequestViewThread thread,
        PullRequestViewComment comment,
        CancellationToken ct)
    {
        var threadId = RequireThreadId(thread);
        var commentId = RequireCommentId(comment);
        using var session = await this.OpenAsync(target, credential, ct).ConfigureAwait(false);
        await RunAsync(
                session.Client,
                async () =>
                {
                    await AdoCommentTransport.DeleteCommentAsync(
                            session.Client, target.ProviderProjectKey, target.RepositoryId, target.Number, threadId, commentId, ct)
                        .ConfigureAwait(false);
                    return true;
                },
                "delete the comment",
                ct)
            .ConfigureAwait(false);
    }

    // Azure DevOps answers a thread context that it cannot place with one of these statuses.
    private static bool IsRefusedPosition(PullRequestWriteException exception) =>
        exception is { Failure: PullRequestWriteFailure.Rejected, ProviderStatus: 400 or 409 or 412 or 422 };

    // The path of a file as Azure DevOps lists it in the changes of an iteration, with a leading slash.
    private static string FilePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }

    private static int RequireThreadId(PullRequestViewThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return int.TryParse(thread.ProviderThreadId, NumberStyles.None, CultureInfo.InvariantCulture, out var threadId) && threadId > 0
            ? threadId
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The thread has no Azure DevOps thread id.");
    }

    private static int RequireCommentId(PullRequestViewComment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return int.TryParse(comment.CommentId, NumberStyles.None, CultureInfo.InvariantCulture, out var commentId) && commentId > 0
            ? commentId
            : throw new PullRequestWriteException(PullRequestWriteFailure.Rejected, "The comment has no Azure DevOps comment id.");
    }

    /// <summary>Runs a write and reports the exceptions of the Azure DevOps client as failures of the write.</summary>
    /// <param name="client">The Git client that sends the write.</param>
    /// <param name="write">The write.</param>
    /// <param name="action">What the write does, such as "post the comment", for the messages.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="permissionAdvice">The permission that the write needs, for a refusal with 403; by default the one of comments.</param>
    internal static async Task<T> RunAsync<T>(
        GitHttpClient client, Func<Task<T>> write, string action, CancellationToken ct, string permissionAdvice = PermissionAdvice)
    {
        try
        {
            return await write().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not PullRequestWriteException && !ct.IsCancellationRequested)
        {
            var status = AnswerStatus(client, exception);
            var (failure, message) = status switch
            {
                _ when status == HttpStatusCode.TooManyRequests || AdoReadFailures.IsThrottled(exception) =>
                    (PullRequestWriteFailure.Throttled, "Azure DevOps limited the requests of the token's account."),
                HttpStatusCode.Unauthorized => (PullRequestWriteFailure.TokenRefused, "Azure DevOps refused the personal token."),
                HttpStatusCode.Forbidden => (
                    PullRequestWriteFailure.TokenPermission, $"Azure DevOps refused to {action} with your token (HTTP 403). {permissionAdvice}"),
                HttpStatusCode.NotFound => (PullRequestWriteFailure.NotFound, "Azure DevOps did not find the target of the write."),
                >= HttpStatusCode.InternalServerError => (PullRequestWriteFailure.Unconfirmed, "Azure DevOps did not confirm the write."),
                { } refused => (
                    PullRequestWriteFailure.Rejected,
                    $"Azure DevOps refused to {action} (HTTP {((int)refused).ToString(CultureInfo.InvariantCulture)})."),
                null => exception switch
                {
                    HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } =>
                        (PullRequestWriteFailure.Unavailable, "ProPR could not reach Azure DevOps."),

                    // The client library reports its expired time limit as a TimeoutException. The service may have received the
                    // write before.
                    HttpRequestException or IOException or OperationCanceledException or TimeoutException =>
                        (PullRequestWriteFailure.Unconfirmed, "Azure DevOps did not confirm the write."),
                    _ => (PullRequestWriteFailure.Rejected, $"Azure DevOps refused to {action}."),
                },
            };
            throw new PullRequestWriteException(failure, message, providerStatus: (int?)status, innerException: exception);
        }
    }

    // The HTTP status of the answer that raised the exception, or null when the request got no answer. The client library
    // raises an error in the JSON format of the service as an exception without the status, and the client keeps the status of
    // its last answer together with the exception that this answer raised. When a request gets no answer, the last answer
    // belongs to an earlier request, so its status counts only for the same exception.
    private static HttpStatusCode? AnswerStatus(GitHttpClient client, Exception exception) => exception switch
    {
        VssUnauthorizedException => HttpStatusCode.Unauthorized,
        VssServiceResponseException answer => answer.HttpStatusCode,
        _ when client.LastResponseContext is { } last && ReferenceEquals(last.Exception, exception) => last.HttpStatusCode,
        _ => null,
    };

    /// <summary>
    ///     Opens the Git client of the personal token and refuses a token of the connection's identity, whose comments the
    ///     PR view shows as ProPR's. When Azure DevOps reports no identity for the connection or for the token, ProPR cannot
    ///     tell the two accounts apart and refuses the write. The action writer opens its writes in the same way.
    /// </summary>
    /// <param name="target">The pull request.</param>
    /// <param name="credential">The personal token.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<PersonalSession> OpenAsync(PullRequestViewTarget target, ProviderWriteCredential credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        var connectionIdentity = await PullRequestWriteFailures.VerifyConnectionAsync(
                () => this.ReadConnectionIdentityAsync(target, ct),
                ProviderName,
                ct)
            .ConfigureAwait(false);
        if (connectionIdentity is not { } connectionId)
        {
            throw new PullRequestWriteException(
                PullRequestWriteFailure.Rejected,
                "Azure DevOps reported no identity for the source control connection of the client, so ProPR cannot check that your token belongs to another account. Nothing was written.");
        }

        var organizationUrl = target.ProviderScopePath.Trim().TrimEnd('/');
        PersonalSession session;
        try
        {
            session = await (this.PersonalSessionResolver ?? this.OpenPersonalSessionAsync)(organizationUrl, credential.Token, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not PullRequestWriteException && !ct.IsCancellationRequested)
        {
            throw AdoReadFailures.IsThrottled(exception)
                ? new PullRequestWriteException(
                    PullRequestWriteFailure.Throttled, "Azure DevOps limited the requests of the token's account.", innerException: exception)
                : AdoReadFailures.IsConnectionDenied(exception)
                    ? new PullRequestWriteException(PullRequestWriteFailure.TokenRefused, "Azure DevOps refused the personal token.", innerException: exception)
                    : new PullRequestWriteException(
                        PullRequestWriteFailure.Unavailable, "Azure DevOps could not check the personal token.", innerException: exception);
        }

        try
        {
            if (session.IdentityId is not { } tokenId)
            {
                throw new PullRequestWriteException(
                    PullRequestWriteFailure.Rejected,
                    "Azure DevOps reported no identity for your token, so ProPR cannot check that it belongs to another account than the source control connection. Nothing was written.");
            }

            PullRequestWriteFailures.ThrowIfSameAccount(tokenId.ToString("D"), connectionId.ToString("D"));
        }
        catch
        {
            session.Dispose();
            throw;
        }

        return session;
    }

    private async Task<PersonalSession> OpenPersonalSessionAsync(string organizationUrl, string token, CancellationToken ct)
    {
        var connection = connectionFactory.CreateUncachedPersonalAccessTokenConnection(organizationUrl, token);
        try
        {
            await connection.ConnectAsync(ct).ConfigureAwait(false);
            var client = await connection.GetClientAsync<GitHttpClient>(ct).ConfigureAwait(false);
            var identity = connection.AuthorizedIdentity?.Id is { } id && id != Guid.Empty ? id : (Guid?)null;
            return new PersonalSession(client, identity, connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task<Guid?> ReadConnectionIdentityAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        if (this.ConnectionIdentityResolver is not null)
        {
            return await this.ConnectionIdentityResolver(target, ct).ConfigureAwait(false);
        }

        var (organizationUrl, credentials) = await AdoSelectedConnection.ResolveAsync(
                connectionRepository,
                scopeRepository,
                target.ClientId,
                new ProviderHostRef(ScmProvider.AzureDevOps, target.HostBaseUrl),
                new ReviewDiscoveryContext(target.ConnectionId, target.ProviderScopePath),
                ct)
            .ConfigureAwait(false);
        var connection = await connectionFactory.GetOverviewConnectionAsync(organizationUrl, credentials, ct).ConfigureAwait(false);
        await connection.ConnectAsync(ct).ConfigureAwait(false);
        return connection.AuthorizedIdentity?.Id is { } id && id != Guid.Empty ? id : null;
    }

    /// <summary>The Git client of a personal token for one write, with the identity of the token.</summary>
    /// <param name="Client">The Git client.</param>
    /// <param name="IdentityId">The identity of the token, when Azure DevOps reported one.</param>
    /// <param name="Owner">The connection that the session disposes, or null.</param>
    internal sealed record PersonalSession(GitHttpClient Client, Guid? IdentityId, IDisposable? Owner) : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => this.Owner?.Dispose();
    }
}
