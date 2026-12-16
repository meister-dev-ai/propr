// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Providers.Identity;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Application.Services;

/// <summary>
///     Builds the context the file reviews of a job run with: the results adopted from earlier reviews, the exclusion
///     rules and instructions of the repository, the review tools over the prepared workspace, the prompt overrides and
///     the behaviour settings of the client, and the linked work items of the pull request.
/// </summary>
public sealed partial class ReviewContextBuilder(
    IReviewJobExecutionStore jobs,
    ReviewJobReuse reuse,
    IScmProviderRegistry providerRegistry,
    IClientScmConnectionRepository scmConnectionRepository,
    IProtocolRecorder protocolRecorder,
    IReviewContextToolsFactory reviewContextToolsFactory,
    IRepositoryInstructionFetcher instructionFetcher,
    IRepositoryInstructionEvaluator instructionEvaluator,
    IRepositoryExclusionFetcher exclusionFetcher,
    IPromptOverrideService promptOverrideService,
    ITenantReasoningCapturePolicyProvider reasoningCapturePolicies,
    IFindingTypeVocabularyProvider findingTypeVocabularyProvider,
    IOptions<AiReviewOptions> options,
    ILogger<ReviewContextBuilder> logger)
{
    private const string LocalWorkspacePreparedEventName = "local_workspace_prepared";
    private const string LocalWorkspaceFailedEventName = "local_workspace_failed";
    private const string LocalWorkspaceFallbackAppliedEventName = "local_workspace_fallback_applied";

    /// <summary>
    ///     Adopts the prior results the scan state allows, and builds the context of the file reviews.
    /// </summary>
    /// <returns>
    ///     The context, and the paths whose results were carried forward. The context is null when every file was carried
    ///     forward with an empty delta, so no file review is needed.
    /// </returns>
    public async Task<(ReviewSystemContext? SystemContext, List<string> CarriedForwardPaths)> BuildAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewJobReuseState scanState,
        ReviewChatRuntime runtime,
        ReviewRepositoryWorkspacePreparationResult preparedWorkspace,
        ClientReviewSettings settings,
        CancellationToken ct)
    {
        var baselineJob = scanState.BaselineJob;
        var baselineIsFullCoverage = scanState.BaselineIsFullCoverage;
        var resumeJob = scanState.ResumeJob;
        var changedFilePaths = pr.ChangedFiles.Select(f => f.Path).ToList();
        var changedPathsSet = new HashSet<string>(changedFilePaths, StringComparer.OrdinalIgnoreCase);

        // Fetch exclusion rules up front: on the partial-baseline (full-fetch) path a baseline-reviewed
        // file that now matches an exclusion rule is excluded and not carried forward stale.
        var exclusionRules = await this.FetchExclusionRulesAsync(job, pr, ct);

        // Same-revision resume (files changed at this revision) and cross-revision carry-forward (unchanged
        // files) must never both write a result row for the same path. Resume runs first so a result computed
        // at the current revision wins over an inherited one from an earlier revision.
        // Case-insensitive to match changedPathsSet so the no-duplicate guarantee holds even when resume and
        // carry-forward emit the same logical path in different casing (e.g. src/File.cs vs src/file.cs).
        var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await reuse.ResumePriorFileResultsAsync(job, resumeJob, changedPathsSet, claimedPaths, ct);

        // Against a partial baseline the fetch holds every file of the pull request, and a file the baseline
        // reviewed carries forward only when it did not change since the baseline. The mirror of the workspace
        // answers that by comparing the head of the baseline with the reviewed head.
        var pathsChangedSinceBaseline = baselineJob is not null && !baselineIsFullCoverage
            ? await LoadPathsChangedSinceAsync(preparedWorkspace.Workspace, baselineJob, ct)
            : null;
        var carriedForwardPaths = await reuse.CarryForwardBaselineResultsAsync(
            job, baselineJob, baselineIsFullCoverage, changedPathsSet, pathsChangedSinceBaseline, exclusionRules, claimedPaths, ct);

        if (changedFilePaths.Count == 0 && (carriedForwardPaths.Count > 0 || resumeJob is not null))
        {
            return (null, carriedForwardPaths);
        }

        var behaviour = settings.Behaviour;
        var captureReasoning = await this.ResolveTenantReasoningCaptureAsync(job.ClientId, ct);

        // The output language and the tenant's per-file limits are carried on the context, so every stage of this
        // review states the same language and reads the same numbers, whether it runs here or on a runner.
        var tenantReviewLimits = settings.Limits;

        if (!preparedWorkspace.Succeeded)
        {
            var failure = preparedWorkspace.Failure;
            throw new InvalidOperationException($"Local review workspace preparation failed at stage '{failure?.Stage}' ({failure?.Code}): {failure?.Message}");
        }

        await this.RecordWorkspaceProtocolAsync(job, preparedWorkspace, ct);

        var reviewTools = reviewContextToolsFactory.Create(
            new ReviewContextToolsRequest(
                job.CodeReviewReference,
                pr.SourceBranch,
                job.IterationId,
                job.ClientId,
                job.ProCursorSourceScopeMode == ProCursorSourceScopeMode.SelectedSources
                    ? job.ProCursorSourceIds
                    : null,
                job.OrganizationUrl,
                pr.TargetBranch,
                pr.ChangedFiles.Select(ChangedPathSnapshot.FromChangedFile).ToList().AsReadOnly(),
                MaxFileSizeBytes: tenantReviewLimits.MaxFileSizeBytes,
                Workspace: preparedWorkspace.Workspace,
                WorkspaceLease: preparedWorkspace.Workspace?.Lease,
                WorkspaceFailure: preparedWorkspace.Failure));
        var fetchedInstructions = await instructionFetcher.FetchAsync(
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            pr.TargetBranch,
            job.ClientId,
            ct);
        var relevantInstructions = fetchedInstructions.Count > 0
            ? await instructionEvaluator.EvaluateRelevanceAsync(fetchedInstructions, changedFilePaths, ct)
            : [];

        var systemContext = new ReviewSystemContext(behaviour.CustomSystemMessage, relevantInstructions, reviewTools)
        {
            FindingTypeVocabulary = await FindingTypeVocabularyLoader.LoadAsync(findingTypeVocabularyProvider, job.ClientId, logger, ct),
            DefaultReviewChatClient = runtime.ChatClient,
            DefaultReviewModelId = job.AiModel,
            LogicalModelName = runtime.LogicalModelName,
            ConfiguredModelId = runtime.ConfiguredModelId,
            ProviderScope = ProviderSourceIdentity.FromReviewJob(job, providerRegistry.GetSourceIdentityPolicy(job.Provider)).Value,
            SourceConnectionId = await this.ResolveModelEvidenceSourceConnectionAsync(job, ct),
            RuntimeConnectionId = job.AiConnectionId,
            RuntimeCapabilities = runtime.Capabilities,
            EnableMultiPassUnion = behaviour.EnableMultiPassUnion,
            GroupFileReviews = job.GroupFileReviews,
            GroupFileReviewMaxInputTokens = job.GroupFileReviewMaxInputTokens,
            IncludeLinkedItemsInContext = behaviour.IncludeLinkedItemsInContext,
            ReviewPasses = behaviour.ReviewPasses,
            BaselineReasoningLevel = behaviour.BaselineReasoningLevel,
            ExclusionRules = exclusionRules,
            ModelId = job.AiModel,
            ProtocolRecorder = protocolRecorder,
            Temperature = job.ReviewTemperature,
            PromptOverrides = await this.LoadPromptOverridesAsync(job.ClientId, ct),
            ReviewWorkspace = preparedWorkspace.Workspace,
            OutputLanguage = behaviour.OutputLanguage,
            CaptureReasoning = captureReasoning,
            MaxFileSizeBytes = tenantReviewLimits.MaxFileSizeBytes,
            MaxStructuralParseBytes = tenantReviewLimits.MaxStructuralParseBytes,
        };

        return (systemContext, carriedForwardPaths);
    }

    /// <summary>
    ///     Discovers the work items or issues linked to the pull request, when the client opted in, and attaches a
    ///     bounded, deduplicated summary to the pull request so it renders into the review prompt.
    /// </summary>
    /// <remarks>
    ///     A discovery error leaves the review to proceed without linked-item context. Item titles and bodies are never
    ///     logged.
    /// </remarks>
    public async Task<PullRequest> AttachLinkedItemsAsync(
        ReviewJob job,
        PullRequest pr,
        ReviewSystemContext systemContext,
        CancellationToken ct)
    {
        if (!systemContext.IncludeLinkedItemsInContext)
        {
            return pr;
        }

        try
        {
            var provider = providerRegistry.GetLinkedItemProvider(job.Provider);
            var discovered = await provider.DiscoverLinkedItemsAsync(job.ClientId, pr, ct);
            var bounded = LinkedItemContextBounding.Bound(
                discovered,
                options.Value.MaxLinkedItemsInContext,
                options.Value.MaxLinkedItemDescriptionChars,
                out var droppedCount);

            if (bounded.Count == 0)
            {
                return pr;
            }

            LogLinkedItemsAttached(logger, job.Id, discovered.Count, bounded.Count, droppedCount);
            return pr with { LinkedItems = bounded };
        }
        catch (Exception ex)
        {
            LogLinkedItemsSkipped(logger, job.Id, ex);
            return pr;
        }
    }

    // Reasoning can contain verbatim source, so the tenant owning the job's client decides whether it is written
    // into the protocol. Resolved once per job and carried on the context, because the installation options are a
    // process singleton and two tenants' jobs run in the same process. A tenant that states no policy leaves the value
    // unstated: the installation switch then decides where the reasoning summary is requested and where the turn is
    // recorded.
    private async Task<bool?> ResolveTenantReasoningCaptureAsync(Guid clientId, CancellationToken ct)
    {
        return (await reasoningCapturePolicies.GetForClientAsync(clientId, ct)).AsOverride();
    }

    // The paths that changed between the head of the baseline and the reviewed head, or null when the workspace
    // cannot compare the two revisions or the baseline has no recorded head.
    private static async Task<IReadOnlySet<string>?> LoadPathsChangedSinceAsync(
        IReviewRepositoryWorkspace? workspace,
        ReviewJob baselineJob,
        CancellationToken ct)
    {
        return workspace is null || string.IsNullOrWhiteSpace(baselineJob.RevisionHeadSha)
            ? null
            : await workspace.GetPathsChangedSinceAsync(baselineJob.RevisionHeadSha, ct);
    }

    // Fetches the repository exclusion rules for the review target branch. IRepositoryExclusionFetcher returns defaults
    // on failure by contract; the catch covers an implementation that throws anyway.
    private async Task<ReviewExclusionRules> FetchExclusionRulesAsync(ReviewJob job, PullRequest pr, CancellationToken ct)
    {
        try
        {
            return await exclusionFetcher.FetchAsync(
                job.OrganizationUrl,
                job.ProjectId,
                job.RepositoryId,
                pr.TargetBranch,
                job.ClientId,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch exclusion rules for job {JobId}; using defaults", job.Id);
            return ReviewExclusionRules.Default;
        }
    }

    private async Task<Guid?> ResolveModelEvidenceSourceConnectionAsync(ReviewJob job, CancellationToken ct)
    {
        try
        {
            var host = job.ProviderHost;
            var connections = await scmConnectionRepository.GetByClientIdAsync(job.ClientId, ct);
            return RetentionConnectionResolver.Resolve(connections, host.Provider, host.HostBaseUrl)?.Id;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("Model evidence source connection unavailable for job {JobId}: {FailureType}", job.Id, exception.GetType().Name);
            return null;
        }
    }

    // Loads the prompt overrides of every known prompt key for the client. Any failure leaves the review with the
    // global defaults.
    private async Task<IReadOnlyDictionary<string, string>> LoadPromptOverridesAsync(Guid clientId, CancellationToken ct)
    {
        try
        {
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in PromptOverride.ValidPromptKeys)
            {
                var text = await promptOverrideService.GetOverrideAsync(clientId, null, key, ct);
                if (text is not null)
                {
                    overrides[key] = text;
                }
            }

            return overrides;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to load prompt overrides for client {ClientId}; review will proceed with global defaults",
                clientId);
            return new Dictionary<string, string>();
        }
    }

    private async Task RecordWorkspaceProtocolAsync(
        ReviewJob job,
        ReviewRepositoryWorkspacePreparationResult workspacePreparation,
        CancellationToken ct)
    {
        if (!workspacePreparation.Succeeded && workspacePreparation.Failure is null)
        {
            return;
        }

        var protocolId = jobs.GetById(job.Id)?.Protocols
            .OrderByDescending(protocol => protocol.StartedAt)
            .FirstOrDefault()?.Id;
        if (!protocolId.HasValue)
        {
            return;
        }

        if (workspacePreparation.Workspace is not null)
        {
            var details = JsonSerializer.Serialize(
                new
                {
                    attempted = true,
                    prepared = true,
                    fallbackApplied = false,
                    workspaceKey = workspacePreparation.Workspace.Lease.WorkspaceKey,
                });
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspacePreparedEventName,
                details,
                details,
                null,
                ct);
            return;
        }

        if (workspacePreparation.Failure is not null)
        {
            var failureDetails = JsonSerializer.Serialize(
                new
                {
                    attempted = true,
                    prepared = false,
                    fallbackApplied = true,
                    stage = workspacePreparation.Failure.Stage,
                    code = workspacePreparation.Failure.Code,
                    message = workspacePreparation.Failure.Message,
                });
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspaceFailedEventName,
                failureDetails,
                failureDetails,
                null,
                ct);
            await protocolRecorder.RecordReviewStrategyEventAsync(
                protocolId.Value,
                LocalWorkspaceFallbackAppliedEventName,
                failureDetails,
                failureDetails,
                null,
                ct);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message =
            "Attached linked items to the review context for job {JobId}: {DiscoveredCount} discovered, {InjectedCount} injected, {DroppedCount} dropped by cap.")]
    private static partial void LogLinkedItemsAttached(
        ILogger logger,
        Guid jobId,
        int discoveredCount,
        int injectedCount,
        int droppedCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Linked-item discovery unavailable for job {JobId}; proceeding without linked-item context.")]
    private static partial void LogLinkedItemsSkipped(ILogger logger, Guid jobId, Exception ex);
}

/// <summary>The chat runtime a review job resolved for its default review purpose.</summary>
/// <param name="ChatClient">The chat client of the runtime.</param>
/// <param name="Capabilities">What the runtime supports during an agentic review.</param>
/// <param name="LogicalModelName">The logical model name, when the runtime was resolved through one.</param>
/// <param name="ConfiguredModelId">The id of the configured model.</param>
public sealed record ReviewChatRuntime(
    IChatClient ChatClient,
    AgentReviewRuntimeCapabilities Capabilities,
    string? LogicalModelName,
    Guid? ConfiguredModelId);
