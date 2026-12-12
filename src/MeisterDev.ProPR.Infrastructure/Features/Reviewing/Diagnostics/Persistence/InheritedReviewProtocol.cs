// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Linq.Expressions;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Diagnostics.Persistence;

/// <summary>
///     Selects the protocol that the job page shows for a file that a job took over from an earlier attempt of the same
///     revision. The job page shows such a protocol only when the earlier attempt recorded a pass that this rule selects
///     for the file, so a job that took over a file from an attempt that itself took the file over shows none for it.
/// </summary>
internal static class InheritedReviewProtocol
{
    /// <summary>A file result that a job took over from an earlier attempt and that completed without a failure.</summary>
    public static readonly Expression<Func<ReviewFileResult, bool>> IsResumed = result =>
        result.IsComplete && !result.IsFailed && !result.IsExcluded && !result.IsCarriedForward
        && result.ResumedFromJobId != null && result.ResumedFromFileResultId != null;

    private static readonly Func<ReviewFileResult, bool> IsResumedFile = IsResumed.Compile();

    public static IEnumerable<ReviewFileResult> ResumedFiles(ReviewJob job) => job.FileReviewResults.Where(IsResumedFile);

    /// <summary>
    ///     Whether the job page shows an inherited protocol for one of the resumed files of a job: a pass of the source job
    ///     that <see cref="SelectSourcePasses(IReadOnlyCollection{ReviewFileResult}, IEnumerable{SourcePass})" /> selects.
    ///     The files are grouped by their source job, as the job page groups them.
    /// </summary>
    /// <param name="resumed">The resumed files of one job.</param>
    /// <param name="sourcePassesOf">The candidate passes of a source job, or no passes for a source job that does not exist.</param>
    public static bool ShowsInheritedProtocol(IEnumerable<ReviewFileResult> resumed, Func<Guid, IEnumerable<SourcePass>> sourcePassesOf) =>
        resumed
            .GroupBy(result => result.ResumedFromJobId!.Value)
            .Any(group => SelectSourcePasses(group.ToArray(), sourcePassesOf(group.Key)).Count > 0);

    /// <summary>
    ///     The passes of the source jobs that can be selected for one of the source file results: a pass for one of the
    ///     files, or a pass over a group of files.
    /// </summary>
    public static IQueryable<SourcePassOfJob> SourcePassCandidates(
        IQueryable<ReviewJobProtocol> protocols, IReadOnlyCollection<Guid> sourceJobIds, IReadOnlyCollection<Guid> sourceFileIds)
    {
        var jobIds = sourceJobIds.ToList();
        var fileIds = sourceFileIds.ToList();
        return protocols
            .Where(protocol => protocol.JobId.HasValue && jobIds.Contains(protocol.JobId.Value)
                                                       && (protocol.FileResultId.HasValue
                                                           ? fileIds.Contains(protocol.FileResultId.Value)
                                                           : protocol.Events.Any(evt => evt.Name == ReviewProtocolEventNames.ReviewGroupStarted)))
            .Select(protocol => new SourcePassOfJob(
                protocol.JobId!.Value,
                protocol.Id,
                protocol.FileResultId,
                protocol.AttemptNumber,
                protocol.StartedAt,
                protocol.CompletedAt,
                protocol.Outcome,
                protocol.Events.Where(evt => evt.Name == ReviewProtocolEventNames.ReviewGroupStarted).Select(evt => evt.OutputSummary).FirstOrDefault()));
    }

