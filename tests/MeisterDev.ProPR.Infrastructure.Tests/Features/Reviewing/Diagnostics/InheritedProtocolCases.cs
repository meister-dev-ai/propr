// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Diagnostics;

/// <summary>
///     Review jobs of one pull request whose job page shows a protocol or none, for the readers that report whether a job
///     has a protocol. Every reader gets the same jobs, so the relational and the in-memory readers are checked against the
///     same cases.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item><c>Recorded</c> reviewed <c>src/A.cs</c> in a completed pass of its own.</item>
///         <item><c>ResumedFromPass</c> took <c>src/A.cs</c> over from <c>Recorded</c>, whose pass the job page selects.</item>
///         <item><c>RecordedFailedPass</c> reviewed <c>src/B.cs</c>, but its pass for the file failed.</item>
///         <item><c>ResumedWithoutPass</c> took <c>src/B.cs</c> over from <c>RecordedFailedPass</c>, which has no pass to select.</item>
///         <item><c>ResumedTwice</c> took <c>src/A.cs</c> over from <c>ResumedFromPass</c>, which took the file over itself and recorded no pass.</item>
///         <item><c>FailedEarly</c> ended before its first file.</item>
///     </list>
/// </remarks>
internal sealed class InheritedProtocolCases
{
    private InheritedProtocolCases(IReadOnlyList<(ReviewJob Job, bool ShowsProtocol)> jobs) => this.Jobs = jobs;

    /// <summary>The jobs, oldest first, each with whether its job page shows a protocol.</summary>
    public IReadOnlyList<(ReviewJob Job, bool ShowsProtocol)> Jobs { get; }

    /// <summary>Whether the job page of each job shows a protocol.</summary>
    public IReadOnlyDictionary<Guid, bool> Expected => this.Jobs.ToDictionary(entry => entry.Job.Id, entry => entry.ShowsProtocol);

    /// <summary>Builds the jobs with their protocol rows and file results.</summary>
    /// <param name="newJob">Creates a job of the pull request submitted at the given time.</param>
    public static InheritedProtocolCases Create(Func<DateTimeOffset, ReviewJob> newJob)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var recorded = newJob(start);
        var reviewedA = Reviewed(recorded, "src/A.cs");
        recorded.Protocols.Add(Pass(recorded, reviewedA, "Completed", start));

        var resumedFromPass = newJob(start.AddMinutes(10));
        var resumedA = Resumed(resumedFromPass, reviewedA);

        var recordedFailedPass = newJob(start.AddMinutes(20));
        var reviewedB = Reviewed(recordedFailedPass, "src/B.cs");
        recordedFailedPass.Protocols.Add(Pass(recordedFailedPass, reviewedB, "Failed", start.AddMinutes(20)));

        var resumedWithoutPass = newJob(start.AddMinutes(30));
        Resumed(resumedWithoutPass, reviewedB);

        var resumedTwice = newJob(start.AddMinutes(40));
        Resumed(resumedTwice, resumedA);

        var failedEarly = newJob(start.AddMinutes(50));

        return new InheritedProtocolCases(
        [
            (recorded, true),
            (resumedFromPass, true),
            (recordedFailedPass, true),
            (resumedWithoutPass, false),
            (resumedTwice, false),
            (failedEarly, false),
        ]);
    }

    private static ReviewFileResult Reviewed(ReviewJob job, string path)
    {
        var result = new ReviewFileResult(job.Id, path);
        result.MarkCompleted($"Reviewed {path}", []);
        job.FileReviewResults.Add(result);
        return result;
    }

    private static ReviewFileResult Resumed(ReviewJob job, ReviewFileResult prior)
    {
        var result = ReviewFileResult.CreateResumed(job.Id, prior);
        job.FileReviewResults.Add(result);
        return result;
    }

    private static ReviewJobProtocol Pass(ReviewJob job, ReviewFileResult file, string outcome, DateTimeOffset startedAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            FileResultId = file.Id,
            AttemptNumber = 1,
            Label = file.FilePath,
            StartedAt = startedAt,
            CompletedAt = startedAt.AddMinutes(1),
            Outcome = outcome,
        };
}
