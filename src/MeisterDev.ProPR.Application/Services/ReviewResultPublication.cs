// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Providers.Identity;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Publishes the result of a review on the pull request and completes the job: the publication policy of the client,
///     the posting through the provider adapter, the auto-resolution of posted threads, the records of what was posted,
///     and the posting protocol.
/// </summary>
/// <remarks>
///     An in-process review, the partial result of a failed review and the result of a runner all end in this one
///     publication, so deduplication, thread memory, posted-comment origins and per-thread failure isolation apply to
///     each of them in the same way.
/// </remarks>
public sealed partial class ReviewResultPublication(
    IReviewJobExecutionStore jobs,
    IScmProviderRegistry providerRegistry,
    IClientRegistry clientRegistry,
    IProtocolRecorder protocolRecorder,
    IReviewJobLeaseStore leaseStore,
    IOptions<PublicApplicationOptions> publicApplicationOptions,
    ICodeInsightFindingIngestionService codeInsightFindingIngestionService,
    PostedReviewCommentRecorder postedComments,
    PostedThreadAutoResolver autoResolver,
    ReviewPostingProtocol postingProtocol,
    ILogger<ReviewResultPublication> logger)
{
    /// <summary>
    ///     Publishes <paramref name="result" /> on <paramref name="pr" /> and stores it as the result of the job.
    /// </summary>
    /// <returns>
    ///     Whether the store completed the job. A refused publication mark, a publication that a stop ended and a
    ///     completion that the store refused return false.
    /// </returns>
    public async Task<bool> PublishAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewResult result,
        int? compareToIterationId,
        ClientPublicationSettings publicationSettings,
        CancellationToken ct)
    {
        Guid? protocolId = null;
        try
        {
            protocolId = await protocolRecorder.BeginAsync(job.Id, job.RetryCount + 1, "posting", ct: ct);
        }
        catch (Exception ex)
        {
            LogProtocolBeginFailed(logger, job.Id, ex);
        }

        // Publication is the one stretch that must not be interrupted: taking the job back while comments
        // are going out is how the same review gets posted twice. Marking it protects the job from reclaim
        // until publication finishes or its own, longer timeout passes.
        //
        // The mark is refused when the job is no longer Processing, which covers stopped, superseded and
        // already terminal. That refusal answers whether this review should be posted at all. Publishing
        // over it puts a review on the pull request for work that was already decided against. The clearest
        // case is a push that supersedes this job while its comments are going out, after which the stale
        // review is posted anyway. The status guard further down only runs after the comments have been
        // posted, so it cannot be what stops this.
        if (!await leaseStore.TryMarkPublishingAsync(job.Id, ct: ct))
        {
            if (protocolId.HasValue)
            {
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Excluded", 0, 0, 0, 0, null, ct);
            }

            LogPublicationAbandoned(logger, job.Id);
            return false;
        }

        // A stop stored after the mark reaches this instance through the lease heartbeat only at its next renewal, and
        // the comments would keep going out until then. The provider adapter therefore runs this check before each
        // write: it reads the stored status and ends the publication at the first stop it finds. The check cancels the
        // token the publication runs under before it throws, so an adapter that keeps posting after a failed comment
        // lets the stop through. One status read by primary key per write costs little next to the provider request
        // that follows it. A failed read does not hold back the write, because the lease heartbeat still reports a
        // stop at its next renewal.
        using var publication = CancellationTokenSource.CreateLinkedTokenSource(ct);
        JobStatus? stoppedWith = null;
        Func<CancellationToken, Task> endPublicationIfStopped = async _ =>
        {
            JobStatus? status;
            try
            {
                status = await jobs.GetStatusAsync(job.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogPublicationStopCheckFailed(logger, job.Id, ex);
                return;
            }

            if (!ReviewStopStatuses.Contains(status))
            {
                return;
            }

            stoppedWith = status;
            await publication.CancelAsync();
            publication.Token.ThrowIfCancellationRequested();
        };

        // These variables are declared outside the try block, so a publication that ends with a stop, a cancellation or
        // an error still records the comments that the provider posted before the end.
        ReviewResult? publishResult = null;
        ReviewCommentPostingDiagnosticsDto? diagnostics = null;
        var autoResolvedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        var postedCommentsRecorded = false;

        try
        {
            var preparedResult = this.PrepareResultForPublication(job, pr, result);

            // The client's post configuration governs SCM PUBLICATION only. The persisted result below keeps
            // every finding, so a withheld one is still visible in the review record ("no comment posted" is
            // not "no review"). The published summary carries the count, so what was held back can be read on
            // the pull request itself and not only by someone who opens ProPR.
            var publicationFilter = new ReviewPublicationSettings(
                publicationSettings.MinimumSeverityToPost,
                publicationSettings.WithholdOutOfScopeFindings,
                publicationSettings.MinimumRiskSeverityToPost,
                publicationSettings.FindingTypeDestinations,
                publicationSettings.MaximumFindingsToPost);
            var publicationPolicy = ReviewPublicationPolicy.Apply(
                preparedResult,
                publicationFilter,
                this.TryBuildReviewRecordLink(job.Id));
            publishResult = publicationPolicy.PublishResult;

            // The persisted result differs from the prepared one only in a synthesized concern that the policy left out
            // because it restates posted findings: the record keeps it as a withheld finding with that reason.
            var publicationResult = publicationPolicy.RecordResult;

            // The posting switch is read here and not taken from the settings of the job start, so an operator who
            // switches posting off stops a running job from posting.
            var currentSettings = await clientRegistry.GetReviewSettingsAsync(job.ClientId, ct) ?? ClientReviewSettings.Default;
            var scmCommentPostingEnabled = currentSettings.Publication.ScmCommentPostingEnabled;
            var publicationIdentity = this.ResolvePublicationIdentity(job, pr);
            diagnostics = ReviewCommentPostingDiagnosticsDto.Empty(
                publicationResult.Comments.Count + publicationResult.CarriedForwardCandidatesSkipped,
                publicationResult.CarriedForwardCandidatesSkipped);

            if (scmCommentPostingEnabled)
            {
                var publicationRevision = await this.ResolvePublicationReviewRevisionAsync(job, ct);
                var publicationContext = this.BuildPublicationContext(
                        job,
                        pr,
                        publicationRevision,
                        publicationIdentity,
                        compareToIterationId) with
                    {
                        FindingBadgeStyle = publicationSettings.FindingBadgeStyle,
                        BeforeProviderWrite = endPublicationIfStopped,
                    };
                if (publishResult.Comments.Any(comment => comment.SuggestedFix is not null))
                {
                    try
                    {
                        var latest = await providerRegistry.GetCodeReviewQueryService(job.Provider)
                            .GetLatestRevisionAsync(job.ClientId, job.CodeReviewReference, ct);
                        publicationContext = publicationContext with { CurrentHeadSha = latest?.HeadSha };
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex, "Could not confirm the current revision for suggested fixes in job {JobId}; replacements will be ordinary code.", job.Id);
                    }
                }

                diagnostics = await providerRegistry.GetCodeReviewPublicationService(job.Provider)
                    .PublishReviewAsync(
                        job.ClientId,
                        job.CodeReviewReference,
                        publicationRevision,
                        publishResult,
                        publicationIdentity,
                        publication.Token,
                        publicationContext);

                await autoResolver.ResolveAsync(
                    job,
                    publishResult,
                    diagnostics,
                    publicationSettings.AutoResolveSeverities,
                    autoResolvedThreadIds,
                    endPublicationIfStopped,
                    publication.Token);
            }

            // The store refuses the completion when the job was stopped after the last check of its stored status, for
            // example while the provider posted the last comment. The comments that the publication posted exist on the
            // pull request in both cases, so their origins and the index of posted findings are recorded. The
            // code-insight findings describe a completed review, so the service collects them only for a completed job.
            var completed = await jobs.SetResultAsync(job.Id, publicationResult, ct);

            await postedComments.RecordCommentOriginsAsync(job, diagnostics, ct);

            // Both take the list the poster worked from. Pairing findings to the threads they became, and reading back
            // the ordinals the poster stamped, are only correct against that same list: the publication policy above can
            // drop findings, and every one it drops shifts the alignment.
            await postedComments.IndexPostedFindingsAsync(job, publishResult, diagnostics, autoResolvedThreadIds, ct);
            postedCommentsRecorded = true;

            if (completed)
            {
                await this.CollectCodeInsightFindingsAsync(job, pr, publicationResult, diagnostics, publishResult, scmCommentPostingEnabled, ct);
            }

            if (protocolId.HasValue)
            {
                await postingProtocol.RecordPostingDiagnosticsAsync(protocolId.Value, diagnostics, ct);
                await postingProtocol.RecordSuppressedFindingsAsync(
                    protocolId.Value,
                    diagnostics,
                    ReviewFindingPublicationMapper.MapPublishedOrdinalsToPersisted(publicationResult.Comments, publishResult.Comments),
                    ct);

                // Only when comments were going out. With posting disabled nothing was published, so there is nothing
                // the policy kept off the pull request either.
                if (scmCommentPostingEnabled)
                {
                    await postingProtocol.RecordWithheldFindingsAsync(protocolId.Value, publicationPolicy, ct);
                }

                // A refused completion closes the posting protocol with the outcome that a stop writes to the open
                // protocols of its job.
                await protocolRecorder.SetCompletedAsync(protocolId.Value, completed ? "Completed" : "Abandoned", 0, 0, 0, 0, null, ct);
            }

            if (completed)
            {
                LogReviewCompleted(logger, job.Id);
            }
            else
            {
                LogStoppedBeforeCompletion(logger, job.Id);
            }

            return completed;
        }
        catch (OperationCanceledException ex) when (stoppedWith is { } status)
        {
            // The job keeps its stored status and is not completed, as for a stop that the lease heartbeat reports while
            // the comments go out. The comments posted before the stop are recorded. The posting protocol is closed with
            // the outcome that a stop writes to the open protocols of its job. A stop has closed it already, and a
            // supersede at intake leaves it open.
            if (!postedCommentsRecorded)
            {
                await this.RecordCommentsOfEndedPublicationAsync(job, protocolId, publishResult, diagnostics, autoResolvedThreadIds, ex);
            }

            if (protocolId.HasValue)
            {
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Abandoned", 0, 0, 0, 0, null, ct);
            }

            LogPublicationStopped(logger, job.Id, status);
            return false;
        }
        catch (Exception ex)
        {
            // A cancellation from the lease heartbeat or a shutdown, and an error after the provider posted comments, end
            // the publication here. The comments that exist on the pull request are recorded before the failure is.
            if (!postedCommentsRecorded)
            {
                await this.RecordCommentsOfEndedPublicationAsync(job, protocolId, publishResult, diagnostics, autoResolvedThreadIds, ex);
            }

            if (protocolId.HasValue)
            {
                // A total publication failure still carries the per-thread provider errors — record them so the
                // diagnostics are not lost when nothing posted.
                if (ex is ReviewCommentPublicationFailedException publicationFailure)
                {
                    await postingProtocol.RecordPostingDiagnosticsAsync(protocolId.Value, publicationFailure.Diagnostics, ct);
                }

                await protocolRecorder.RecordMemoryEventAsync(
                    protocolId.Value,
                    "memory_operation_failed",
                    JsonSerializer.Serialize(
                        new
                        {
                            operation = "publish_review_result",
                            jobId = job.Id,
                            pullRequestId = job.PullRequestId,
                            iterationId = job.IterationId,
                            repositoryId = job.RepositoryId,
                            clientId = job.ClientId,
                            errorType = ex.GetType().FullName,
                            errorMessage = ex.Message,
                        }),
                    $"Failed while posting the review result: {ex.Message}",
                    ct);
                await protocolRecorder.SetCompletedAsync(protocolId.Value, "Failed", 0, 0, 0, 0, null, ct);
            }

            throw;
        }
        finally
        {
            // Publication is over either way, so the job stops being protected from reclaim. Uses a token of its
            // own: a cancelled review still has to give this protection back.
            await leaseStore.ClearPublishingAsync(job.Id, CancellationToken.None);
        }
    }

    // Records the origins and the index of the comments that a publication posted before it ended without reaching its
    // own recording, so a later review of the pull request does not post the same findings again. A provider adapter
    // that a cancellation interrupts carries the comments it posted in its exception, and the posting protocol receives
    // those diagnostics as well. After the adapter returned, the diagnostics it returned hold the posted comments. The
    // writes run without the caller's token, because that token can be the cancelled one. Both index writes catch their
    // own failures and are idempotent, so a write that ran before the end and runs again here adds nothing.
    private async Task RecordCommentsOfEndedPublicationAsync(
        ReviewJob job,
        Guid? protocolId,
        ReviewResult? publishResult,
        ReviewCommentPostingDiagnosticsDto? diagnostics,
        IReadOnlySet<string> autoResolvedThreadIds,
        Exception end)
    {
        var interrupted = end as ReviewPublicationInterruptedException;
        var posted = interrupted?.Diagnostics ?? diagnostics;
        if (publishResult is null || posted is null)
        {
            return;
        }

        await postedComments.RecordCommentOriginsAsync(job, posted, CancellationToken.None);
        await postedComments.IndexPostedFindingsAsync(job, publishResult, posted, autoResolvedThreadIds, CancellationToken.None);
        if (interrupted is not null && protocolId.HasValue)
        {
            await postingProtocol.RecordPostingDiagnosticsAsync(protocolId.Value, interrupted.Diagnostics, CancellationToken.None);
        }
    }

    // Passive code-insight observer: materialise the increment's findings as durable records with stable
    // identifiers, so quality analytics have something to attach tags, dispositions, and roll-ups to. This
    // runs after the review result is persisted and decided, over the UNFILTERED finding set: the
    // minimum-severity filter governs provider publication only, and a suppressed finding is still a
    // finding that was produced. It never alters review behaviour, deduplication, memory, or the scope
    // snapshot.
    private async Task CollectCodeInsightFindingsAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewResult result,
        ReviewCommentPostingDiagnosticsDto diagnostics,
        ReviewResult publishedResult,
        bool postingEnabled,
        CancellationToken ct)
    {
        try
        {
            var observedAt = DateTimeOffset.UtcNow;
            var revisionKey = ReviewRevisionKeys.GetStoredKey(job.ReviewRevisionReference, job.IterationId);

            var evt = new ReviewFindingsProducedEvent(
                job.ClientId,
                job.RepositoryId,
                job.PullRequestId,
                job.Id,
                revisionKey,
                pr.Status.ToString(),
                observedAt,
                ReviewFindingPublicationMapper.BuildProducedFindings(
                    result.Comments, publishedResult.Comments, diagnostics, postingEnabled,
                    ProviderSourceIdentity.FromReviewJob(job, providerRegistry.GetSourceIdentityPolicy(job.Provider)).Value,
                    result.WithheldFindings),
                pr.RepositoryName);

            await codeInsightFindingIngestionService.HandleReviewFindingsProducedAsync(evt, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Code-insight collection failed for PR {PullRequestId}; continuing without collecting.",
                job.PullRequestId);
        }
    }

    /// <summary>
    ///     Returns where this job's review can be read in ProPR, or <see langword="null" /> when the installation
    ///     has no configured public address.
    /// </summary>
    /// <remarks>
    ///     The job protocol view lists every finding the review produced, including the ones publication held
    ///     back, each with its severity and its scope label. A reader of a withheld-findings note finds the held-back
    ///     findings on that page, and the link needs only the job id.
    /// </remarks>
    private Uri? TryBuildReviewRecordLink(Guid jobId)
    {
        // An installation that never configured a public address publishes the counts without a link and does not
        // guess a host.
        var uiOrigin = publicApplicationOptions.Value.UiOrigin;

        return Uri.TryCreate(uiOrigin, UriKind.Absolute, out var origin)
            ? new Uri(origin, $"/jobs/{jobId.ToString("D", CultureInfo.InvariantCulture)}/protocol")
            : null;
    }

    private ReviewResult PrepareResultForPublication(ReviewJob job, PullRequest pr, ReviewResult result)
    {
        var prepared = providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).PrepareResult(pr, result);
        if (prepared.DowngradedCount > 0)
        {
            logger.LogInformation(
                "Downgraded {DowngradedCount} {Provider} inline review comment(s) to overview comments for job {JobId} because the referenced lines were not inserted diff lines.",
                prepared.DowngradedCount, job.Provider, job.Id);
        }

        return prepared.Result;
    }

    // A review is published under the account the pull request fetch authenticated as. When the fetch returned no
    // account, the review is published under the fallback identity, which is named by the key of the connection, and
    // ProPR logs a warning so that an operator can check the connection. The heading of the review summary is the same
    // for both identities.
    private ReviewerIdentity ResolvePublicationIdentity(ReviewJob job, PullRequest pr)
    {
        var account = !string.IsNullOrWhiteSpace(pr.AuthorizedIdentityName)
            ? pr.AuthorizedIdentityName
            : pr.AuthorizedIdentityId?.ToString("D");
        if (account is null)
        {
            var fallback = FallbackPublicationIdentity.For(job);
            LogPublicationIdentityUnknown(logger, job.Id, job.PullRequestId, fallback.Login, job.Provider);
            return fallback;
        }

        var isBot = providerRegistry.GetIdentityPolicy(job.Provider).IsPublicationBot(account);
        return new ReviewerIdentity(job.ProviderHost, account, account, account, isBot);
    }

    private ReviewPublicationContext BuildPublicationContext(
        ReviewJob job, PullRequest pr, ReviewRevision revision, ReviewerIdentity publicationIdentity, int? compareToIterationId) =>
        new(
            job.CodeReviewReference, revision, publicationIdentity, pr.ExistingThreads ?? [],
            providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).CreatePublicationContext(compareToIterationId));

    private async Task<ReviewRevision> ResolvePublicationReviewRevisionAsync(ReviewJob job, CancellationToken ct)
    {
        var reviewRevision = job.ReviewRevisionReference;
        if (providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).RequiresLiveRevisionRefresh(reviewRevision))
        {
            var latestRevision = await providerRegistry
                .GetCodeReviewQueryService(job.Provider)
                .GetLatestRevisionAsync(job.ClientId, job.CodeReviewReference, ct);

            if (latestRevision is not null)
            {
                logger.LogInformation(
                    "Refreshed invalid or missing review revision before publication for job {JobId} and provider {Provider}.",
                    job.Id,
                    job.Provider);
                return latestRevision;
            }
        }

        return providerRegistry.GetCodeReviewPreparationPolicy(job.Provider).ResolveStoredRevision(job);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to begin protocol recording for job {JobId} — review continues without tracing")]
    private static partial void LogProtocolBeginFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Abandoned publication for job {JobId}: the job is no longer processing, so its review was not posted")]
    private static partial void LogPublicationAbandoned(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Stopped publication for job {JobId} before the next write to the provider: its stored status is {Status}")]
    private static partial void LogPublicationStopped(ILogger logger, Guid jobId, JobStatus status);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Did not complete job {JobId}: the job was stopped before its completion. Its stored status records a stop, a cancellation, a supersede or a refused admission, or the job no longer exists. The job keeps its stored status, and the comments that its publication posted stay on the pull request")]
    private static partial void LogStoppedBeforeCompletion(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not read the stored status of job {JobId} before a write to the provider; the write goes ahead")]
    private static partial void LogPublicationStopCheckFailed(ILogger logger, Guid jobId, Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Completed review for job {JobId}")]
    private static partial void LogReviewCompleted(ILogger logger, Guid jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "Review job {JobId} is published on pull request {PullRequestId} under the connection key {ConnectionKey}, because the {Provider} fetch of the pull request returned no account for the connection")]
    private static partial void LogPublicationIdentityUnknown(ILogger logger, Guid jobId, int pullRequestId, string connectionKey, ScmProvider provider);
}
