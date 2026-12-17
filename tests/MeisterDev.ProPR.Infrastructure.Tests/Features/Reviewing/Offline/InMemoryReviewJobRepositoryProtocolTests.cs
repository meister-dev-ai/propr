// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Offline;
using MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Diagnostics;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Offline;

/// <summary>
///     Whether the in-memory store, which the offline path uses, reports a protocol for a job. It takes the cases of the
///     relational readers, so both answer the same for the same jobs.
/// </summary>
public sealed class InMemoryReviewJobRepositoryProtocolTests
{
    // A job has a protocol when the job page shows one: its own protocol rows, or for a file that it took over from an
    // earlier attempt, the pass of that attempt that the job page selects for the file. The diagnostics reader, which
    // serves the job page, gives the same answer for every job.
    [Fact]
    public async Task ListAndHistory_ReportWhetherTheJobPageHasAProtocolOfAJob()
    {
        var jobs = new InMemoryReviewJobRepository(LocalScmPolicies.Policies);
        var clientId = Guid.NewGuid();
        var cases = InheritedProtocolCases.Create(at => new ReviewJob(Guid.NewGuid(), clientId, "https://dev.azure.com/org", "proj", "repo", 9235, 1)
            { SubmittedAt = at });
        foreach (var (job, _) in cases.Jobs)
        {
            await jobs.AddAsync(job);
        }

        var (_, list) = await jobs.GetJobListPageAsync(20, 0, null, clientId);
        var (_, page) = await jobs.GetPullRequestHistoryPageAsync(10, 0, null, clientId);

        Assert.Equal(cases.Expected, list.ToDictionary(job => job.Id, job => job.HasProtocol));
        Assert.Equal(cases.Expected, Assert.Single(page).Jobs.ToDictionary(job => job.Id, job => job.HasProtocol));
        var diagnostics = new InMemoryReviewDiagnosticsReader(jobs);
        foreach (var (job, showsProtocol) in cases.Jobs)
        {
            Assert.Equal(showsProtocol, (await diagnostics.GetJobProtocolAsync(job.Id, includeEvents: false))!.Protocols.Count > 0);
        }
    }
}
