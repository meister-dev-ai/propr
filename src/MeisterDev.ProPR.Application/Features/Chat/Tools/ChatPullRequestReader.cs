// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Application.Features.Chat.Tools;

/// <summary>Reads the pull requests of a client for the tools of the chat.</summary>
public interface IChatPullRequestReader
{
    /// <summary>Lists pull requests from the pull request list of the client.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="query">The filter, with the sources of the chat scope.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestHubList> ListAsync(ChatToolContext context, PullRequestHubQuery query, CancellationToken ct = default);

    /// <summary>Reads the overview of a pull request, live when the connection of the client can read it.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewOverviewContent?> GetOverviewAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default);

    /// <summary>Reads the conversation of a pull request, live or from the threads that ProPR retained.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewThreadsContent?> GetThreadsAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default);

    /// <summary>Reads the changed files of a pull request at its current revision.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewFilesContent?> GetFilesAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default);

    /// <summary>Reads the diff of one changed file.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="revisionKey">The key of the revision whose file list the caller holds.</param>
    /// <param name="path">The path of the file as the file list gives it.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewFileDiffContent?> GetFileDiffAsync(
        ChatToolContext context,
        PullRequestIdentity pullRequest,
        string revisionKey,
        string path,
        CancellationToken ct = default);

    /// <summary>Lists the newest ProPR reviews of a pull request in the client.</summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="pullRequest">The pull request.</param>
    /// <param name="limit">The most reviews.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PullRequestViewReviews> ListReviewsAsync(ChatToolContext context, PullRequestIdentity pullRequest, int limit, CancellationToken ct = default);

    /// <summary>
    ///     Reads the stored result of a review job of the client: the findings that the review kept and the findings that
    ///     verification or the final gate withheld. Returns null when the job does not exist, belongs to another client or has
    ///     no result.
    /// </summary>
    /// <param name="context">The caller of the tools.</param>
    /// <param name="jobId">The review job, as <see cref="ListReviewsAsync" /> lists it.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ReviewResult?> GetReviewResultAsync(ChatToolContext context, Guid jobId, CancellationToken ct = default);
}

/// <summary>Reads the pull requests through the services of the Pull Requests tab and the PR view.</summary>
public sealed class ChatPullRequestReader(
    PullRequestHubService hub,
    PullRequestViewContentService content,
    PullRequestViewService views,
    IJobRepository jobs) : IChatPullRequestReader
{
    /// <inheritdoc />
    public Task<PullRequestHubList> ListAsync(ChatToolContext context, PullRequestHubQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(query);
        return hub.ListAsync(CallerOf(context), query with { ClientId = context.Client.ClientId }, ct);
    }

    /// <inheritdoc />
    public Task<PullRequestViewOverviewContent?> GetOverviewAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return content.GetOverviewAsync(context.Client.ClientId, pullRequest, ct);
    }

    /// <inheritdoc />
    public Task<PullRequestViewThreadsContent?> GetThreadsAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return content.GetThreadsAsync(context.Client.ClientId, pullRequest, ct);
    }

    /// <inheritdoc />
    public Task<PullRequestViewFilesContent?> GetFilesAsync(ChatToolContext context, PullRequestIdentity pullRequest, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return content.GetFilesAsync(null, context.Client.ClientId, pullRequest, null, ct);
    }

    /// <inheritdoc />
    public Task<PullRequestViewFileDiffContent?> GetFileDiffAsync(
        ChatToolContext context,
        PullRequestIdentity pullRequest,
        string revisionKey,
        string path,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return content.GetFileDiffAsync(null, context.Client.ClientId, pullRequest, revisionKey, path, null, ct);
    }

    /// <inheritdoc />
    public Task<PullRequestViewReviews> ListReviewsAsync(
        ChatToolContext context,
        PullRequestIdentity pullRequest,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return views.ListReviewsAsync(CallerOf(context), pullRequest, null, 1, limit, ct);
    }

    /// <inheritdoc />
    public Task<ReviewResult?> GetReviewResultAsync(ChatToolContext context, Guid jobId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var job = jobs.GetById(jobId);
        return Task.FromResult(job is not null && job.ClientId == context.Client.ClientId ? job.Result : null);
    }

    // The caller reaches the client of the conversation only, also when the user has roles in other clients.
    private static PullRequestHubCaller CallerOf(ChatToolContext context) =>
        PullRequestHubCaller.WithRoles(new Dictionary<Guid, Domain.Enums.ClientRole> { [context.Client.ClientId] = context.Role });
}
