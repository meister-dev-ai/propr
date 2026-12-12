// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Hosting;
using MeisterDev.ProPR.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace MeisterDev.ProPR.Api.Extensions;

/// <summary>
///     One-time startup maintenance, run once a database is configured: apply pending migrations, seed the system
///     tenant and bootstrap admin, backfill secrets and logical-model mappings, and recover jobs a previous crash left
///     mid-flight. Kept out of <c>Program.cs</c> so the startup pipeline reads as a sequence of named steps.
/// </summary>
public static class StartupMaintenanceExtensions
{
    /// <summary>
    ///     Runs startup database maintenance when <paramref name="hasDatabaseConnectionString" /> is set; otherwise a
    ///     no-op (DB-less test hosts).
    /// </summary>
    public static async Task ApplyStartupMaintenanceAsync(this WebApplication app, bool hasDatabaseConnectionString)
    {
        if (!hasDatabaseConnectionString)
        {
            return;
        }

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();

        // Apply any pending migrations automatically on startup.
        await StartupDatabaseMigrations.ApplyAsync(
            db,
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StartupDatabaseMigrations)));

        var systemTenantBootstrapService = scope.ServiceProvider.GetService<SystemTenantBootstrapService>();
        if (systemTenantBootstrapService is not null)
        {
            await systemTenantBootstrapService.SeedAsync();
        }

        var secretBackfillService = scope.ServiceProvider.GetRequiredService<SecretBackfillService>();
        await secretBackfillService.BackfillAsync();

        // Seed the bundled model catalog. Idempotent by design: entries are upserted per provider and model, and
        // only global rows are touched, so a tenant's negotiated pricing survives every restart.
        var catalogImport = scope.ServiceProvider.GetService<IModelCatalogImportService>();
        if (catalogImport is not null)
        {
            await catalogImport.SeedFromBundledSnapshotAsync();
        }

        // Fills the reasoning levels of configured models from the catalog just imported and from the add-ins, and
        // refreshes the levels that came from them. Best effort: a failure never blocks startup, and the next boot or
        // a save of the connection fills the levels.
        var reasoningLevelBackfill = scope.ServiceProvider.GetService<IConfiguredModelReasoningLevelBackfill>();
        if (reasoningLevelBackfill is not null)
        {
            try
            {
                var filled = await reasoningLevelBackfill.BackfillAllAsync(CancellationToken.None);
                if (filled > 0)
                {
                    Log.Information("Reasoning levels: filled or refreshed the levels of {Count} configured model(s).", filled);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Filling the reasoning levels of configured models failed at startup; the next boot tries again.");
            }
        }

        // Idempotent migration: move legacy configured-model review passes and unmapped AI purposes onto named logical
        // models. Best effort — a failure never blocks startup, and anything not yet migrated keeps resolving via its
        // legacy configured-model id / purpose binding until a later boot succeeds.
        var logicalModelBackfill = scope.ServiceProvider.GetService<ILogicalModelMigrationBackfill>();
        if (logicalModelBackfill is not null)
        {
            try
            {
                var migrated = await logicalModelBackfill.BackfillAllAsync(CancellationToken.None);
                if (migrated > 0)
                {
                    Log.Information(
                        "Logical-model migration: backfilled {Count} legacy review pass(es)/purpose mapping(s) onto logical models.",
                        migrated);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Logical-model migration backfill failed at startup; will retry on next boot.");
            }
        }

        // Startup recovery: transition stale Processing jobs (e.g., from a crash) back to Pending.
        // Only lease-less rows are this boot's concern. A leased job is running on another replica, and if
        // its lease has expired the reclaim sweep takes it back with the reclaim budget counted. A publishing
        // job must never be requeued at all, because that is how the same review gets posted twice on a
        // rolling deploy.
        var jobRepo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var staleJobs = await jobRepo.GetProcessingJobsAsync();
        foreach (var job in staleJobs)
        {
            if (job.LeaseOwner is not null || job.PublishingStartedAt is not null)
            {
                continue;
            }

            await jobRepo.TryTransitionAsync(job.Id, JobStatus.Processing, JobStatus.Pending);
            Log.Warning(
                "Startup recovery: job {JobId} for PR#{PrId} was stale (Processing); reset to Pending",
                job.Id,
                job.PullRequestId);
        }

        // Seed the bootstrap admin user if none exists.
        var bootstrapService = scope.ServiceProvider.GetService<AdminBootstrapService>();
        if (bootstrapService is not null)
        {
            await bootstrapService.SeedAsync();
        }

        // Loads the add-ins an administrator has already activated. It runs here and not with the discovery
        // pass, because the pass reads no database on purpose: a composition error has to be reported before a
        // live installation's schema is touched, and reading a table that a pending migration creates would
        // report nothing at all. Every external add-in is described by then and this is what loads the approved
        // ones.
        var addInActivations = scope.ServiceProvider.GetService<ProviderAddInActivationService>();
        if (addInActivations is not null)
        {
            try
            {
                var loaded = await addInActivations.LoadActivatedAsync();
                if (loaded > 0)
                {
                    Log.Information("Loaded {Count} activated provider add-in(s)", loaded);
                }
            }
            catch (Exception failure)
            {
                // Nothing external loads and the host starts. The built-in directory serves as it always did,
                // and the add-ins page reports each activation as approved and not running.
                Log.Error(
                    failure,
                    "The activated provider add-ins could not be read, so none of them is loaded on this start");
            }
        }
    }
}
