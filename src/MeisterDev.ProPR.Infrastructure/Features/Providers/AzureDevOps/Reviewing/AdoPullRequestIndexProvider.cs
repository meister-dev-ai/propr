// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>
///     Lists the pull requests of an Azure DevOps repository for the pull request index, and reads the build status
///     and the reviewer votes of one pull request.
/// </summary>
/// <remarks>
///     Azure DevOps lists pull requests in creation order and records no update time for a pull request, so the
///     list cannot be read newest change first. The adapter reads a repository in two phases instead: every active
///     pull request first, then the completed and abandoned pull requests closed at or after the oldest update time
///     of interest. Each page is sorted by update time; across pages the order follows the phases. The continuation
///     carries the phase and the number of pull requests the next page skips, for example <c>active:100</c> or
///     <c>closed:0</c>. A query for open pull requests only reads the active phase.
/// </remarks>
internal sealed class AdoPullRequestIndexProvider(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    VssConnectionFactory connectionFactory) : IPullRequestIndexProvider
{
    /// <summary>The number of pull requests one page asks Azure DevOps for.</summary>
    internal const int PageSize = 100;

    private const int MaxSkip = PageSize * 10000;
    private const int MaxPolicyEvaluationPages = 10;
    private const string ActivePhase = "active";
    private const string ClosedPhase = "closed";

    /// <summary>The policy type of the build validation policy, which is the same in every organization.</summary>
    private static readonly Guid BuildPolicyTypeId = new("0609b952-1397-4640-95ec-e00a01b2c241");

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<GitHttpClient>>? GitClientResolver { get; set; }

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, CancellationToken, Task<PolicyHttpClient>>? PolicyClientResolver { get; set; }

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public async Task<PullRequestIndexPage> ListPullRequestsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(query);
        EnsureAzureDevOps(repository.Host);
        var (phase, skip) = ParseContinuation(query.Continuation);
        if (query.OpenOnly && phase != ActivePhase)
        {
            throw new InvalidOperationException("The pull request index continuation is invalid.");
        }

        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        var projectId = ResolveProjectId(repository);

        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var rows = await gitClient.GetPullRequestsAsync(
                projectId,
                repository.ExternalRepositoryId,
                SearchCriteria(phase, query.UpdatedSince),
                skip: skip == 0 ? null : skip,
                top: PageSize,
                userState: null,
                cancellationToken: ct).ConfigureAwait(false);
            if (rows.Count > PageSize || rows.Any(row => row.PullRequestId <= 0))
            {
                throw new InvalidOperationException("The provider returned an invalid pull request page.");
            }

