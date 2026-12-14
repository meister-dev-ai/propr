// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Budgeting.Models;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.ExecutionAuthority;
using MeisterDev.ProPR.Application.Features.Providers.Identity;
using MeisterDev.ProPR.Application.Features.ReviewArchive;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution;
using MeisterDev.ProPR.Application.Features.ThreadOwnership;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Application.Support;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.Events;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Extensibility.Execution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using System.Globalization;
using System.Text.Json;
using System.Text;

namespace MeisterDev.ProPR.TestSupport;

/// <summary>
///     Builds a <see cref="ReviewOrchestrationService" /> for a test. A test sets the services it observes or controls.
///     Every service it leaves unset is a substitute, and the services whose absence used to switch a function off are
///     substitutes that answer as the switched-off function does: every provider is enabled, no budget cap is set, no
///     execution authority is active, no prompt is overridden, the workspace is prepared, publishing is never held by
///     another lease, and a skipped job is deleted.
/// </summary>
public sealed class ReviewOrchestrationServiceBuilder
{
    public IReviewJobExecutionStore? Jobs { get; set; }

    public IPullRequestFetcher? PrFetcher { get; set; }

    public IScmProviderRegistry? ProviderRegistry { get; set; }

    public IClientRegistry? ClientRegistry { get; set; }

    public IReviewPrScanWatermarkStore? PrScanRepository { get; set; }

    public IProtocolRecorder? ProtocolRecorder { get; set; }

    public IReviewContextToolsFactory? ReviewContextToolsFactory { get; set; }

    public IRepositoryInstructionFetcher? InstructionFetcher { get; set; }

    public IRepositoryExclusionFetcher? ExclusionFetcher { get; set; }

    public IRepositoryInstructionEvaluator? InstructionEvaluator { get; set; }

    public IOptions<AiReviewOptions>? Options { get; set; }

    public ILogger<ReviewOrchestrationService>? Logger { get; set; }

    public IAiRuntimeResolver? AiRuntimeResolver { get; set; }

    public IFileByFileReviewOrchestrator? FileByFileReviewOrchestrator { get; set; }

    public IPromptOverrideService? PromptOverrideService { get; set; }

    public IProviderActivationService? ProviderActivationService { get; set; }

    public IReviewRepositoryWorkspaceManager? WorkspaceManager { get; set; }

    public IClientScmConnectionRepository? ScmConnectionRepository { get; set; }

    public IReviewArchiveIngestionService? ReviewArchiveIngestionService { get; set; }

    public IPostedCommentOriginStore? PostedCommentOriginStore { get; set; }

    public ICodeInsightFindingIngestionService? CodeInsightFindingIngestionService { get; set; }

    public IBudgetCapsProvider? BudgetCapsProvider { get; set; }

    public IReviewSpendAccumulator? SpendAccumulator { get; set; }

    public IBudgetScopeAccessor? BudgetScopeAccessor { get; set; }

    public IBudgetEventPublisher? BudgetEventPublisher { get; set; }

    public IPostedFindingIndex? PostedFindingIndex { get; set; }

    public IReviewJobLeaseStore? LeaseStore { get; set; }

    public IOptions<PublicApplicationOptions>? PublicApplicationOptions { get; set; }

    public ITenantReasoningCapturePolicyProvider? ReasoningCapturePolicies { get; set; }

    public IReviewAdmissionNotice? AdmissionNotice { get; set; }

    public IExecutionScopeAccessor? ExecutionScopeAccessor { get; set; }

    public IExecutionAdmission? ExecutionAdmission { get; set; }

    public IFindingTypeVocabularyProvider? FindingTypeVocabularyProvider { get; set; }

    public IReviewTimeLimitReader? TimeLimits { get; set; }

    public ISkippedReviewJobStore? SkippedJobs { get; set; }

