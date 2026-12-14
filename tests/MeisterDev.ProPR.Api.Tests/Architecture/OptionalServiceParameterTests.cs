// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Reflection;
using Xunit;

namespace MeisterDev.ProPR.Api.Tests.Architecture;

/// <summary>
///     Optional services of product classes. A constructor parameter of an interface type with the default value
///     <see langword="null" /> lets the host start without the service, and the feature behind it then ends without an
///     error. A class may not gain such a parameter; a service it cannot do without is required, and a feature that is
///     switched off gets a registered implementation that does nothing.
/// </summary>
public sealed class OptionalServiceParameterTests
{
    // The optional service parameters of each class today, added up over all constructors of the class, so that a new
    // optional service counts in whichever constructor it is added. A change may lower a count, and the test then asks
    // to lower the entry. A class that has more than its entry, or that has an optional service and no entry, fails the test.
    private static readonly Dictionary<string, int> KnownOptionalServices = new(StringComparer.Ordinal)
    {
        { "MeisterDev.Ai.Providers.AddIns.ProviderAddInLoadContext", 1 },
        { "MeisterDev.Ai.Providers.Resilience.ProviderPacingChatClient", 1 },
        { "MeisterDev.Ai.Providers.Resilience.ProviderPacingChatClientDecorator", 1 },
        { "MeisterDev.Ai.Providers.Resilience.ProviderRetryChatClient", 1 },
        { "MeisterDev.Ai.Providers.Resilience.ProviderRetryChatClientDecorator", 1 },
        { "MeisterDev.Ai.Providers.Resilience.ProviderRetryEmbeddingGenerator", 1 },
        { "MeisterDev.ProPR.Api.Controllers.AdminCrawlConfigsController", 2 },
        { "MeisterDev.ProPR.Api.Controllers.AdminMentionConfigsController", 3 },
        { "MeisterDev.ProPR.Api.Controllers.AdminProvidersController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.AdminRunnersController", 8 },
        { "MeisterDev.ProPR.Api.Controllers.AdminWebhookConfigsController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.AuthController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ClientAiConnectionsController", 4 },
        { "MeisterDev.ProPR.Api.Controllers.ClientBudgetConsumptionController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ClientsController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ExtensionAuthorizationController", 2 },
        { "MeisterDev.ProPR.Api.Controllers.PlatformAdminAuthController", 2 },
        { "MeisterDev.ProPR.Api.Controllers.PlatformAdminElevationsController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ProCursorTokenUsageController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ProCursorTokenUsageRebuildController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.ProvisionedUserAuthController", 2 },
        { "MeisterDev.ProPR.Api.Controllers.TenantAiConnectionsController", 4 },
        { "MeisterDev.ProPR.Api.Controllers.TenantAuditEntriesController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.TenantAuthController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.TenantBudgetOverviewController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.TenantSsoProvidersController", 1 },
        { "MeisterDev.ProPR.Api.Controllers.TenantsController", 1 },
        { "MeisterDev.ProPR.Api.Features.Chat.ChatConversationsController", 1 },
        { "MeisterDev.ProPR.Api.Features.Chat.ChatSettingsController", 1 },
        { "MeisterDev.ProPR.Api.Features.Chat.ClientAiDefinitionsController", 1 },
        { "MeisterDev.ProPR.Api.Features.Chat.TenantAiDefinitionsController", 1 },
        { "MeisterDev.ProPR.Api.Features.Clients.Controllers.ClientProviderConnectionsController", 2 },
        { "MeisterDev.ProPR.Api.Features.Clients.Controllers.ClientProviderDiscoveryController", 2 },
        { "MeisterDev.ProPR.Api.Features.Crawling.Configuration.Controllers.ClientReviewTargetsController", 5 },
        { "MeisterDev.ProPR.Api.Features.Licensing.Controllers.AuthOptionsController", 1 },
        { "MeisterDev.ProPR.Api.Features.PullRequestIndex.PullRequestFilterSetsController", 1 },
        { "MeisterDev.ProPR.Api.Features.PullRequestView.PullRequestViewActionsController", 2 },
        { "MeisterDev.ProPR.Api.Features.PullRequestView.PullRequestViewCommentsController", 1 },
        { "MeisterDev.ProPR.Api.Workers.ReviewJobWorker", 3 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatAvailabilityService", 1 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatBudgetCheck", 2 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatExecutionScopes", 3 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatSettingsService", 1 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatTurnRunner", 1 },
        { "MeisterDev.ProPR.Application.Features.Chat.ChatTurnService", 2 },
        { "MeisterDev.ProPR.Application.Features.Chat.Tools.ChatToolSet", 1 },
        { "MeisterDev.ProPR.Application.Features.Crawling.Configuration.ReviewConfigurationSelectionService", 2 },
        { "MeisterDev.ProPR.Application.Features.Crawling.Execution.Services.DiscussionSynchronizationService", 10 },
        { "MeisterDev.ProPR.Application.Features.Crawling.Execution.Services.PullRequestCloseObserver", 13 },
        { "MeisterDev.ProPR.Application.Features.Crawling.Execution.Services.PullRequestSynchronizationService", 19 },
        { "MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Commands.HandleProviderWebhookDelivery.HandleProviderWebhookDeliveryHandler", 2 },
        { "MeisterDev.ProPR.Application.Features.ExecutionAuthority.ExecutionAdmission", 4 },
        { "MeisterDev.ProPR.Application.Features.ExecutionAuthority.ExecutionUsageSink", 3 },
        { "MeisterDev.ProPR.Application.Features.Licensing.Queries.GetLicensingSummary.GetLicensingSummaryHandler", 2 },
        { "MeisterDev.ProPR.Application.Features.Mentions.Services.MentionConfigurationScopeValidator", 1 },
        { "MeisterDev.ProPR.Application.Features.PullRequestIndex.PullRequestHubService", 1 },
        { "MeisterDev.ProPR.Application.Features.PullRequestView.PullRequestViewContentService", 3 },
        { "MeisterDev.ProPR.Application.Features.PullRequestView.PullRequestViewService", 2 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Queries.GetFileDiff.GetFileDiffHandler", 2 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models.ReviewContextToolsRequest", 1 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models.ReviewVerificationContext", 1 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services.RunnerAiRelay", 3 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services.RunnerJobManifestResolver", 13 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services.RunnerLeaseOfferService", 8 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services.RunnerMemoryProxy", 3 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services.RunnerRegistrationService", 2 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.RestartReviewJob.RestartReviewJobHandler", 1 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.StopReviewsByCoordinates.StopReviewsByCoordinatesHandler", 2 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewByCoordinates.SubmitReviewByCoordinatesHandler", 5 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob.SubmitReviewJobHandler", 4 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Intake.Queries.ResolvePullRequest.PullRequestCoverageResolver", 3 },
        { "MeisterDev.ProPR.Application.Features.Reviewing.Threads.Services.ThreadPassService", 9 },
        { "MeisterDev.ProPR.Application.Features.UsageStatistics.Services.UsageStatisticsEditionResolver", 1 },
        { "MeisterDev.ProPR.Application.Features.UsageStatistics.Services.UsageStatisticsLicensedConsumptionResolver", 6 },
        { "MeisterDev.ProPR.Application.Services.MentionReplyService", 11 },
        { "MeisterDev.ProPR.Application.Services.MentionScanService", 1 },
        { "MeisterDev.ProPR.Application.Services.PrCrawlService", 7 },
        { "MeisterDev.ProPR.Application.Services.ReviewWorkflowRunner", 3 },
        { "MeisterDev.ProPR.Application.Services.ThreadMemoryService", 5 },
        { "MeisterDev.ProPR.CodeInsights.Classification.CodeInsightClassificationSweeper", 1 },
        { "MeisterDev.ProPR.CodeInsights.CodeInsightDiscussionBatchFactory", 2 },
        { "MeisterDev.ProPR.CodeInsights.CodeInsightsCollectionGate", 1 },
        { "MeisterDev.ProPR.CodeInsights.Controllers.CodeQualityController", 3 },
        { "MeisterDev.ProPR.CodeInsights.Controllers.JobCodeInsightsController", 2 },
        { "MeisterDev.ProPR.CodeInsights.Controllers.ReviewerPerformanceController", 6 },
        { "MeisterDev.ProPR.CodeInsights.Dispositions.CodeInsightDispositionService", 2 },
        { "MeisterDev.ProPR.CodeInsights.Events.CodeInsightEventStore", 1 },
        { "MeisterDev.ProPR.CodeInsights.History.CodeInsightHistoryImporter", 5 },
        { "MeisterDev.ProPR.CodeInsights.History.CodeInsightHistoryReader", 1 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.CodeInsightBrowseReader", 1 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.CodeInsightMetricReader", 1 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.CodeInsightMetricSealer", 1 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.CodeInsightProviderEvidenceBackfill", 2 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.CodeInsightSealSweeper", 3 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.ModelEvidenceMaintenance", 4 },
        { "MeisterDev.ProPR.CodeInsights.Metrics.ReviewerPerformanceRangeReader", 3 },
        { "MeisterDev.ProPR.CodeInsights.Misses.CodeInsightMissHarvester", 2 },
        { "MeisterDev.ProPR.CodeInsights.Misses.CodeInsightModelConcernObserver", 4 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightFindingIngestionService", 1 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightFindingStore", 1 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightHarvestCoverageRecorder", 2 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightHistoricalRefreshStore", 2 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightMissStore", 1 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightPerformanceEvidenceStore", 1 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.CodeInsightReviewExposureCollector", 2 },
        { "MeisterDev.ProPR.CodeInsights.Persistence.ReviewerPerformanceReportStore", 2 },
        { "MeisterDev.ProPR.CodeInsights.Rollups.CodeInsightRollupProjector", 1 },
        { "MeisterDev.ProPR.CodeInsights.Rollups.CodeInsightRollupReader", 1 },
        { "MeisterDev.ProPR.CodeInsights.Rollups.ReviewerPerformanceCountProjector", 2 },
        { "MeisterDev.ProPR.CodeInsights.Support.CodeInsightScopeResolver", 1 },
        { "MeisterDev.ProPR.CodeInsights.Survival.CodeInsightSurvivalReader", 1 },
        { "MeisterDev.ProPR.Infrastructure.AI.AgentMentionAnswerService", 1 },
        { "MeisterDev.ProPR.Infrastructure.AI.AiRuntimeFactory", 6 },
        { "MeisterDev.ProPR.Infrastructure.AI.AiRuntimeResolver", 6 },
        { "MeisterDev.ProPR.Infrastructure.AI.ProCursor.ProCursorEmbeddingService", 1 },
        { "MeisterDev.ProPR.Infrastructure.AI.ProviderTelemetryChatClient", 1 },
        { "MeisterDev.ProPR.Infrastructure.AI.ProviderTelemetryChatClientDecorator", 1 },
        { "MeisterDev.ProPR.Infrastructure.AI.ThreadMemoryEmbedder", 3 },
        { "MeisterDev.ProPR.Infrastructure.Features.Chat.Persistence.ChatTurnLeaseStore", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Clients.Support.ProviderActivationService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Crawling.Persistence.DiscussionSynchronizationStore", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Crawling.Webhooks.Persistence.EfWebhookConfigurationRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence.TenantAdminService", 5 },
        { "MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence.TenantMemberClientAccessService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence.TenantMembershipService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess.Persistence.TenantSsoProviderService", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Licensing.Persistence.LicensedResourceCountRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Licensing.Persistence.LicensingIdentityRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Licensing.Persistence.PostgresStockQuotaGate", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing.AdoAssignedPrFetcher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing.AdoCommentPoster", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing.AdoReviewContextToolsFactory", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing.AdoReviewDiscoveryProvider", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Runtime.AdoLatestRevisionReader", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.CodeInsightProviderFeedbackReader", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ProviderPullRequestFetcher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ProviderRepositoryExclusionFetcher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ProviderRepositoryInstructionFetcher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ProviderReviewerThreadStatusFetcher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Common.ScmProviderRegistry", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing.ForgejoReviewContextToolsFactory", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Reviewing.ForgejoReviewThreadReplyPublisher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubCodeReviewPublicationService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubCodeReviewQueryService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubLifecyclePublicationService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubReviewContextToolsFactory", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubReviewThreadReplyPublisher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing.GitHubReviewThreadStatusWriter", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security.GitHubAuthenticationService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security.GitHubConnectionVerifier", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing.GitLabReviewContextToolsFactory", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing.GitLabReviewThreadReplyPublisher", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Reviewing.GitLabReviewThreadStatusWriter", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.PullRequestView.PullRequestViewCopyStore", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.ReviewArchive.Persistence.PostedCommentOriginStore", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.ReviewArchive.Persistence.ReviewArchiveStore", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence.EfReviewDiagnosticsReader", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication.AiFindingMergeJudge", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Deduplication.AiFindingRootCauseGrouper", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.LocalGitReviewContextTools", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence.ReviewJobLeaseStore", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence.RunnerIngestWriter", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence.RunnerJobReasoningCapturePolicy", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Services.RelayChatClient", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Services.RunnerJobDispatchPreparer", 6 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.FileByFileConfidenceFloorStage", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.FileByFileContextPrefetchStage", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.FileByFileInfoCommentStripStage", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.FileByFileRiskMarkerStage", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.FileReviewDispatchPlanner", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.ReviewSynthesisExecutor", 4 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile.ReviewTriageClassifier", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification.EvidenceBackedReviewVerifier", 3 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification.LocalReviewVerificationExecutor", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Verification.PrLevelReviewVerificationExecutor", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.FixtureReviewContextTools", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.FixtureReviewContextToolsFactory", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.InMemoryProtocolRecorder", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.InMemoryReviewJobLeaseStore", 2 },
        { "MeisterDev.ProPR.Infrastructure.Features.Reviewing.ThreadMemory.ThreadMemoryKeywordSweeper", 1 },
        { "MeisterDev.ProPR.Infrastructure.Features.TenantData.TenantDataLifecycle", 4 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.AiConnectionRepository", 2 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.ClientAdminService", 3 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.ClientConfigurationCopyService", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.ClientScmConnectionRepository", 2 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.CrawlConfigurationRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.DbClientRegistry", 2 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.EfMentionReplyJobRepository", 2 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.EfProtocolRecorder", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.JobRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.LogicalModelCatalogRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.LogicalModelMigrationBackfill", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.PostedFindingRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.TenantAuditAiProviderConfigWriter", 2 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.ThreadMemoryRepository", 1 },
        { "MeisterDev.ProPR.Infrastructure.Repositories.UserPatRepository", 1 },
    };

    [Fact]
    public void NoClassGainsAnOptionalService()
    {
        var actual = OptionalServicesByClass();

        var grown = actual
            .Where(entry => entry.Value > KnownOptionalServices.GetValueOrDefault(entry.Key))
            .Select(entry => $"{entry.Key}: {entry.Value} optional services, {KnownOptionalServices.GetValueOrDefault(entry.Key)} allowed")
            .ToList();
        var shrunk = KnownOptionalServices
            .Where(entry => entry.Value > actual.GetValueOrDefault(entry.Key))
            .Select(entry => $"{{ \"{entry.Key}\", {actual.GetValueOrDefault(entry.Key)} }} (was {entry.Value}; remove the entry at 0)")
            .ToList();

        Assert.True(
            grown.Count == 0,
            "Make these services required or register an implementation that does nothing:\n" + string.Join("\n", grown));
        Assert.True(shrunk.Count == 0, "Lower these entries:\n" + string.Join("\n", shrunk));
    }

    private static Dictionary<string, int> OptionalServicesByClass()
    {
        return ProductAssemblies()
            .SelectMany(LoadableTypes)
            .Where(type => type is { IsClass: true, IsAbstract: false } && !type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)))
            .Select(type => (Name: type.FullName!, Count: type
                .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Sum(constructor => constructor.GetParameters().Count(IsOptionalService))))
            .Where(entry => entry.Count > 0)
            .ToDictionary(entry => entry.Name, entry => entry.Count, StringComparer.Ordinal);
    }

    private static bool IsOptionalService(ParameterInfo parameter)
    {
        // Collections such as IReadOnlyList<T> are data, not services.
        return parameter.ParameterType.IsInterface &&
               !typeof(System.Collections.IEnumerable).IsAssignableFrom(parameter.ParameterType) &&
               parameter.HasDefaultValue &&
               parameter.DefaultValue is null;
    }

    private static IEnumerable<Assembly> ProductAssemblies()
    {
        return Directory
            .EnumerateFiles(AppContext.BaseDirectory, "MeisterDev.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !name!.Contains(".Tests", StringComparison.Ordinal) &&
                           !name.Contains("TestSupport", StringComparison.Ordinal) &&
                           !name.Contains("ExampleAddIn", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name => Assembly.Load(name!));
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>();
        }
    }
}
