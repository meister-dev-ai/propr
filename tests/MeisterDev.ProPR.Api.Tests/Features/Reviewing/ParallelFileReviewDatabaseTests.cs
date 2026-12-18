// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Collections.Concurrent;
using MeisterDev.ProPR.Api.Tests.Fixtures;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Strategies.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MeisterDev.ProPR.Api.Tests.Features.Reviewing;

/// <summary>
///     Runs the file reviews of one review job in parallel with the services that the application registers, against
///     PostgreSQL. The file reviews of a job share one dependency-injection scope, so a service that reads or writes
///     through the scoped database context while another file review uses it fails with a second operation on the same
///     context. The test answers the model calls itself and grants the license capability for parallel file reviews; every
///     other service is the one that the host registers.
/// </summary>
[Collection("PostgresApiIntegration")]
public sealed class ParallelFileReviewDatabaseTests(PostgresContainerFixture fixture)
{
    private const int FileCount = 12;

    [SkippableFact]
    public async Task TheFileReviewsOfAJob_RunInParallelWithoutSharingTheDatabaseContext()
    {
        fixture.SkipIfUnavailable();
        var logs = new CapturedLogs();
        var running = 0;
        var mostAtOnce = 0;
        // Each model call waits until a second one runs, so the file reviews overlap on any machine. With a dispatcher
        // that runs one file review at a time, the first call waits for the timeout and releases the others, and the
        // assertion on the count of calls at once then fails.
        var twoRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Substitute.For<IChatClient>();
        chat.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (!call.Arg<IEnumerable<ChatMessage>>().Any(message => message.Text.Contains("\"loop_complete\"", StringComparison.Ordinal)))
                {
                    return Answer("No findings remained.");
                }

                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref mostAtOnce, now);
                if (now >= 2)
                {
                    twoRunning.TrySetResult();
                }

                try
                {
                    await twoRunning.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (TimeoutException)
                {
                    twoRunning.TrySetResult();
                }

                Interlocked.Decrement(ref running);
                return Answer(
                    """{"summary":"The file converts durations.","comments":[],"confidence_evaluations":[],"investigation_complete":true,"loop_complete":true}""");
            });
        var licensing = Substitute.For<ILicensingCapabilityService>();
        licensing.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
                builder.UseSetting("DB_CONNECTION_STRING", fixture.ConnectionString);
                builder.UseSetting("AI_MAX_FILE_REVIEW_CONCURRENCY", "6");
                builder.UseSetting("MEISTER_JWT_SECRET", "test-jwt-secret-at-least-32-chars-ok!!");
                builder.UseSetting("MEISTER_BOOTSTRAP_ADMIN_USER", "testadmin");
                builder.UseSetting("MEISTER_BOOTSTRAP_ADMIN_PASSWORD", "TestAdminPass1!");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ILicensingCapabilityService>();
                    services.AddSingleton(licensing);
                    services.AddSingleton<ILoggerProvider>(logs);
                });
            });
        _ = factory.CreateClient();

        var (job, pr) = await SeedJobAsync(factory.Services);
        using (var scope = factory.Services.CreateScope())
        {
            var orchestrator = scope.ServiceProvider.GetRequiredService<IFileByFileReviewOrchestrator>();
            await orchestrator.ReviewAsync(job, pr, new ReviewSystemContext(null, [], null), CancellationToken.None, chat);
        }

        Assert.True(mostAtOnce > 1, $"The file reviews ran one at a time ({mostAtOnce}).");
        Assert.Empty(logs.ConcurrentContextUse);
        using (var scope = factory.Services.CreateScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<IJobRepository>().GetByIdWithFileResultsAsync(job.Id, CancellationToken.None);
            Assert.Equal(FileCount, stored!.FileReviewResults.Count(result => result.IsComplete));
        }
    }

    private static async Task<(ReviewJob Job, PullRequest Pr)> SeedJobAsync(IServiceProvider services)
    {
        var tenantId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
        db.Tenants.Add(
            new TenantRecord
            {
                Id = tenantId,
                Slug = "parallel-files-" + tenantId.ToString("N"),
                DisplayName = "Parallel file reviews",
                IsActive = true,
                LocalLoginEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
        db.Clients.Add(new ClientRecord { Id = clientId, TenantId = tenantId, DisplayName = "Parallel file reviews", IsActive = true, CreatedAt = now });
        await db.SaveChangesAsync();

        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 1, 1);
        await jobs.AddAsync(job);
        await jobs.TryTransitionAsync(job.Id, JobStatus.Pending, JobStatus.Processing);

        var files = Enumerable.Range(1, FileCount)
            .Select(index => new ChangedFile(
                $"src/durations-{index}.ts", ChangeType.Edit, "export const value = 1", "@@ -1 +1 @@\n-export const value = 0\n+export const value = 1"))
            .ToList()
            .AsReadOnly();
        var pr = new PullRequest("https://dev.azure.com/org", "proj", "repo", "repo", 1, 1, "Parse durations", null, "feature/durations", "main", files);
        return (job, pr);
    }

    private static ChatResponse Answer(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    // Records every logged exception that Entity Framework raises for a second operation on a context that is still
    // busy. Some steps of a file review catch and log their exceptions, so such a failure does not fail the review.
    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> ConcurrentContextUse { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturedLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                for (var current = exception; current is not null; current = current.InnerException)
                {
                    if (current.Message.Contains("second operation", StringComparison.OrdinalIgnoreCase))
                    {
                        owner.ConcurrentContextUse.Enqueue($"{category}: {formatter(state, exception)}");
                        return;
                    }
                }
            }
        }
    }
}