            var items = rows
                .Where(row => MatchesRepository(row, repository) && BelongsToPhase(row, phase))
                .Select(row => ToItem(repository, row, organizationUrl))
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.Number)
                .ToList()
                .AsReadOnly();

            string? next;
            if (rows.Count == PageSize)
            {
                next = FormatContinuation(phase, skip + PageSize);
            }
            else
            {
                // A query for open pull requests ends with the active phase; the closed phase has nothing for it.
                next = phase == ActivePhase && !query.OpenOnly ? FormatContinuation(ClosedPhase, 0) : null;
            }

            return new PullRequestIndexPage(items, next);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not list pull requests.");
        }
    }

    public async Task<PullRequestIndexDetails> GetDetailsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexItem pullRequest,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pullRequest);
        EnsureAzureDevOps(repository.Host);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        var projectId = ResolveProjectId(repository);

        try
        {
            var gitClient = await this.ResolveClientAsync(this.GitClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var reviewers = pullRequest.Reviewers;
            Guid? projectGuid = Guid.TryParse(projectId, out var parsedProject) ? parsedProject : null;

            // The list already carries the reviewers with their votes. The pull request is read again only when the
            // caller passes none, or when the repository names its project by name: the policy artifact needs the
            // project identifier, which the pull request carries.
            if (reviewers is null || projectGuid is null)
            {
                var current = await gitClient.GetPullRequestAsync(
                    projectId,
                    repository.ExternalRepositoryId,
                    pullRequest.Number,
                    cancellationToken: ct).ConfigureAwait(false);
                reviewers ??= MapReviewers(repository.Host, current.Reviewers);
                projectGuid ??= current.Repository?.ProjectReference?.Id is { } id && id != Guid.Empty ? id : null;
            }

            if (projectGuid is null)
            {
                throw new InvalidOperationException("The provider returned no project for the pull request.");
            }

            var statuses = await gitClient.GetPullRequestStatusesAsync(
                projectId,
                repository.ExternalRepositoryId,
                pullRequest.Number,
                userState: null,
                cancellationToken: ct).ConfigureAwait(false);
            var policyClient = await this.ResolveClientAsync(this.PolicyClientResolver, organizationUrl, credentials, ct).ConfigureAwait(false);
            var artifactId = string.Create(CultureInfo.InvariantCulture, $"vstfs:///CodeReview/CodeReviewId/{projectGuid.Value:D}/{pullRequest.Number}");
            var evaluations = await ReadPolicyEvaluationsAsync(policyClient, projectId, artifactId, ct).ConfigureAwait(false);

            var buildStatus = AggregateBuildStatus(
                evaluations.Select(MapBuildPolicyEvaluation).Concat(LatestStatusPerContext(statuses).Select(MapPullRequestStatus)));
            return new PullRequestIndexDetails(buildStatus, reviewers);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "The provider could not read the pull request details.");
        }
    }

    /// <summary>Combines the states of all builds and checks: a failure outweighs a pending check, which outweighs a success.</summary>
    /// <param name="states">The states, with null for a build or check that reports no applicable state.</param>
    /// <returns>The combined build status.</returns>
    internal static PullRequestBuildStatus AggregateBuildStatus(IEnumerable<PullRequestBuildStatus?> states)
    {
        var reported = states.OfType<PullRequestBuildStatus>().ToHashSet();
        if (reported.Contains(PullRequestBuildStatus.Failed))
        {
            return PullRequestBuildStatus.Failed;
        }

        if (reported.Contains(PullRequestBuildStatus.Pending))
        {
            return PullRequestBuildStatus.Pending;
        }

        return reported.Contains(PullRequestBuildStatus.Succeeded) ? PullRequestBuildStatus.Succeeded : PullRequestBuildStatus.None;
    }

    /// <summary>Maps an Azure DevOps vote (10, 5, 0, -5, -10) to the vote of the index.</summary>
    /// <param name="vote">The vote as Azure DevOps reports it.</param>
    /// <returns>The vote; <see cref="PullRequestVote.None" /> for 0 and for values Azure DevOps does not define.</returns>
    internal static PullRequestVote MapVote(short vote) => vote switch
    {
        10 => PullRequestVote.Approved,
        5 => PullRequestVote.ApprovedWithSuggestions,
        -5 => PullRequestVote.WaitingForAuthor,
        -10 => PullRequestVote.ChangesRequested,
        _ => PullRequestVote.None,
    };

    private Task<(string OrganizationUrl, AdoConnectionCredentials Credentials)> ResolveConnectionAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        CancellationToken ct) =>
        AdoSelectedConnection.ResolveAsync(connectionRepository, scopeRepository, clientId, repository.Host, context, ct);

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

    private static GitPullRequestSearchCriteria SearchCriteria(string phase, DateTimeOffset updatedSince)
    {
        if (phase == ActivePhase)
        {
            return new GitPullRequestSearchCriteria { Status = PullRequestStatus.Active };
        }

        var criteria = new GitPullRequestSearchCriteria { Status = PullRequestStatus.All };

        // A time before the Unix epoch asks for the whole history; Azure DevOps then gets no time filter, since it
        // may refuse a minimum time that far back.
        if (updatedSince > DateTimeOffset.UnixEpoch)
        {
            criteria.MinTime = updatedSince.UtcDateTime;
            criteria.QueryTimeRangeType = PullRequestTimeRangeType.Closed;
        }

        return criteria;
    }

    private static bool BelongsToPhase(GitPullRequest pullRequest, string phase) => phase == ActivePhase
        ? pullRequest.Status == PullRequestStatus.Active

        // The closed phase asks for every status; an active pull request belongs to the first phase.
        : pullRequest.Status is PullRequestStatus.Completed or PullRequestStatus.Abandoned;

    private static bool MatchesRepository(GitPullRequest pullRequest, RepositoryRef repository) => string.Equals(
        pullRequest.Repository?.Id.ToString(),
        repository.ExternalRepositoryId,
        StringComparison.OrdinalIgnoreCase);

    private static PullRequestIndexItem ToItem(RepositoryRef repository, GitPullRequest pullRequest, string organizationUrl)
    {
        var state = MapReviewState(pullRequest);
        if (state == CodeReviewState.Open && pullRequest.IsDraft == true)
        {
            state = CodeReviewState.Draft;
        }

        var createdAt = ToUtc(pullRequest.CreationDate) ?? DateTimeOffset.MinValue;
        var closedAt = state is CodeReviewState.Merged or CodeReviewState.Closed ? ToUtc(pullRequest.ClosedDate) : null;
        return new PullRequestIndexItem(
            pullRequest.PullRequestId,
            pullRequest.PullRequestId.ToString(CultureInfo.InvariantCulture),
            pullRequest.Title ?? $"Pull Request #{pullRequest.PullRequestId}",
            state,
            ToPerson(pullRequest.CreatedBy),
            createdAt,
            closedAt ?? LatestKnownChange(pullRequest, createdAt),
            closedAt,
            StripRefsHeads(pullRequest.SourceRefName),
            StripRefsHeads(pullRequest.TargetRefName),
            pullRequest.LastMergeSourceCommit?.CommitId,
            null,
            PullRequestWebUrl(organizationUrl, repository, pullRequest),
            MapReviewers(repository.Host, pullRequest.Reviewers));
    }

    /// <summary>Estimates when an open pull request last changed.</summary>
    /// <remarks>
    ///     Azure DevOps records no update time for a pull request, and the list carries no iteration or vote dates.
    ///     The adapter uses the latest of the times the list carries: the creation, the time auto-complete was set, and
    ///     the commit date of the source head when the response includes the commit details.
    /// </remarks>
    private static DateTimeOffset LatestKnownChange(GitPullRequest pullRequest, DateTimeOffset createdAt)
    {
        DateTimeOffset?[] candidates = [ToUtc(pullRequest.CompletionQueueTime), ToUtc(pullRequest.LastMergeSourceCommit?.Committer?.Date)];
        return candidates.OfType<DateTimeOffset>().Append(createdAt).Max();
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

    /// <summary>Maps the reviewers of a pull request, groups and teams included.</summary>
    /// <remarks>Azure DevOps keeps one current vote per reviewer, so each reviewer appears once with that vote.</remarks>
    private static IReadOnlyList<PullRequestIndexReviewer> MapReviewers(ProviderHostRef host, IEnumerable<IdentityRefWithVote>? reviewers) =>
        (reviewers ?? [])
        .Select(reviewer => (Reviewer: reviewer, Identity: ToReviewerIdentity(host, reviewer)))
        .Where(entry => entry.Identity is not null)
        .Select(entry => new PullRequestIndexReviewer(
            new PullRequestIndexPerson(entry.Identity!.Login, entry.Identity.DisplayName),
            MapVote(entry.Reviewer.Vote),
            entry.Reviewer.IsRequired))
        .ToList()
        .AsReadOnly();

    private static async Task<IReadOnlyList<PolicyEvaluationRecord>> ReadPolicyEvaluationsAsync(
        PolicyHttpClient policyClient,
        string projectId,
        string artifactId,
        CancellationToken ct)
    {
        var evaluations = new List<PolicyEvaluationRecord>();
        for (var page = 0; page < MaxPolicyEvaluationPages; page++)
        {
            var records = await policyClient.GetPolicyEvaluationsAsync(
                projectId,
                artifactId,
                includeNotApplicable: false,
                top: PageSize,
                skip: page == 0 ? null : page * PageSize,
                userState: null,
                cancellationToken: ct).ConfigureAwait(false);
            evaluations.AddRange(records ?? []);
            if (records is null || records.Count < PageSize)
            {
                break;
            }
        }

        return evaluations;
    }

    private static PullRequestBuildStatus? MapBuildPolicyEvaluation(PolicyEvaluationRecord evaluation)
    {
        if (evaluation.Configuration?.Type?.Id != BuildPolicyTypeId)
        {
            return null;
        }

        return evaluation.Status switch
        {
            PolicyEvaluationStatus.Rejected or PolicyEvaluationStatus.Broken => PullRequestBuildStatus.Failed,
            PolicyEvaluationStatus.Queued or PolicyEvaluationStatus.Running => PullRequestBuildStatus.Pending,
            PolicyEvaluationStatus.Approved => PullRequestBuildStatus.Succeeded,
            _ => null,
        };
    }

    /// <summary>Keeps the most recent status of each context (genre and name), since a later status replaces an earlier one.</summary>
    private static IEnumerable<GitPullRequestStatus> LatestStatusPerContext(IEnumerable<GitPullRequestStatus>? statuses) =>
        (statuses ?? [])
        .GroupBy(status => $"{status.Context?.Genre}\n{status.Context?.Name}", StringComparer.OrdinalIgnoreCase)
        .Select(group => group
            .OrderByDescending(status => status.UpdatedDate > status.CreationDate ? status.UpdatedDate : status.CreationDate)
            .ThenByDescending(status => status.Id)
            .First());

    /// <summary>Maps the state of a pull request status; not applicable and unset states report nothing.</summary>
    /// <remarks>
    ///     A partially succeeded status is a build that finished with warnings, which Azure DevOps build validation
    ///     also accepts, so it counts as a success.
    /// </remarks>
    private static PullRequestBuildStatus? MapPullRequestStatus(GitPullRequestStatus status) => status.State switch
    {
        GitStatusState.Failed or GitStatusState.Error => PullRequestBuildStatus.Failed,
        GitStatusState.Pending => PullRequestBuildStatus.Pending,
        GitStatusState.Succeeded or GitStatusState.PartiallySucceeded => PullRequestBuildStatus.Succeeded,
        _ => null,
    };

    private static (string Phase, int Skip) ParseContinuation(string? continuation)
    {
        if (continuation is null)
        {
            return (ActivePhase, 0);
        }

        var parts = continuation.Split(':');
        if (parts.Length == 2 && parts[0] is ActivePhase or ClosedPhase &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var skip) &&
            skip.ToString(CultureInfo.InvariantCulture) == parts[1] && skip % PageSize == 0 && skip <= MaxSkip)
        {
            return (parts[0], skip);
        }

        throw new InvalidOperationException("The pull request index continuation is invalid.");
    }

    private static string FormatContinuation(string phase, int skip)
    {
        if (skip > MaxSkip)
        {
            throw new InvalidOperationException("The repository has more pull requests than the index reads.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{phase}:{skip}");
    }

    private static Exception MapFailure(Exception exception, string message)
    {
        if (AdoReadFailures.IsThrottled(exception))
        {
            return new ProviderThrottledException(ProviderThrottleSignal.RetryAfter(exception));
        }

        if (AdoReadFailures.DeniedStatus(exception) is { } status)
        {
            return AdoReadFailures.Denial(status, AdoReadFailures.IsConnectionDenied(exception));
        }

        return new InvalidOperationException(message, exception);
    }

    private static DateTimeOffset? ToUtc(DateTime? value)
    {
        if (value is not { } time || time == default)
        {
            return null;
        }

        return time.Kind == DateTimeKind.Local
            ? new DateTimeOffset(time.ToUniversalTime(), TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc), TimeSpan.Zero);
    }
}