    public ReviewOrchestrationService Build()
    {
        return new ReviewOrchestrationService(
            this.Jobs ?? Substitute.For<IReviewJobExecutionStore>(),
            this.PrFetcher ?? Substitute.For<IPullRequestFetcher>(),
            this.ProviderRegistry ?? Substitute.For<IScmProviderRegistry>(),
            this.ClientRegistry ?? Substitute.For<IClientRegistry>().ServeReviewSettingsFromSingleReads(),
            this.PrScanRepository ?? Substitute.For<IReviewPrScanWatermarkStore>(),
            this.ProtocolRecorder ?? Substitute.For<IProtocolRecorder>(),
            this.ReviewContextToolsFactory ?? Substitute.For<IReviewContextToolsFactory>(),
            this.InstructionFetcher ?? Substitute.For<IRepositoryInstructionFetcher>(),
            this.ExclusionFetcher ?? Substitute.For<IRepositoryExclusionFetcher>(),
            this.InstructionEvaluator ?? Substitute.For<IRepositoryInstructionEvaluator>(),
            this.Options ?? Microsoft.Extensions.Options.Options.Create(new AiReviewOptions()),
            this.Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ReviewOrchestrationService>.Instance,
            this.AiRuntimeResolver ?? Substitute.For<IAiRuntimeResolver>(),
            this.FileByFileReviewOrchestrator ?? Substitute.For<IFileByFileReviewOrchestrator>(),
            this.PromptOverrideService ?? NoPromptOverrides(),
            this.ProviderActivationService ?? EnabledProviders(),
            this.WorkspaceManager ?? PreparedWorkspaces(),
            this.ScmConnectionRepository ?? Substitute.For<IClientScmConnectionRepository>(),
            this.ReviewArchiveIngestionService ?? Substitute.For<IReviewArchiveIngestionService>(),
            this.PostedCommentOriginStore ?? Substitute.For<IPostedCommentOriginStore>(),
            this.CodeInsightFindingIngestionService ?? Substitute.For<ICodeInsightFindingIngestionService>(),
            this.BudgetCapsProvider ?? NoBudgetCaps(),
            this.SpendAccumulator ?? Substitute.For<IReviewSpendAccumulator>(),
            this.BudgetScopeAccessor ?? Substitute.For<IBudgetScopeAccessor>(),
            this.BudgetEventPublisher ?? Substitute.For<IBudgetEventPublisher>(),
            this.PostedFindingIndex ?? Substitute.For<IPostedFindingIndex>(),
            this.LeaseStore ?? UnleasedJobs(),
            this.PublicApplicationOptions ?? Microsoft.Extensions.Options.Options.Create(new PublicApplicationOptions()),
            this.ReasoningCapturePolicies ?? Substitute.For<ITenantReasoningCapturePolicyProvider>(),
            this.AdmissionNotice ?? Substitute.For<IReviewAdmissionNotice>(),
            this.ExecutionScopeAccessor ?? Substitute.For<IExecutionScopeAccessor>(),
            this.ExecutionAdmission ?? NoExecutionAuthority(),
            this.FindingTypeVocabularyProvider ?? Substitute.For<IFindingTypeVocabularyProvider>(),
            this.TimeLimits ?? Substitute.For<IReviewTimeLimitReader>(),
            this.SkippedJobs ?? DeletingSkippedJobs());
    }

    /// <summary>Answers that every source control provider is enabled.</summary>
    public static IProviderActivationService EnabledProviders()
    {
        var service = Substitute.For<IProviderActivationService>();
        service.IsEnabledAsync(Arg.Any<ScmProvider>(), Arg.Any<CancellationToken>()).Returns(true);
        return service;
    }

    /// <summary>Prepares an empty workspace for every review.</summary>
    public static IReviewRepositoryWorkspaceManager PreparedWorkspaces()
    {
        var workspace = Substitute.For<IReviewRepositoryWorkspace>();
        workspace.DisposeAsync().Returns(ValueTask.CompletedTask);
        var manager = Substitute.For<IReviewRepositoryWorkspaceManager>();
        manager.PrepareAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ReviewRepositoryWorkspacePreparationResult(workspace, null));
        return manager;
    }

    /// <summary>Answers that no budget cap is set.</summary>
    public static IBudgetCapsProvider NoBudgetCaps()
    {
        var provider = Substitute.For<IBudgetCapsProvider>();
        provider.GetCapsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(BudgetCaps.None);
        return provider;
    }

    /// <summary>Marks every job as publishing, as an installation without a second replica does.</summary>
    public static IReviewJobLeaseStore UnleasedJobs()
    {
        var store = Substitute.For<IReviewJobLeaseStore>();
        store.TryMarkPublishingAsync(Arg.Any<Guid>(), Arg.Any<ReviewJobLease?>(), Arg.Any<CancellationToken>()).Returns(true);
        return store;
    }

    /// <summary>An installation without an execution authority.</summary>
    public static IExecutionAdmission NoExecutionAuthority()
    {
        var admission = Substitute.For<IExecutionAdmission>();
        admission.IsActive.Returns(false);
        return admission;
    }

    /// <summary>Deletes every skipped job and stores its revision.</summary>
    public static ISkippedReviewJobStore DeletingSkippedJobs()
    {
        var store = Substitute.For<ISkippedReviewJobStore>();
        store.DeleteAndSaveReviewWatermarkAsync(Arg.Any<ReviewJob>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return store;
    }

    /// <summary>Answers that no prompt is overridden.</summary>
    public static IPromptOverrideService NoPromptOverrides()
    {
        return Substitute.For<IPromptOverrideService>();
    }
}