    /// <summary>
    ///     Reads which of the given jobs show an inherited protocol on the job page, by the rule of
    ///     <see cref="ShowsInheritedProtocol" />. One query reads the resumed files of the jobs, and a second one reads the
    ///     candidate passes of their source jobs.
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> FindJobsWithInheritedProtocolAsync(
        MeisterProPRDbContext db, IReadOnlyCollection<Guid> jobIds, CancellationToken ct)
    {
        if (jobIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var ids = jobIds.ToList();
        var resumed = await db.ReviewFileResults.AsNoTracking()
            .Where(result => ids.Contains(result.JobId))
            .Where(IsResumed)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (resumed.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var candidates = (await SourcePassCandidates(
                    db.ReviewJobProtocols.AsNoTracking(),
                    resumed.Select(result => result.ResumedFromJobId!.Value).Distinct().ToArray(),
                    resumed.Select(result => result.ResumedFromFileResultId!.Value).Distinct().ToArray())
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(candidate => candidate.JobId, candidate => candidate.Pass);
        return resumed
            .GroupBy(result => result.JobId)
            .Where(job => ShowsInheritedProtocol(job, sourceJobId => candidates[sourceJobId]))
            .Select(job => job.Key)
            .ToHashSet();
    }

    public static IReadOnlyDictionary<Guid, Guid> SelectSourcePasses(ReviewJob sourceJob, IReadOnlyCollection<ReviewFileResult> resumed) =>
        SelectSourcePasses(resumed, sourceJob.Protocols.Select(SourcePass.FromProtocol));

    public static IReadOnlyList<ReviewFileResult> FindResumedFiles(ReviewJob job, ReviewJob sourceJob, Guid protocolId)
    {
        var resumed = ResumedFiles(job).Where(result => result.ResumedFromJobId == sourceJob.Id).ToArray();
        var selected = SelectSourcePasses(sourceJob, resumed);
        return resumed.Where(result => selected.GetValueOrDefault(result.ResumedFromFileResultId!.Value) == protocolId).ToArray();
    }

    public static IReadOnlyDictionary<Guid, Guid> SelectSourcePasses(IReadOnlyCollection<ReviewFileResult> resumed, IEnumerable<SourcePass> sourcePasses)
    {
        var byPath = resumed.ToLookup(result => result.FilePath, StringComparer.Ordinal);
        var fileIds = resumed.Select(result => result.ResumedFromFileResultId!.Value).ToHashSet();
        var selected = new Dictionary<Guid, Guid>();
        var standalone = new Dictionary<Guid, Guid>();
        var unprovenGroups = new HashSet<Guid>();
        var ambiguousGroups = new HashSet<Guid>();

        foreach (var source in sourcePasses
                     .OrderByDescending(candidate => candidate.CompletedAt)
                     .ThenByDescending(candidate => candidate.StartedAt))
        {
            if (source.FileResultId is { } fileId)
            {
                if (fileIds.Contains(fileId) && string.Equals(source.Outcome, "Completed", StringComparison.OrdinalIgnoreCase))
                {
                    standalone.TryAdd(fileId, source.Id);
                    selected.TryAdd(fileId, source.Id);
                }

                continue;
            }

            if (!ReviewGroupProtocolProjection.HasCompletedFiles(source.Outcome)
                || ReviewGroupProtocolProjection.ReadGroup(source.GroupMetadata) is not { } group)
            {
                continue;
            }

            var leaseGeneration = ReviewGroupProtocolProjection.ReadLeaseGeneration(source.GroupMetadata);
            foreach (var result in group.FilePaths.SelectMany(path => byPath[path]))
            {
                if (!ReviewGroupProtocolProjection.MatchesAttempt(result, source.AttemptNumber, allowUnknownAttempt: true, leaseGeneration))
                {
                    continue;
                }

                var resultId = result.ResumedFromFileResultId!.Value;
                if (result.ModelEvidence is null && !unprovenGroups.Add(resultId))
                {
                    ambiguousGroups.Add(resultId);
                }

                selected.TryAdd(resultId, source.Id);
            }
        }

        // A completed individual pass identifies the exact file checkpoint. Without model evidence, group
        // membership alone cannot distinguish which attempt wrote that checkpoint.
        foreach (var fileId in unprovenGroups)
        {
            if (standalone.TryGetValue(fileId, out var protocolId))
            {
                selected[fileId] = protocolId;
            }
            else if (ambiguousGroups.Contains(fileId))
            {
                selected.Remove(fileId);
            }
        }

        return selected;
    }

    public static ProtocolInheritanceDto CreateMetadata(ReviewJobProtocol source, ReviewFileResult result) =>
        new(result.ResumedFromJobId!.Value, source.FileResultId, source.Id, source.CompletedAt);

    /// <summary>A candidate pass together with its source job.</summary>
    internal sealed record SourcePassOfJob(
        Guid JobId,
        Guid Id,
        Guid? FileResultId,
        int AttemptNumber,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        string? Outcome,
        string? GroupMetadata)
    {
        public SourcePass Pass => new(this.Id, this.FileResultId, this.AttemptNumber, this.StartedAt, this.CompletedAt, this.Outcome, this.GroupMetadata);
    }

    internal sealed record SourcePass(
        Guid Id,
        Guid? FileResultId,
        int AttemptNumber,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        string? Outcome,
        string? GroupMetadata)
    {
        public static SourcePass FromProtocol(ReviewJobProtocol protocol) =>
            new(
                protocol.Id, protocol.FileResultId, protocol.AttemptNumber, protocol.StartedAt, protocol.CompletedAt, protocol.Outcome,
                protocol.Events.FirstOrDefault(evt => evt.Name == ReviewProtocolEventNames.ReviewGroupStarted)?.OutputSummary);
    }
}
