// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Diagnostics.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.ThreadMemory.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.ThreadMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline.DependencyInjection;

/// <summary>
///     Registers offline Reviewing services backed by in-memory persistence.
/// </summary>
public static class OfflineReviewingServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the in-memory Reviewing seam used by the offline review-evaluation harness.
    /// </summary>
    public static IServiceCollection AddOfflineReviewing(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.TryAddScoped<IReviewEvaluationFixtureAccessor, ReviewEvaluationFixtureAccessor>();

        // Per-purpose model resolution for the offline harness. The accessor carries the active run's tiered
        // model map; the resolver maps each AiPurpose to a configured model (or throws like the persisted
        // resolver when no tiered selection is active, preserving single-model behavior). This override must
        // win over the persisted AiRuntimeResolver registered in AddInfrastructureSupport.
        services.TryAddScoped<IOfflineTierModelAccessor, OfflineTierModelAccessor>();
        services.RemoveAll<IAiRuntimeResolver>();
        services.AddScoped<IAiRuntimeResolver, OfflineConfigAiRuntimeResolver>();

        services.TryAddSingleton<InMemoryReviewJobRepository>();
        services.TryAddSingleton<IJobRepository>(sp => sp.GetRequiredService<InMemoryReviewJobRepository>());
        // Claiming without a database. Registered ahead of the Postgres-backed store, which is also TryAdd. The
        // store is given no tenant lookups: the harness has no tenants, and a host without a database cannot read
        // them, so it claims without a tenant's cap on concurrent reviews.
        services.TryAddScoped<IReviewJobLeaseStore>(sp => new InMemoryReviewJobLeaseStore(
            sp.GetRequiredService<InMemoryReviewJobRepository>(),
            sp.GetRequiredService<IOptions<ReviewLeaseOptions>>()));
        // Same reason and same ordering: the harness has no database, and the worker asks for a fleet
        // monitor on every cycle. Registered ahead of the Postgres-backed one, which is also TryAdd.
        services.TryAddScoped<IRunnerFleetMonitor, OfflineRunnerFleetMonitor>();
        services.TryAddSingleton<IProtocolRecorder, InMemoryProtocolRecorder>();
        services.TryAddSingleton<IThreadPassJobRepository, NoOpThreadPassJobRepository>();
        services.TryAddSingleton<IReviewDiagnosticsReader, InMemoryReviewDiagnosticsReader>();
        services.TryAddSingleton<IAiConnectionRepository, NoOpAiConnectionRepository>();
        services.TryAddSingleton<IProCursorGateway, NoOpProCursorGateway>();
        services.TryAddSingleton<IThreadMemoryEmbedder, NoOpThreadMemoryEmbedder>();
        services.TryAddScoped<IThreadMemoryRepository, FixtureThreadMemoryRepository>();
        services.TryAddSingleton<IMemoryActivityLog, NoOpMemoryActivityLog>();
        services.TryAddSingleton<IMemoryReconsiderationPromptBuilder, MemoryReconsiderationPromptBuilder>();
        services.TryAddScoped<IThreadMemoryService, ThreadMemoryService>();
        services.TryAddSingleton<IReviewJobIntakeStore, OfflineReviewJobIntakeStore>();
        services.TryAddScoped<IReviewEvaluationFixtureValidator, ReviewEvaluationFixtureValidator>();
        services.TryAddScoped<IReviewPromptExperimentValidator, ReviewPromptExperimentValidator>();
        services.TryAddScoped<IProtectedValueResolver, ConfigurationProtectedValueResolver>();
        services.TryAddScoped<IEvaluationArtifactWriter, JsonEvaluationArtifactWriter>();

        return services;
    }
}
