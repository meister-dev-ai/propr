// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Execution.Ports;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates;

/// <summary>
///     Starts a review of one pull request from its coordinates alone, for callers that cannot supply the
///     commit identity a review job needs.
/// </summary>
/// <remarks>
///     <para>
///         Review intake is addressed by revision: a job carries the base and head SHAs the review ran
///         against, and that is what tells one revision of a pull request from the next. A caller looking at
///         a pull request page knows its coordinates and nothing about its commits, and may have no
///         source-control credential of its own to go and ask. This command closes that gap by asking the
///         provider on the client's behalf, which is also why one request serves both the first review and
///         every re-review after new commits: the answer is read fresh each time.
///     </para>
///     <para>
///         The coordinates must fall inside a crawl or webhook configuration of the named client. That match
///         does two jobs. It is the authorization boundary, because without it a caller holding a role on one
///         client could point that client's credential at any host it liked; and it is the only authoritative
///         source of the provider family, which the coordinates do not carry. Matching is by exact agreement
///         on the scope path and project key, which is narrower than address-based resolution needs to be:
///         these values arrive already stored rather than parsed out of a web address. A repository inside a
///         covered scope is accepted without being named, because a configuration that names no repositories
///         covers all of them, and webhook filters record names where the caller has an identity.
///     </para>
///     <para>
///         When no configuration covers the coordinates, a repository of the pull request index counts as
///         coverage: the index lists the repositories of the client's enabled scopes on its active connections,
///         and it records the provider family of each. The source must belong to the same client, agree on the
///         scope path, the project key and the repository identifier, its connection must still be active, and a
///         scope that listed the repository must still exist and be enabled.
///         A configuration still wins when both match, because it carries the review settings the client chose
///         for that repository. A review covered only by the index reads every code-knowledge source of the
///         client, runs at the model's own temperature, allows every destination branch, and takes the client's
///         default review strategy in the shared synchronization path. A request through a tenant machine
///         credential gets no index coverage, because the hosted platform limits the number of enabled review targets
///         of a customer and a repository of the index need not be one.
///     </para>
///     <para>
///         Submission itself goes through the same shared synchronization path the crawler and webhooks use,
///         so duplicate detection, superseded-job cancellation, blocked pull requests and profile resolution
///         behave identically however a review was triggered. Only the two change-detection guards are
///         bypassed, and only because they exist to stop the automatic loop repeating itself: an explicit
///         request is the deliberate action they defer to. Budget is deliberately not checked here either. An
///         over-budget client is held at execution, where the crawl path holds it too, so one place decides
///         and one place explains.
///     </para>
/// </remarks>
public sealed partial class SubmitReviewByCoordinatesHandler(
    ICrawlConfigurationRepository crawlConfigurationRepository,
    IWebhookConfigurationRepository webhookConfigurationRepository,
    IScmProviderRegistry providerRegistry,
    IPullRequestSynchronizationService synchronizationService,
    ILogger<SubmitReviewByCoordinatesHandler> logger,
    IPullRequestIndexStore? indexStore = null,
    IClientScmConnectionRepository? connectionRepository = null,
    IPullRequestReviewSuppressionStore? suppressionStore = null,
    IClientScmScopeRepository? scopeRepository = null,
    IReviewJobCoordinateReader? jobCoordinateReader = null)
{
    private const string SummaryLabel = "an explicitly requested review";

    private readonly PullRequestCoverageResolver _coverage = new(
        crawlConfigurationRepository, webhookConfigurationRepository, providerRegistry, indexStore, connectionRepository, scopeRepository);

    /// <summary>Resolves the pull request from its coordinates and queues a review of its current revision.</summary>
    /// <param name="command">The coordinates to review.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    ///     A named outcome, with the job to follow when one exists. A refusal is a normal answer here rather
    ///     than an exception, because the caller renders every one of them to a person.
    /// </returns>
    public async Task<SubmitReviewByCoordinatesResult> HandleAsync(
        SubmitReviewByCoordinatesCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        PullRequestCoverage? coverage;
        try
        {
            coverage = await this._coverage.FindAsync(CoverageRequest(command), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (command.IsCustomerRequest && ex is not OperationCanceledException)
        {
            LogSubmissionFailed(logger, command.ClientId, command.PullRequestId, ex);
            return SubmissionFailed();
        }

        if (coverage is null)
        {
            LogNotCovered(logger, command.ClientId, command.RepositoryId, command.PullRequestId);
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotAuthorized,
                Reason: command.IsCustomerRequest
                    ? "No crawl or webhook configuration of this client covers the supplied coordinates."
                    : "No crawl configuration, webhook configuration or enabled scope of this client covers the supplied coordinates.");
        }

        var host = new ProviderHostRef(coverage.Provider, coverage.ProviderScopePath);
        var repository = await this.ResolveRepositoryAsync(coverage, host, command, cancellationToken);
        var review = new CodeReviewRef(
            repository,
            CodeReviewPlatformKind.PullRequest,
            command.PullRequestId.ToString(CultureInfo.InvariantCulture),
            command.PullRequestId);

        ReviewDiscoveryItemDto? item;
        ICodeReviewQueryService queryService;
        try
        {
            queryService = providerRegistry.GetCodeReviewQueryService(coverage.Provider);

            // Ask for the pull request before its revision. This one call confirms the pull request exists,
            // yields the title, branches and lifecycle state the job carries as context, and on most
            // providers already includes the revision, so the common path needs no second round trip.
            item = await queryService.GetReviewAsync(command.ClientId, review, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogProviderUnreachable(logger, command.ClientId, coverage.Provider.ToString(), command.PullRequestId, ex);
            return UnresolvableRevision();
        }

        if (item is null)
        {
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.PullRequestNotFound,
                Reason: $"The provider reports no pull request #{command.PullRequestId} in this repository.");
        }

        if (ReportsAnotherRepository(item))
        {
            LogRepositoryMismatch(logger, command.ClientId, item.Repository.ExternalRepositoryId, item.ProviderRepositoryId, command.PullRequestId);
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotAuthorized,
                Reason: "The provider answered for another repository than the requested one. The repository may have been renamed or " +
                        "moved; start the review again after the pull request list is refreshed.");
        }

        if (item.ReviewState is not (CodeReviewState.Open or CodeReviewState.Draft))
        {
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotSubmittable,
                Reason: $"Pull request #{command.PullRequestId} is {item.ReviewState.ToString().ToLowerInvariant()} and cannot be reviewed.");
        }

        if (coverage.IsCanonicalRepositoryTarget && !this._coverage.MatchesCanonicalRepository(coverage, item.Repository))
        {
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotAuthorized,
                Reason: "The provider repository does not match this client's selected repository target.");
        }

        ReviewRevision? revision;
        try
        {
            revision = item.ReviewRevision
                       ?? await queryService.GetLatestRevisionAsync(command.ClientId, item.CodeReview, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogProviderUnreachable(logger, command.ClientId, coverage.Provider.ToString(), command.PullRequestId, ex);
            return UnresolvableRevision();
        }

        if (revision is null)
        {
            return UnresolvableRevision();
        }

        PreparedPullRequestSynchronization prepared;
        try
        {
            prepared = await synchronizationService.PrepareAsync(
                new PullRequestSynchronizationRequest
                {
                    ActivationSource = PullRequestActivationSource.Manual,
                    SummaryLabel = SummaryLabel,
                    ClientId = command.ClientId,
                    ProviderScopePath = coverage.ProviderScopePath,
                    ProviderProjectKey = coverage.ProviderProjectKey,
                    RepositoryId = item.Repository.ExternalRepositoryId,
                    PullRequestId = item.CodeReview.Number,
                    PullRequestStatus = PrStatus.Active,
                    Provider = coverage.Provider,
                    Host = host,
                    Repository = item.Repository,
                    CodeReview = item.CodeReview,
                    ReviewRevision = revision,
                    ReviewState = item.ReviewState,
                    AllowUnchangedResubmission = true,
                    PrTitle = item.Title,
                    RepositoryName = string.Equals(item.Repository.RepositoryName, item.Repository.ExternalRepositoryId, StringComparison.Ordinal)
                        ? null
                        : item.Repository.RepositoryName,
                    SourceBranch = item.SourceBranch,
                    TargetBranch = item.TargetBranch,
                }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSubmissionFailed(logger, command.ClientId, command.PullRequestId, ex);
            return SubmissionFailed();
        }

        IAsyncDisposable? admissionLease = null;
        try
        {
            if (command.IsCustomerRequest)
            {
                admissionLease = await crawlConfigurationRepository.AcquireReviewTargetAdmissionAsync(command.ClientId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSubmissionFailed(logger, command.ClientId, command.PullRequestId, ex);
            return SubmissionFailed();
        }

        await using var admission = admissionLease;
        try
        {
            coverage = await this._coverage.FindAsync(CoverageRequest(command), cancellationToken, item.Repository, coverage.Provider);
        }
        catch (Exception ex) when (command.IsCustomerRequest && ex is not OperationCanceledException)
        {
            LogSubmissionFailed(logger, command.ClientId, command.PullRequestId, ex);
            return SubmissionFailed();
        }

        if (coverage is null)
        {
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotAuthorized,
                Reason: command.IsCustomerRequest
                    ? "The repository is no longer covered by this client's configuration."
                    : "The repository is no longer covered by a configuration or an enabled scope of this client.");
        }

        var patterns = coverage.IsCanonicalRepositoryTarget ? coverage.CoveredRepositories[0].TargetBranchPatterns : null;
        if (!DestinationBranchPolicy.TryCreate(patterns, out var policy) || !policy!.Matches(item.TargetBranch))
        {
            return new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotSubmittable,
                Reason: "The current destination branch is not allowed by this repository's review target.");
        }

        PullRequestSynchronizationOutcome outcome;
        try
        {
            outcome = await prepared.CompleteAsync(
                new PullRequestReviewSettings(
                    coverage.ProCursorSourceScopeMode, coverage.ProCursorSourceIds ?? [],
                    coverage.InvalidProCursorSourceIds ?? [], coverage.ReviewTemperature),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Return a named submission failure without exposing internal diagnostics.
            LogSubmissionFailed(logger, command.ClientId, command.PullRequestId, ex);
            return SubmissionFailed();
        }

        var result = MapOutcome(outcome);
        if (result.Outcome is SubmitReviewByCoordinatesOutcome.Submitted or SubmitReviewByCoordinatesOutcome.DuplicateActiveJob)
        {
            await this.ClearSuppressionAsync(command, host, item.Repository.ExternalRepositoryId);
        }

        return result;
    }

    /// <summary>
    ///     Ends a suppression of automatic reviews that a stop recorded, because a review someone asks for is the
    ///     decision the suppression waits for.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The store ends the suppression of the pull request for the requested repository identifier and the one
    ///         that the provider reports, on the scope of the request
    ///         (see <see cref="IPullRequestReviewSuppressionStore.ClearPullRequestAsync" />).
    ///     </para>
    ///     <para>
    ///         A stop records the coordinates of its request, and these can be the coordinates of an earlier review job
    ///         of the pull request: an Azure DevOps job can name the project by its identifier where the request names it
    ///         by its name. The store also ends the suppressions under the coordinates of every review job of the pull
    ///         request in the client, which the PR view reads to show the pause. The jobs are those of the provider, the
    ///         host, the repository and the number of the pull request.
    ///     </para>
    ///     <para>
    ///         The review is already queued at this point, so the removal ignores the request's cancellation, and a
    ///         failure to remove the suppression is logged and the accepted outcome is returned unchanged. The
    ///         suppression then ends with the next push.
    ///     </para>
    /// </remarks>
    private async Task ClearSuppressionAsync(SubmitReviewByCoordinatesCommand command, ProviderHostRef host, string providerRepositoryId)
    {
        if (suppressionStore is null)
        {
            return;
        }

        try
        {
            var repositoryIds = new[] { command.RepositoryId, providerRepositoryId }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var cleared = new HashSet<PullRequestReviewSuppressionKey>();
            foreach (var repositoryId in repositoryIds)
            {
                await this.ClearOnceAsync(
                    new PullRequestReviewSuppressionKey(
                        command.ClientId, command.ProviderScopePath, command.ProviderProjectKey, repositoryId, command.PullRequestId),
                    cleared);
            }

            if (jobCoordinateReader is null)
            {
                return;
            }

            foreach (var repositoryId in repositoryIds)
            {
                var coordinates = await jobCoordinateReader.ReadJobCoordinatesAsync(
                    command.ClientId, host.Provider, host.HostBaseUrl, repositoryId, command.PullRequestId, CancellationToken.None);
                foreach (var coordinate in coordinates)
                {
                    await this.ClearOnceAsync(
                        new PullRequestReviewSuppressionKey(
                            command.ClientId, coordinate.ProviderScopePath, coordinate.ProviderProjectKey, coordinate.RepositoryId, command.PullRequestId),
                        cleared);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSuppressionNotCleared(logger, command.ClientId, command.PullRequestId, ex);
        }
    }

    // Removes the suppressions of one coordinate set once; the store compares the normalized key.
    private async Task ClearOnceAsync(PullRequestReviewSuppressionKey key, HashSet<PullRequestReviewSuppressionKey> cleared)
    {
        if (cleared.Add(key.Normalize()))
        {
            await suppressionStore!.ClearPullRequestAsync(key, CancellationToken.None);
        }
    }

    private static PullRequestCoverageRequest CoverageRequest(SubmitReviewByCoordinatesCommand command) =>
        new(command.ClientId, command.ProviderScopePath, command.ProviderProjectKey, command.RepositoryId, command.IsCustomerRequest);

    private static SubmitReviewByCoordinatesResult SubmissionFailed()
    {
        return new SubmitReviewByCoordinatesResult(
            SubmitReviewByCoordinatesOutcome.SubmissionFailed,
            Reason: "The review could not be submitted. Try again; contact the operator if the failure continues.");
    }

    private static SubmitReviewByCoordinatesResult UnresolvableRevision()
    {
        return new SubmitReviewByCoordinatesResult(
            SubmitReviewByCoordinatesOutcome.RevisionUnresolvable,
            Reason: "The provider could not be asked for this pull request's current revision. Check the client's source-control connection and try again.");
    }

    /// <summary>Translates a synchronization decision into the answer the caller renders.</summary>
    private static SubmitReviewByCoordinatesResult MapOutcome(PullRequestSynchronizationOutcome outcome)
    {
        return outcome.ReviewDecision switch
        {
            PullRequestSynchronizationReviewDecision.Submitted =>
                new SubmitReviewByCoordinatesResult(SubmitReviewByCoordinatesOutcome.Submitted, outcome.JobId),
            PullRequestSynchronizationReviewDecision.DuplicateActiveJob =>
                new SubmitReviewByCoordinatesResult(
                    SubmitReviewByCoordinatesOutcome.DuplicateActiveJob,
                    outcome.JobId,
                    "A review of this exact revision is already running."),

            // Everything else declined to queue work and said why in its action summaries. Those sentences
            // are already written for a person, so they are the reason rather than a restatement of it.
            _ => new SubmitReviewByCoordinatesResult(
                SubmitReviewByCoordinatesOutcome.NotSubmittable,
                outcome.JobId,
                GetRefusalReason(outcome)),
        };
    }

    private static string GetRefusalReason(PullRequestSynchronizationOutcome outcome)
    {
        return outcome.ActionSummaries.Count > 0
            ? string.Join(' ', outcome.ActionSummaries)
            : "The pull request could not be submitted for review.";
    }

    // GitHub and Forgejo address a pull request by the owner and the name of its repository. The index or a
    // configuration can hold a path that now belongs to another repository, for example after a rename and a new
    // repository under the old name. The provider then answers for that repository, and its numeric identifier differs
    // from the one that the coverage authorized. A repository coordinate that is not a number, such as a bare name in a
    // request to the API, has no identifier to compare.
    private static bool ReportsAnotherRepository(ReviewDiscoveryItemDto item)
    {
        var addressed = item.Repository.ExternalRepositoryId.Trim();
        return item.ProviderRepositoryId is { } reported &&
               addressed.Length > 0 &&
               addressed.All(char.IsAsciiDigit) &&
               !string.Equals(addressed, reported.Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     Resolves missing repository names before native captured-repository projection.
    /// </summary>
    /// <remarks>
    ///     Resolution preserves the existing sequence: covering configuration, captured path identity,
    ///     provider discovery, then the saved project key. Native source policy owns the resulting
    ///     repository coordinates.
    /// </remarks>
    private async Task<RepositoryRef> ResolveRepositoryAsync(
        PullRequestCoverage coverage,
        ProviderHostRef host,
        SubmitReviewByCoordinatesCommand command,
        CancellationToken cancellationToken)
    {
        if (coverage.IndexedRepository is { } indexed &&
            string.Equals(indexed.ExternalRepositoryId, command.RepositoryId, StringComparison.OrdinalIgnoreCase))
        {
            return indexed;
        }

        var named = PullRequestCoverageResolver.FindNamedRepository(coverage, command.RepositoryId);
        if (named is not null && !string.IsNullOrWhiteSpace(named.Name))
        {
            return BuildRepositoryRef(coverage, host, command.RepositoryId, named.Name.Trim());
        }

        // Captured path identities provide a repository name before live discovery is needed.
        if (command.RepositoryId.Contains('/', StringComparison.Ordinal))
        {
            return BuildRepositoryRef(coverage, host, command.RepositoryId, command.RepositoryId);
        }

        var discovered = await this.TryDiscoverRepositoryAsync(coverage, host, command.RepositoryId, cancellationToken);
        if (discovered is not null)
        {
            return discovered;
        }

        return new RepositoryRef(host, command.RepositoryId, coverage.ProviderProjectKey, coverage.ProviderProjectKey);
    }

    private RepositoryRef BuildRepositoryRef(
        PullRequestCoverage coverage,
        ProviderHostRef host,
        string repositoryId,
        string repositoryName) =>
        providerRegistry.GetSourceIdentityPolicy(coverage.Provider).CreateCapturedRepository(
            host.HostBaseUrl, repositoryId, coverage.ProviderProjectKey, repositoryName);

    private async Task<RepositoryRef?> TryDiscoverRepositoryAsync(
        PullRequestCoverage coverage,
        ProviderHostRef host,
        string repositoryId,
        CancellationToken cancellationToken)
    {
        if (!providerRegistry.IsRegistered(coverage.Provider))
        {
            return null;
        }

        try
        {
            var discovery = providerRegistry.GetRepositoryDiscoveryProvider(coverage.Provider);
            var repositories = await discovery.ListRepositoriesAsync(
                coverage.ClientId,
                host,
                coverage.ProviderProjectKey,
                cancellationToken);

            return providerRegistry.GetSourceIdentityPolicy(coverage.Provider)
                .FindRepositoryByCapturedIdentity(repositories, repositoryId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Discovery is one way of learning a name, not an answer about the pull request. Failing the
            // whole request here would invent a failure the provider has not been asked about yet.
            LogDiscoveryFailed(logger, coverage.ClientId, coverage.Provider.ToString(), repositoryId, ex);
            return null;
        }
    }

    [LoggerMessage(
        EventId = 6311,
        Level = LogLevel.Information,
        Message =
            "No configuration of client {ClientId} covers repository {RepositoryId} pull request {PullRequestId}; refusing the review request.")]
    private static partial void LogNotCovered(ILogger logger, Guid clientId, string repositoryId, int pullRequestId);

    [LoggerMessage(
        EventId = 6312,
        Level = LogLevel.Warning,
        Message =
            "Could not resolve pull request {PullRequestId} on {Provider} for client {ClientId}; the review request is refused as unresolvable.")]
    private static partial void LogProviderUnreachable(
        ILogger logger,
        Guid clientId,
        string provider,
        int pullRequestId,
        Exception exception);

    [LoggerMessage(
        EventId = 6314,
        Level = LogLevel.Error,
        Message =
            "Review admission or submission failed for pull request {PullRequestId} for client {ClientId}.")]
    private static partial void LogSubmissionFailed(
        ILogger logger,
        Guid clientId,
        int pullRequestId,
        Exception exception);

    [LoggerMessage(
        EventId = 6315,
        Level = LogLevel.Warning,
        Message =
            "The review of pull request {PullRequestId} for client {ClientId} was queued, but the pause of its automatic reviews could not be removed.")]
    private static partial void LogSuppressionNotCleared(
        ILogger logger,
        Guid clientId,
        int pullRequestId,
        Exception exception);

    [LoggerMessage(
        EventId = 6313,
        Level = LogLevel.Debug,
        Message =
            "Repository discovery could not describe {RepositoryId} on {Provider} for client {ClientId}; continuing with the configured project key.")]
    private static partial void LogDiscoveryFailed(
        ILogger logger,
        Guid clientId,
        string provider,
        string repositoryId,
        Exception exception);

    [LoggerMessage(
        EventId = 6316,
        Level = LogLevel.Warning,
        Message =
            "The provider answered pull request {PullRequestId} of repository {RepositoryId} for client {ClientId} with repository {ReportedRepositoryId}; the review request is refused.")]
    private static partial void LogRepositoryMismatch(
        ILogger logger,
        Guid clientId,
        string repositoryId,
        string? reportedRepositoryId,
        int pullRequestId);
}
