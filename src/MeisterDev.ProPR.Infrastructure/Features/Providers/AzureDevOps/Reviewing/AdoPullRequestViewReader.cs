// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using System.Net;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Comment = Microsoft.TeamFoundation.SourceControl.WebApi.Comment;
using Microsoft.VisualStudio.Services.WebApi;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>Reads an Azure DevOps pull request live for the PR view, with the credentials of the connection the target names.</summary>
/// <remarks>
///     <para>
///         The overview comes from the pull request, its newest iteration and its linked work items. The conversation is
///         every thread of the pull request. A thread whose comments are all system comments, such as a vote, a push or a
///         change of the reviewers, is an activity entry. A deleted thread and a deleted comment are left out.
///     </para>
/// </remarks>
internal sealed partial class AdoPullRequestViewReader(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    VssConnectionFactory connectionFactory,
    ILogger<AdoPullRequestViewReader> logger) : IPullRequestViewReader
{
    private const string TitleField = "System.Title";
    private const string TypeField = "System.WorkItemType";
    private const string StateField = "System.State";

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<GitHttpClient>>? GitClientResolver { get; set; }

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<WorkItemTrackingHttpClient>>? WorkItemClientResolver { get; set; }

    /// <summary>Replaces the connection handshake in tests; returns the identity the connection authenticates as.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<Guid?>>? AuthorizedIdentityResolver { get; set; }

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<PolicyHttpClient>>? PolicyClientResolver { get; set; }

    /// <inheritdoc />
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public async Task<PullRequestViewLiveOverview> ReadOverviewAsync(PullRequestViewTarget target, CancellationToken ct)
    {
        EnsureTarget(target);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var pullRequest = await gitClient.GetPullRequestAsync(
                                      target.ProviderProjectKey,
                                      target.RepositoryId,
                                      target.Number,
                                      cancellationToken: ct)
                                  .ConfigureAwait(false)
                              ?? throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The provider does not know the pull request.");
            if (!string.Equals(pullRequest.Repository?.Id.ToString(), target.RepositoryId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pullRequest.Repository?.Name, target.RepositoryId, StringComparison.OrdinalIgnoreCase))
            {
                throw new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The provider returned a pull request of another repository.");
            }

            var revision = await ReadRevisionAsync(gitClient, target, pullRequest, ct).ConfigureAwait(false);
            var linkedItems = await this.ReadLinkedItemsAsync(gitClient, organizationUrl, credentials, target, ct).ConfigureAwait(false);
            var repository = new RepositoryRef(
                new ProviderHostRef(ScmProvider.AzureDevOps, target.HostBaseUrl), target.RepositoryId, target.ProviderProjectKey,
                target.ProviderProjectKey);

            return new PullRequestViewLiveOverview(
                string.IsNullOrWhiteSpace(pullRequest.Title) ? $"Pull Request #{target.Number}" : pullRequest.Title,
                string.IsNullOrEmpty(pullRequest.Description) ? null : pullRequest.Description,
                MapState(pullRequest),
                ToPerson(pullRequest.CreatedBy),
                StripRefsHeads(pullRequest.SourceRefName),
                StripRefsHeads(pullRequest.TargetRefName),
                PullRequestWebUrl(organizationUrl, repository, pullRequest),
                revision,
                linkedItems);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the pull request.");
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestViewConversation> ReadConversationAsync(
        PullRequestViewTarget target,
        ThreadOwnershipResolver ownership,
        CancellationToken ct)
    {
        EnsureTarget(target);
        ArgumentNullException.ThrowIfNull(ownership);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(target, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var identity = await this.ResolveAuthorizedIdentityAsync(organizationUrl, credentials, ct).ConfigureAwait(false);
            var threads = await gitClient.GetThreadsAsync(
                                  target.ProviderProjectKey,
                                  target.RepositoryId,
                                  target.Number,
                                  cancellationToken: ct)
                              .ConfigureAwait(false)
                          ?? throw new InvalidOperationException("Azure DevOps returned no threads.");

            ownership.ContributeIdentity(new ThreadOwnerIdentity(identity));
            var mapped = threads
                .Select(ToThread)
                .OfType<PullRequestViewThread>()
                .OrderBy(thread => thread.Comments[0].PublishedAt ?? DateTimeOffset.MaxValue)
                .ThenBy(thread => int.Parse(thread.ThreadId, NumberStyles.None, CultureInfo.InvariantCulture))
                .ToList();
            return PullRequestViewOwnership.Mark(mapped, ownership);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the conversation of the pull request.");
        }
    }

    private static void EnsureTarget(PullRequestViewTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Provider != ScmProvider.AzureDevOps)
        {
            throw new ArgumentException("The target does not name an Azure DevOps pull request.", nameof(target));
        }

        if (target.Number <= 0)
        {
            throw new ArgumentException("The pull request number must be positive.", nameof(target));
        }
    }

    private async Task<(string OrganizationUrl, AdoConnectionCredentials Credentials)> ResolveConnectionAsync(
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        try
        {
            return await AdoSelectedConnection.ResolveAsync(
                    connectionRepository,
                    scopeRepository,
                    target.ClientId,
                    new ProviderHostRef(ScmProvider.AzureDevOps, target.HostBaseUrl),
                    new ReviewDiscoveryContext(target.ConnectionId, target.ProviderScopePath),
                    ct)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new PullRequestViewReadException(
                PullRequestViewReadFailure.Refused, "The source control connection is unavailable for this pull request.", ex);
        }
    }

    private async Task<TClient> ResolveClientAsync<TClient>(
        Func<string, AdoConnectionCredentials, CancellationToken, Task<TClient>>? resolver,
        string organizationUrl,
        AdoConnectionCredentials credentials,
        CancellationToken ct)
        where TClient : VssHttpClientBase
    {
        if (resolver is not null)
        {
            return await resolver(organizationUrl, credentials, ct).ConfigureAwait(false);
        }

        var connection = await connectionFactory.GetOverviewConnectionAsync(organizationUrl, credentials, ct).ConfigureAwait(false);
        return await connection.GetClientAsync<TClient>(ct).ConfigureAwait(false);
    }

    private async Task<Guid?> ResolveAuthorizedIdentityAsync(string organizationUrl, AdoConnectionCredentials credentials, CancellationToken ct)
    {
        if (this.AuthorizedIdentityResolver is not null)
        {
            return await this.AuthorizedIdentityResolver(organizationUrl, credentials, ct).ConfigureAwait(false);
        }

        var connection = await connectionFactory.GetOverviewConnectionAsync(organizationUrl, credentials, ct).ConfigureAwait(false);
        await connection.ConnectAsync(ct).ConfigureAwait(false);
        return connection.AuthorizedIdentity?.Id is { } id && id != Guid.Empty ? id : null;
    }

    /// <summary>Reads the head, the base and the number of the newest iteration.</summary>
    /// <remarks>
    ///     The base is the common commit of the newest iteration, which Azure DevOps compares the source with. A pull
    ///     request without iterations falls back to the last merge commits of the pull request.
    /// </remarks>
    private static async Task<PullRequestViewRevision> ReadRevisionAsync(
        GitHttpClient gitClient,
        PullRequestViewTarget target,
        GitPullRequest pullRequest,
        CancellationToken ct)
    {
        var latest = await GetLatestRevisionAsync(gitClient, target.ProviderProjectKey, target.RepositoryId, target.Number, ct)
            .ConfigureAwait(false);
        if (latest is not null &&
            int.TryParse(latest.ProviderRevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out var iteration))
        {
            return new PullRequestViewRevision(latest.HeadSha, latest.BaseSha, iteration);
        }

        return new PullRequestViewRevision(pullRequest.LastMergeSourceCommit?.CommitId, pullRequest.LastMergeTargetCommit?.CommitId);
    }

    /// <summary>Reads the linked work items; a failed read yields none, because the overview stays usable without them.</summary>
    private async Task<IReadOnlyList<PullRequestViewLinkedItem>> ReadLinkedItemsAsync(
        GitHttpClient gitClient,
        string organizationUrl,
        AdoConnectionCredentials credentials,
        PullRequestViewTarget target,
        CancellationToken ct)
    {
        try
        {
            var ids = await AdoLinkedItemProvider.ReadLinkedWorkItemIdsAsync(
                    gitClient,
                    target.ProviderProjectKey,
                    target.RepositoryId,
                    target.Number,
                    ct)
                .ConfigureAwait(false);
            if (ids.Count == 0)
            {
                return [];
            }

            var workItemClient = await this.ResolveClientAsync(this.WorkItemClientResolver, organizationUrl, credentials, ct)
                .ConfigureAwait(false);

            // Azure DevOps accepts at most 200 ids in one request, so the work items are read in batches of that size.
            var workItems = new List<WorkItem>(ids.Count);
            foreach (var batch in ids.Chunk(AdoLinkedItemProvider.MaxWorkItemBatch))
            {
                var read = await workItemClient.GetWorkItemsAsync(
                        batch,
                        fields: [TitleField, TypeField, StateField],
                        errorPolicy: WorkItemErrorPolicy.Omit,
                        cancellationToken: ct)
                    .ConfigureAwait(false);
                workItems.AddRange(read ?? []);
            }

            return workItems
                .Where(workItem => workItem?.Id is not null)
                .Select(workItem => ToLinkedItem(organizationUrl, workItem))
                .ToList()
                .AsReadOnly();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLinkedItemsFailed(logger, target.Number, ex);
            return [];
        }
    }

    private static PullRequestViewLinkedItem ToLinkedItem(string organizationUrl, WorkItem workItem)
    {
        var key = workItem.Id!.Value.ToString(CultureInfo.InvariantCulture);
        return new PullRequestViewLinkedItem(
            key,
            Field(workItem, TypeField) ?? "WorkItem",
            Field(workItem, TitleField) ?? key,
            Field(workItem, StateField),
            $"{organizationUrl.TrimEnd('/')}/_workitems/edit/{key}");
    }

    private static string? Field(WorkItem workItem, string name) =>
        workItem.Fields is not null && workItem.Fields.TryGetValue(name, out var value) &&
        Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;

    private static CodeReviewState MapState(GitPullRequest pullRequest)
    {
        var state = MapReviewState(pullRequest);
        return state == CodeReviewState.Open && pullRequest.IsDraft == true ? CodeReviewState.Draft : state;
    }

    private static PullRequestIndexPerson? ToPerson(IdentityRef? identity)
    {
        if (identity is null)
        {
            return null;
        }

        var login = new[] { identity.UniqueName, identity.DisplayName, identity.Id }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return login is null
            ? null
            : new PullRequestIndexPerson(login.Trim(), string.IsNullOrWhiteSpace(identity.DisplayName) ? login.Trim() : identity.DisplayName.Trim());
    }

    private static PullRequestViewThread? ToThread(GitPullRequestCommentThread thread)
    {
        if (thread.IsDeleted || thread.Comments is null)
        {
            return null;
        }

        var threadId = thread.Id.ToString(CultureInfo.InvariantCulture);
        var comments = thread.Comments
            .Where(comment => !comment.IsDeleted)
            .OrderBy(comment => comment.PublishedDate)
            .ThenBy(comment => comment.Id)
            .Select(ToComment)
            .ToList();
        if (comments.Count == 0)
        {
            return null;
        }

        var filePath = string.IsNullOrWhiteSpace(thread.ThreadContext?.FilePath) ? null : thread.ThreadContext.FilePath;
        var kind = comments.All(comment => comment.IsSystem)
            ? PullRequestViewThreadKind.Activity
            : filePath is not null
                ? PullRequestViewThreadKind.File
                : PullRequestViewThreadKind.General;
        var (line, oldLine, startLine) = kind == PullRequestViewThreadKind.File ? Lines(thread.ThreadContext!) : (null, null, null);
        return new PullRequestViewThread(
            threadId,
            threadId,
            kind,
            filePath,
            line,
            thread.Status == CommentThreadStatus.Unknown ? null : thread.Status.ToString(),
            ToUtc(thread.LastUpdatedDate),
            comments,
            OldLine: oldLine,
            StartLine: startLine);
    }

    // A thread on the right file is on the new side and a thread on the left file only is on the old side. The end
    // position gives the last line of a range and the start position its first line; a position without a line is 0.
    private static (int? Line, int? OldLine, int? StartLine) Lines(CommentThreadContext context)
    {
        var (start, end, oldSide) = context.RightFileStart is not null || context.RightFileEnd is not null
            ? (context.RightFileStart, context.RightFileEnd, false)
            : (context.LeftFileStart, context.LeftFileEnd, true);
        var last = end?.Line is > 0 ? end.Line : start?.Line is > 0 ? start.Line : (int?)null;
        int? first = start?.Line is > 0 && start.Line < last ? start.Line : null;
        return oldSide ? (null, last, first) : (last, null, first);
    }

    private static PullRequestViewComment ToComment(Comment comment)
    {
        var author = comment.Author;
        var login = string.IsNullOrWhiteSpace(author?.UniqueName) ? null : author.UniqueName.Trim();
        var displayName = new[] { author?.DisplayName, login }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "Unknown";
        var publishedAt = ToUtc(comment.PublishedDate);
        var editedAt = ToUtc(comment.LastContentUpdatedDate);
        return new PullRequestViewComment(
            comment.Id.ToString(CultureInfo.InvariantCulture),
            login,
            displayName,
            Guid.TryParse(author?.Id, out var authorId) && authorId != Guid.Empty ? authorId : null,
            comment.CommentType == CommentType.System,
            publishedAt,
            editedAt is { } edited && publishedAt is { } published && edited > published ? edited : null,
            comment.Content ?? string.Empty);
    }

    private static PullRequestViewReadException MapFailure(Exception exception, string message)
    {
        if (exception is PullRequestViewReadException read)
        {
            return read;
        }

        if (AdoReadFailures.IsThrottled(exception))
        {
            return new PullRequestViewReadException(PullRequestViewReadFailure.Throttled, "The provider limited the rate of requests.", exception);
        }

        if (AdoReadFailures.DeniedStatus(exception) is not null)
        {
            return new PullRequestViewReadException(
                PullRequestViewReadFailure.Refused, "The provider refused the read to the source control connection.", exception);
        }

        if (IsNotFound(exception))
        {
            return new PullRequestViewReadException(PullRequestViewReadFailure.NotFound, "The provider does not know the pull request.", exception);
        }

        return new PullRequestViewReadException(PullRequestViewReadFailure.Failed, message, exception);
    }

    private static bool IsNotFound(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is VssServiceResponseException { HttpStatusCode: HttpStatusCode.NotFound } ||
                current is HttpRequestException { StatusCode: HttpStatusCode.NotFound })
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset? ToUtc(DateTime value)
    {
        if (value == default)
        {
            return null;
        }

        return value.Kind == DateTimeKind.Local
            ? new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The linked work items of pull request #{PullRequestId} could not be read. The PR view shows none.")]
    private static partial void LogLinkedItemsFailed(ILogger logger, int pullRequestId, Exception ex);
}
