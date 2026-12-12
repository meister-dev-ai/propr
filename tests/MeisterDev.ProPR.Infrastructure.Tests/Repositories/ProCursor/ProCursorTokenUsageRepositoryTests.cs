// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Repositories.ProCursor;

public sealed class ProCursorTokenUsageRepositoryTests
{
    private static DbContextOptions<ProCursorOperationalDbContext> CreateOptions()
    {
        return new DbContextOptionsBuilder<ProCursorOperationalDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
    }

    [Fact]
    public async Task RecordAsync_DuplicateRequestId_IgnoresSecondEvent()
    {
        var options = CreateOptions();
        await using var db = new ProCursorOperationalDbContext(options);
        var factory = new TestDbContextFactory(options);
        var recorder = new EfProCursorTokenUsageRecorder(factory, NullLogger<EfProCursorTokenUsageRecorder>.Instance);
        var request = new ProCursorTokenUsageCaptureRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Platform Wiki",
            "pcidx:test:embedding:0",
            DateTimeOffset.UtcNow,
            ProCursorTokenUsageCallType.Embedding,
            "text-embedding-3-small",
            "text-embedding-3-small",
            "cl100k_base",
            120,
            0,
            120,
            true,
            0.00012m,
            true);

        await recorder.RecordAsync(request);
        await recorder.RecordAsync(request);

        Assert.Equal(1, await db.ProCursorTokenUsageEvents.CountAsync());
    }

    private sealed class TestDbContextFactory(DbContextOptions<ProCursorOperationalDbContext> options)
        : IDbContextFactory<ProCursorOperationalDbContext>
    {
        public ProCursorOperationalDbContext CreateDbContext()
        {
            return new ProCursorOperationalDbContext(options);
        }

        public Task<ProCursorOperationalDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ProCursorOperationalDbContext(options));
        }
    }
}
