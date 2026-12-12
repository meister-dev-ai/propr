// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Persistence;

/// <summary>
///     Deletes a skipped review job and saves the review watermark of its pull request in one PostgreSQL transaction.
/// </summary>
/// <remarks>
///     The job repository and the scan repository of a scope work on the scoped context that this store receives, so a
///     transaction opened on that context covers the delete statement of the one and the save of the other.
///     <para>
///         The delete runs first. It compares the stored status, and when it keeps the job, nothing is written and the
///         transaction is rolled back. The delete also detaches the tracked job, so the save of the watermark does not
///         write edits that are pending on the deleted job. A failure of the watermark save rolls the delete back as well,
///         and the exception reaches the caller, which fails the job.
///     </para>
/// </remarks>
public sealed class EfSkippedReviewJobStore(
    MeisterProPRDbContext dbContext,
    IJobRepository jobs,
    IReviewPrScanWatermarkStore watermarks) : ISkippedReviewJobStore
{
    /// <inheritdoc />
    public async Task<bool> DeleteAndSaveReviewWatermarkAsync(ReviewJob job, string revisionKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(revisionKey);

        // The in-memory provider of the controller tests has no transactions. A transaction that the caller opened
        // decides the commit itself, and the two writes run inside it.
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is not null)
        {
            if (!await jobs.DeleteAsync(job.Id, ct).ConfigureAwait(false))
            {
                return false;
            }

            await this.SaveWatermarkAsync(job, revisionKey, ct).ConfigureAwait(false);
            return true;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await jobs.DeleteAsync(job.Id, ct).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }

            await this.SaveWatermarkAsync(job, revisionKey, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // The disposal rolls the transaction back. The scan entries of the pull request still hold the watermark of
            // the rolled-back save, and the next save on this context would write it, so they are detached.
            this.DetachScanOf(job);
            throw;
        }
    }

    private Task SaveWatermarkAsync(ReviewJob job, string revisionKey, CancellationToken ct)
    {
        return watermarks.SetReviewWatermarkAsync(
            job.ClientId,
            job.OrganizationUrl,
            job.ProjectId,
            job.RepositoryId,
            job.PullRequestId,
            revisionKey,
            ct);
    }

    private void DetachScanOf(ReviewJob job)
    {
        var scanIds = new HashSet<Guid>();
        foreach (var entry in dbContext.ChangeTracker.Entries<ReviewPrScan>().ToList())
        {
            var scan = entry.Entity;
            if (scan.ClientId == job.ClientId
                && scan.OrganizationUrl == job.OrganizationUrl
                && scan.ProjectId == job.ProjectId
                && scan.RepositoryId == job.RepositoryId
                && scan.PullRequestId == job.PullRequestId)
            {
                scanIds.Add(scan.Id);
                entry.State = EntityState.Detached;
            }
        }

        foreach (var entry in dbContext.ChangeTracker.Entries<ReviewPrScanThread>().ToList())
        {
            if (scanIds.Contains(entry.Entity.ReviewPrScanId))
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
