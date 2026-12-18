// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Budgeting;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.ThreadMemory.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Threads.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Threads.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.ThreadMemory;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.CodeAnalysis.Roslyn.DependencyInjection;
using MeisterDev.ProPR.CodeAnalysis.TreeSitter.DependencyInjection;
using MeisterDev.ProPR.CodeInsights.Contracts;
using MeisterDev.ProPR.Infrastructure.AI;
using MeisterDev.ProPR.Infrastructure.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Budgeting;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.FileByFile;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Strategies.PrWideAgentic;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Intake.DependencyInjection;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Intake.Persistence;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.PostedFindings;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.ThreadMemory.DependencyInjection;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Usage;
using MeisterDev.ProPR.Application.Features.Reviewing.Usage;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Threads.Persistence;
using MeisterDev.ProPR.Infrastructure.Repositories;
using MeisterDev.ProPR.ProRV.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MeisterDev.ProPR.Infrastructure.Features.ExecutionAuthority;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing;

/// <summary>
///     Extension methods for registering the Reviewing module.
/// </summary>
public static class ReviewingModuleServiceCollectionExtensions
{
    /// <summary>
    ///     Registers Reviewing persistence, orchestration, and diagnostics services.
    /// </summary>
    /// <remarks>
    ///     With a database connection, the services of this module require the provider rules and the provider registry. The host
    ///     calls <c>AddProvidersModule</c> to register them.
    /// </remarks>
    public static IServiceCollection AddReviewingModule(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment? environment = null,
        string? selectedCommentRelevanceFilterId = null)
    {
        var hasDatabase = configuration.HasDatabaseConnectionString();

        // Bound before the database gate so the back-fill worker resolves its budget even on a host where the
        // rest of this module stays inert.
        services.AddOptions<ThreadMemoryKeywordOptions>().Configure(memoryOptions =>
        {
            // The back-fill budget used to be CODE_INSIGHTS_MEMORY_KEYWORD_BACKFILL_MAX, from when keyword
            // extraction lived in that feature. The old name is still read, because an installation that had
            // set it would otherwise stop back-filling on upgrade with nothing said: an unset key and a
            // deliberate zero are indistinguishable.
            memoryOptions.BackfillMax = configuration.GetValue(
                "AI_MEMORY_KEYWORD_BACKFILL_MAX",
                configuration.GetValue(
                    "CODE_INSIGHTS_MEMORY_KEYWORD_BACKFILL_MAX",
                    memoryOptions.BackfillMax));
            memoryOptions.SweepIntervalSeconds = configuration.GetValue(
                "AI_MEMORY_KEYWORD_SWEEP_INTERVAL_SECONDS",
                memoryOptions.SweepIntervalSeconds);
        });

        services.AddReviewingIntake();

        // The budget scope accessor is a pure ambient holder (no database), so it is always available; the
        // enforcing model-client decorators read it on each call and are inert when no scope is active.
        services.TryAddSingleton<IBudgetScopeAccessor, BudgetScopeAccessor>();

        // Ambient wall-clock used by the budget consumption report to resolve the current monthly period.
        services.TryAddSingleton(TimeProvider.System);

        // Inert until a host registers an execution authority: admission then asks it, and every AI call reports
        // its usage to it.
        services.AddExecutionAuthoritySupport(hasDatabase);

        if (hasDatabase)
        {
            services.AddScoped<IJobRepository, JobRepository>();
            services.AddScoped<ICompletedReviewUsageExport, CompletedReviewUsageExport>();
            services.AddScoped<ICustomerDashboardReader, EfCustomerDashboardReader>();
            services.AddScoped<ICustomerReviewHistoryReader, EfCustomerReviewHistoryReader>();
            services.AddScoped<IThreadPassJobRepository, EfThreadPassJobRepository>();
            services.AddScoped<IReviewSpendAccumulator, ReviewSpendAccumulator>();

            // The maximum review duration of a tenant is measured against the database clock, which stamped the
            // start of processing, so the reader exists only where there is a database.
            services.AddScoped<IReviewTimeLimitReader, ReviewTimeLimitReader>();

            // A skipped job is deleted and its watermark saved in one transaction on the scoped context, which only a
            // database provides.
            services.AddScoped<ISkippedReviewJobStore, EfSkippedReviewJobStore>();

            // Search keywords on resolution memories, extracted from text the memory already carries. The
            // extractor runs as a memory is stored; the sweeper exists only for memories written before it did,
            // and its budget is zero unless an installation asks for a back-fill.
            services.AddScoped<IMemoryKeywordExtractor, AiMemoryKeywordExtractor>();
            services.AddScoped<IThreadMemoryKeywordSweeper, ThreadMemoryKeywordSweeper>();
            services.AddScoped<IBudgetCapsProvider, BudgetCapsProvider>();
            services.AddScoped<IClientBudgetConsumptionService, ClientBudgetConsumptionService>();
            services.AddScoped<ITenantBudgetOverviewService, TenantBudgetOverviewService>();
            services.AddScoped<ITenantBudgetSpendService, TenantBudgetSpendService>();
            services.AddScoped<IBudgetSpendResetRepository, BudgetSpendResetRepository>();
            services.AddScoped<IClientBudgetResetService, ClientBudgetResetService>();
            services.AddScoped<IBudgetEventRepository, BudgetEventRepository>();
            services.AddScoped<IBudgetEventPublisher, BudgetEventPublisher>();
            services.AddSingleton<IModelPricingResolver, EfModelPricingResolver>();
            services.AddSingleton<IProtocolRecorder, EfProtocolRecorder>();
            services.AddScoped<IThreadMemoryRepository, ThreadMemoryRepository>();
            services.AddScoped<IPostedFindingRepository, PostedFindingRepository>();
            services.AddScoped<IMemoryActivityLog, MemoryActivityLogRepository>();
        }
        else
        {
            services.AddOfflineReviewing(configuration);
        }

        services.AddReviewingExecution();

        // The conversation runs on its own cadence, beside the file review rather than inside it.
        services.AddScoped<IThreadPassService, ThreadPassService>();

        // Unified code-analysis abstraction: register both backends as concrete
        // singletons, then expose the composite router as the single IStructuralCodeAnalyzer every
        // consumer (prefetch, tools, related_symbol) depends on. C# routes to Roslyn-syntax; the
        // seven Tree-sitter languages route to the Tree-sitter backend.
        services.AddCodeAnalysisTreeSitter();
        services.AddCodeAnalysisRoslyn();
        services.TryAddSingleton<IStructuralCodeAnalyzer>(sp => new CompositeStructuralCodeAnalyzer(
            new[]
            {
                sp.GetRequiredKeyedService<IStructuralCodeAnalyzer>(CodeAnalysisServiceCollectionExtensions.BackendKey),
                sp.GetRequiredKeyedService<IStructuralCodeAnalyzer>(CodeAnalysisRoslynServiceCollectionExtensions.BackendKey),
            }));
        services.AddReviewingDiagnostics();
        services.AddReviewingThreadMemory();
        services.TryAddSingleton(sp =>
        {
            var contentRootPath = environment?.ContentRootPath ?? AppContext.BaseDirectory;
            return new PromptTemplateFileProvider(contentRootPath);
        });
        services.TryAddSingleton(sp => new PromptTemplatePartialRegistry(sp.GetRequiredService<PromptTemplateFileProvider>()));
        services.TryAddSingleton(_ => new HandlebarsPromptRenderer());

        // The provider registry, the logical models and the exposure collector read the database, so a host without one
        // runs the review without them.
        services.AddScoped<IFileByFileReviewOrchestrator>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AiReviewOptions>>();
            var licensing = sp.GetService<ILicensingCapabilityService>();
            return ReviewEngine.Compose(
                new ReviewEngineServices
                {
                    Options = options,
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    ProtocolRecorder = sp.GetRequiredService<IProtocolRecorder>(),
                    FileResults = sp.GetRequiredService<IReviewFileResultStore>(),
                    ModelRuntimes = sp.GetRequiredService<IAiRuntimeResolver>(),
                    KnowledgePrefilter = sp.GetRequiredService<IProRVPrefilter>(),
                    StructuralAnalyzer = sp.GetRequiredService<IStructuralCodeAnalyzer>(),
                    LogicalModels = sp.GetService<ILogicalModelResolver>(),
                    FindingReconsideration = new ThreadMemoryReconsideration(sp.GetRequiredService<IThreadMemoryService>()),
                    Observer = new ServerReviewObserver(
                        sp.GetService<ICodeInsightReviewExposureCollector>(),
                        hasDatabase ? sp.GetRequiredService<IScmProviderRegistry>() : sp.GetService<IScmProviderRegistry>(),
                        sp.GetService<IModelUsageRecorder>()),
                    SpendingLimit = new BudgetScopeSpendingLimit(sp.GetRequiredService<IBudgetScopeAccessor>()),
                    FileReviewConcurrency = licensing is null
                        ? null
                        : ReviewHostServices.LicensedFileConcurrency(licensing, options.Value.MaxFileReviewConcurrency),
                    CommentRelevanceFilterId = selectedCommentRelevanceFilterId,
                    PullRequestWidePasses = true,
                });
        });
        if (!hasDatabase)
        {
            services.AddScoped<IReviewWorkflowRunner, ReviewWorkflowRunner>();
        }

        services.AddSingleton<IAiCommentResolutionCore, AgentAiCommentResolutionCore>();

        services.TryAddSingleton<IMemoryReconsiderationPromptBuilder, MemoryReconsiderationPromptBuilder>();

        if (hasDatabase)
        {
            services.AddScoped<IThreadMemoryEmbedder, ThreadMemoryEmbedder>();
            services.AddScoped<IThreadMemoryService, ThreadMemoryService>();
            services.AddScoped<IPostedFindingIndex, PostedFindingIndex>();
        }

        // Scoped, so the two execution paths share one notice within a scope and each gets its own across
        // scopes. Nothing is carried between calls, so that is all the notice needs.
        services.AddScoped<IReviewAdmissionNotice, ReviewAdmissionNotice>();
        services.AddTransient<ReviewPostingProtocol>();
        services.AddTransient<PostedReviewCommentRecorder>();
        services.AddTransient<PostedThreadAutoResolver>();
        services.AddTransient<ReviewResultPublication>();
        services.AddTransient<ReviewExecutionScopes>();
        services.AddTransient<ReviewContextBuilder>();
        services.AddTransient<ReviewPullRequestSource>();
        services.AddTransient<ReviewerAssignment>();
        services.AddTransient<ReviewAdmissionRefusal>();
        services.AddTransient<ReviewFileDispatch>();
        services.AddTransient<ReviewedRevisionRecorder>();
        services.AddTransient<ReviewOrchestrationService>();

        if (!string.IsNullOrWhiteSpace(configuration["AI_EVALUATOR_ENDPOINT"]) &&
            !string.IsNullOrWhiteSpace(configuration["AI_EVALUATOR_DEPLOYMENT"]))
        {
            services.AddSingleton<IRepositoryInstructionEvaluator, AiRepositoryInstructionEvaluator>();
        }
        else
        {
            services.AddSingleton<IRepositoryInstructionEvaluator, PassThroughRepositoryInstructionEvaluator>();
        }

        return services;
    }
}
