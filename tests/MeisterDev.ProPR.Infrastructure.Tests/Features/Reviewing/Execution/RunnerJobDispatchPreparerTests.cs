// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Admission;
using MeisterDev.ProPR.Application.Features.Admission.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Services;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Application.Services;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using MeisterDev.ProPR.TestSupport;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Reviewing.Execution;

/// <summary>
///     Dispatch has to hand the runner two things this replica will be asked for later: the workspace it
///     fetches from, and the tools it calls back through. The tools were registered nowhere, so every proxied
///     call missed the registry and came back refused, and refused as a lost lease, which pointed the reader
///     at the lease machinery for a problem that was not there.
/// </summary>
public sealed class RunnerJobDispatchPreparerTests
{
    private static readonly Guid JobId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    private readonly IReviewRepositoryWorkspaceManager _workspaces =
        Substitute.For<IReviewRepositoryWorkspaceManager>();

    private readonly IReviewContextToolsFactory _toolsFactory = Substitute.For<IReviewContextToolsFactory>();
    private readonly RunnerWorkspaceRegistry _workspaceRegistry = new();
    private readonly RunnerJobToolsRegistry _toolsRegistry = new();
    private readonly IPullRequestFetcher _pullRequests = Substitute.For<IPullRequestFetcher>();

    [Fact]
    public async Task PreparingAJob_RegistersTheToolsTheRunnerWillCallBackThrough()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        var tools = Substitute.For<IReviewContextTools>();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(tools);

        var preparation = await this.CreatePreparer().PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        var held = this._toolsRegistry.Find(JobId);
        Assert.NotNull(held);
        Assert.Same(tools, held!.Tools);
    }

    // The same request the in-process path builds, so a proxied call answers from the same context rather
    // than from a differently-shaped one.
    [Fact]
    public async Task TheRegisteredTools_AreBuiltForTheJobUnderReview()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>())
            .Returns(Substitute.For<IReviewContextTools>());

        await this.CreatePreparer().PrepareAsync(job, MakeLease());

        this._toolsFactory.Received(1).Create(
            Arg.Is<ReviewContextToolsRequest>(request =>
                request.CodeReview.Number == job.PullRequestId
                && request.ClientId == job.ClientId
                && request.SourceBranch == "feature"
                && request.TargetBranch == "main"
                && request.Workspace != null));
    }

    // Claiming a knowledge surface the installation does not have is the failure this guards: an executor
    // told "nothing found" records that as evidence, where "not offered" is not evidence of anything.
    [Fact]
    public async Task WithNoProCursorGateway_CodeKnowledgeIsNotClaimedAsOffered()
    {
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>())
            .Returns(Substitute.For<IReviewContextTools>());

        await this.CreatePreparer().PrepareAsync(MakeJob(), MakeLease());

        Assert.False(this._toolsRegistry.Find(JobId)!.CodeKnowledgeOffered);
    }

    // A job that cannot be prepared must leave nothing registered behind it.
    [Fact]
    public async Task AJobWithNoResolvedRevision_RegistersNothing()
    {
        this.GivenAPreparedWorkspace();
        var job = new ReviewJob(JobId, Guid.NewGuid(), "https://forge.invalid/org", "project", "repo", 42, 1);

        var preparation = await this.CreatePreparer().PrepareAsync(job, MakeLease());

        Assert.False(preparation.Succeeded);
        Assert.Null(this._toolsRegistry.Find(JobId));
    }

    // A resumed job leased to a runner used to re-pay everything: the adoption the in-process path
    // applies at review start happened nowhere on the dispatch path, so the executor's prior-results
    // read found nothing to skip.
    [Fact]
    public async Task PreparingAJob_AdoptsAPriorAttemptsFinishedFilesBeforeTheManifestLeaves()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace(changedPaths: ["src/a.cs", "src/b.cs"]);
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());

        var priorAttempt = new ReviewJob(Guid.NewGuid(), job.ClientId, job.OrganizationUrl, "project", "repo", 42, 1);
        var finished = new ReviewFileResult(priorAttempt.Id, "src/a.cs");
        finished.MarkCompleted("looks fine", [], ["pass-1"]);
        priorAttempt.FileReviewResults.Add(finished);

        var executionStore = Substitute.For<IReviewJobExecutionStore>();
        executionStore.GetBestTerminalJobWithFileResultsByStoredRevisionAsync(
                job.ClientId,
                job.OrganizationUrl, "project", "repo", 42, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(priorAttempt);
        var scans = Substitute.For<IReviewPrScanWatermarkStore>();
        var priorRows = Substitute.For<IReviewFileResultStore>();
        priorRows.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(job);

        var preparation = await this.CreatePreparer(
                reuse: new ReviewJobReuse(executionStore, scans, NullLogger.Instance, MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry),
                priorRows: priorRows)
            .PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        await executionStore.Received(1).AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/a.cs" && row.IsComplete && !row.IsCarriedForward),
            Arg.Any<CancellationToken>());
    }

    // A file review that failed in the baseline leaves no result to carry forward. The runner reviews every file
    // of the pull request that has no adopted row, so the failed file stays in the scope of the manifest and is
    // reviewed again, also when it did not change.
    [Fact]
    public async Task PreparingAJob_AgainstABaselineWithAFailedFileReview_LeavesTheFailedFileToTheRunner()
    {
        var clientId = Guid.NewGuid();
        var job = new ReviewJob(JobId, clientId, "https://forge.invalid/org", "project", "repo", 42, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "2", null));
        this.GivenAPreparedWorkspace(changedPaths: ["src/a.cs", "src/b.cs", "src/c.cs"]);
        this.GivenTheMirrorComparesWithTheBaseline("old-head-sha", "src/b.cs");
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());

        var baseline = new ReviewJob(Guid.NewGuid(), clientId, job.OrganizationUrl, "project", "repo", 42, 1);
        baseline.SetReviewRevision(new ReviewRevision("old-head-sha", "base-sha", null, "1", null));
        baseline.Status = JobStatus.Completed;
        var reviewed = new ReviewFileResult(baseline.Id, "src/a.cs");
        reviewed.MarkCompleted("looks fine", [], ["pass-1"]);
        baseline.FileReviewResults.Add(reviewed);
        var failed = new ReviewFileResult(baseline.Id, "src/c.cs");
        failed.MarkFailed("The model endpoint refused the request.");
        baseline.FileReviewResults.Add(failed);

        var executionStore = Substitute.For<IReviewJobExecutionStore>();
        executionStore.GetLatestReusableTerminalJobAsync(
                clientId, job.OrganizationUrl, "project", "repo", 42, job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(baseline);
        var priorRows = Substitute.For<IReviewFileResultStore>();
        priorRows.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(job);

        var preparation = await this.CreatePreparer(
                reuse: new ReviewJobReuse(
                    executionStore,
                    Substitute.For<IReviewPrScanWatermarkStore>(),
                    NullLogger.Instance,
                    MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry),
                priorRows: priorRows)
            .PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        Assert.Contains("src/c.cs", preparation.Request!.ChangedPaths);
        await executionStore.Received(1).AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/a.cs" && row.IsCarriedForward),
            Arg.Any<CancellationToken>());
        await executionStore.DidNotReceive().AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/c.cs"),
            Arg.Any<CancellationToken>());
    }

    // A partial baseline reviewed a.cs and b.cs before the next push changed b.cs. The runner reviews the whole
    // pull request, so only a.cs, which did not change, carries forward. Without a comparison from the mirror,
    // nothing carries forward.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparingAJob_AgainstAPartialBaseline_AdoptsOnlyTheReviewedFilesThatDidNotChange(bool mirrorCompares)
    {
        var clientId = Guid.NewGuid();
        var job = new ReviewJob(JobId, clientId, "https://forge.invalid/org", "project", "repo", 42, 2);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "2", null));
        this.GivenAPreparedWorkspace(changedPaths: ["src/a.cs", "src/b.cs", "src/c.cs"]);
        if (mirrorCompares)
        {
            this.GivenTheMirrorComparesWithTheBaseline("old-head-sha", "src/b.cs");
        }
        else
        {
            this._preparedWorkspace!.GetPathsChangedSinceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<string>?>(null));
        }

        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());

        var baseline = new ReviewJob(Guid.NewGuid(), clientId, job.OrganizationUrl, "project", "repo", 42, 1);
        baseline.SetReviewRevision(new ReviewRevision("old-head-sha", "base-sha", null, "1", null));
        baseline.Status = JobStatus.Superseded;
        foreach (var path in new[] { "src/a.cs", "src/b.cs" })
        {
            var row = new ReviewFileResult(baseline.Id, path);
            row.MarkCompleted("looks fine", [], ["pass-1"]);
            baseline.FileReviewResults.Add(row);
        }

        var executionStore = Substitute.For<IReviewJobExecutionStore>();
        executionStore.GetLatestReusableTerminalJobAsync(
                clientId, job.OrganizationUrl, "project", "repo", 42, job.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(baseline);
        var priorRows = Substitute.For<IReviewFileResultStore>();
        priorRows.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(job);

        var preparation = await this.CreatePreparer(
                reuse: new ReviewJobReuse(
                    executionStore,
                    Substitute.For<IReviewPrScanWatermarkStore>(),
                    NullLogger.Instance,
                    MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry),
                priorRows: priorRows)
            .PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        await executionStore.Received(mirrorCompares ? 1 : 0).AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/a.cs" && row.IsCarriedForward),
            Arg.Any<CancellationToken>());
        await executionStore.DidNotReceive().AddFileResultAsync(
            Arg.Is<ReviewFileResult>(row => row.FilePath == "src/b.cs"),
            Arg.Any<CancellationToken>());
    }

    // Adoption happens once. A job re-dispatched after a lost claim already has its rows, and writing
    // them again would violate the one-row-per-file invariant the store enforces.
    [Fact]
    public async Task AJobThatAlreadyHasRows_AdoptsNothingASecondTime()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace(changedPaths: ["src/a.cs"]);
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());

        var alreadyAdopted = new ReviewJob(JobId, job.ClientId, job.OrganizationUrl, "project", "repo", 42, 1);
        var row = new ReviewFileResult(JobId, "src/a.cs");
        row.MarkCompleted("done", [], []);
        alreadyAdopted.FileReviewResults.Add(row);

        var executionStore = Substitute.For<IReviewJobExecutionStore>();
        var scans = Substitute.For<IReviewPrScanWatermarkStore>();
        var priorRows = Substitute.For<IReviewFileResultStore>();
        priorRows.GetByIdWithFileResultsAsync(job.Id, Arg.Any<CancellationToken>()).Returns(alreadyAdopted);

        await this.CreatePreparer(
                reuse: new ReviewJobReuse(executionStore, scans, NullLogger.Instance, MeisterDev.ProPR.TestSupport.LocalScmPolicies.Registry),
                priorRows: priorRows)
            .PrepareAsync(job, MakeLease());

        await executionStore.DidNotReceiveWithAnyArgs().AddFileResultAsync(default!, default);
    }

    // Dispatch is the last point at which the control plane holds the author: the completion can be handled by
    // another replica, and the manifest the runner receives does not carry it.
    [Fact]
    public async Task PreparingAJob_RecordsTheAuthorTheConversationFetchNamed()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        var author = new PullRequestAuthor(
            new ProviderHostRef(ScmProvider.AzureDevOps, "https://forge.invalid/org"),
            "4242",
            "octo-dev",
            "Octo Dev",
            false);
        this.GivenAConversation(author);
        var jobs = Substitute.For<IReviewJobExecutionStore>();

        var preparation = await this.CreatePreparer(jobs: jobs).PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        await jobs.Received(1).UpdatePullRequestAuthorAsync(
            job.Id,
            Arg.Is<PullRequestAuthor>(recorded => recorded.AuthorKey == author.AuthorKey),
            Arg.Any<CancellationToken>());
    }

    // A conversation the provider named no author on records nothing, and so does one that could not be read
    // at all. Both leave the columns empty rather than recording the connection that performed the fetch.
    [Fact]
    public async Task PreparingAJob_WithNoAuthorOnTheConversation_RecordsNothing()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        this.GivenAConversation(null);
        var jobs = Substitute.For<IReviewJobExecutionStore>();

        await this.CreatePreparer(jobs: jobs).PrepareAsync(job, MakeLease());

        await jobs.DidNotReceiveWithAnyArgs().UpdatePullRequestAuthorAsync(default, default!, default);
    }

    // The author column feeds metering. A write that fails must not cost the runner its offer: the lease is
    // released when preparation does not succeed, so a throw here would return the job to the queue and the
    // request would come back empty.
    [Fact]
    public async Task PreparingAJob_WhenTheAuthorWriteFails_StillPreparesTheDispatch()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        var tools = Substitute.For<IReviewContextTools>();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(tools);
        this.GivenAConversation(
            new PullRequestAuthor(
                new ProviderHostRef(ScmProvider.AzureDevOps, "https://forge.invalid/org"),
                "4242"));
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.UpdatePullRequestAuthorAsync(
                Arg.Any<Guid>(),
                Arg.Any<PullRequestAuthor>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the author column is unavailable")));

        var preparation = await this.CreatePreparer(jobs: jobs).PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        Assert.Null(preparation.Failure);
        Assert.NotNull(preparation.Request);
        Assert.NotNull(this._workspaceRegistry.Find(JobId));
        Assert.Same(tools, this._toolsRegistry.Find(JobId)!.Tools);
    }

    // The runner path measures the diff it would send, so the same bound decides the same way wherever the
    // review runs. A client that set only this bound used to be admitted here without any evaluation.
    [Fact]
    public async Task PreparingAJob_OverTheDiffByteBound_RefusesTheDispatch()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace(["src/a.cs"]);
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        this._preparedWorkspace!.CountDiffBytesAsync(
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(9_000_000L);
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxDiffBytes: 4_000_000));
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var preparation = await this.CreatePreparer(jobs: jobs, clientRegistry: clients).PrepareAsync(job, MakeLease());

        Assert.False(preparation.Succeeded);
        await jobs.Received(1).SetAdmissionRefusedAsync(
            job.Id,
            Arg.Is<string>(reason => reason.Contains("9,000,000 bytes", StringComparison.Ordinal)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    // The measurement pairs every renamed file with its original path, as the review diff does, so a file that the
    // pull request only moves does not count its whole content toward the bound.
    [Fact]
    public async Task PreparingAJob_MeasuresRenamedFilesWithTheirOriginalPaths()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace(["src/a.cs"]);
        this._preparedWorkspace!.GetChangedFilesAsync(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<ChangedFileSummary>>(
                [
                    new ChangedFileSummary("src/a.cs", ChangeType.Edit),
                    new ChangedFileSummary("src/moved/b.cs", ChangeType.Rename, "src/b.cs"),
                ]));
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxChangedLines: 1_000, MaxDiffBytes: 1_000_000));

        await this.CreatePreparer(clientRegistry: clients).PrepareAsync(job, MakeLease());

        await this._preparedWorkspace.Received(1).CountChangedLinesAsync(
            Arg.Is<IReadOnlyCollection<string>>(paths => paths.SequenceEqual(new[] { "src/a.cs", "src/moved/b.cs" })),
            Arg.Is<IReadOnlyCollection<string>>(originals => originals.SequenceEqual(new[] { "src/b.cs" })),
            Arg.Any<CancellationToken>());
        await this._preparedWorkspace.Received(1).CountDiffBytesAsync(
            Arg.Any<IReadOnlyCollection<string>>(),
            Arg.Is<IReadOnlyCollection<string>>(originals => originals.SequenceEqual(new[] { "src/b.cs" })),
            Arg.Any<CancellationToken>());
    }

    // The refusal is recorded on the job and shown there. A provider that refuses the comment must not turn
    // the refusal into a failed preparation, which would return the job to the queue and dispatch it again.
    [Fact]
    public async Task PreparingAJob_WhenTheRefusalNoticeCannotBePosted_StillRefusesTheDispatch()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace(["src/a.cs"]);
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        this._preparedWorkspace!.CountDiffBytesAsync(
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(9_000_000L);
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxDiffBytes: 4_000_000));
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        var notice = Substitute.For<IReviewAdmissionNotice>();
        notice.PostAsync(
                Arg.Any<ReviewJob>(),
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<PrCommentThread>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the provider refused the comment")));

        var preparation = await this.CreatePreparer(jobs: jobs, clientRegistry: clients, admissionNotice: notice)
            .PrepareAsync(job, MakeLease());

        Assert.False(preparation.Succeeded);
        Assert.NotNull(preparation.Failure);
        await jobs.Received(1).SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // The bound rides on the preparation request, because the transfer that has to be stopped happens there
    // and nothing here can weigh a repository that has not been fetched.
    [Fact]
    public async Task PreparingAJob_CarriesTheClientsRepositorySizeBoundOnTheWorkspaceRequest()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 2_048));

        var preparation = await this.CreatePreparer(clientRegistry: clients).PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        await this._workspaces.Received(1).PrepareAsync(
            Arg.Is<ReviewRepositoryWorkspaceRequest>(request => request.MaxRepositoryMegabytes == 2_048),
            Arg.Any<CancellationToken>());
    }

    // The manifest is resolved from the settings the tools were built with, so a limit changed between the two steps
    // cannot give the runner and its tools different limits.
    [Fact]
    public async Task PreparingAJob_HandsTheSettingsTheToolsWereBuiltWithToTheManifestRequest()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithLimits(new TenantReviewLimits(262_144, 131_072));

        var preparation = await this.CreatePreparer(clientRegistry: clients).PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        this._toolsFactory.Received(1).Create(Arg.Is<ReviewContextToolsRequest>(request => request.MaxFileSizeBytes == 262_144));
        Assert.Equal(262_144, preparation.Request!.Settings!.Limits.MaxFileSizeBytes);
        await clients.Received(1).GetReviewSettingsAsync(job.ClientId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreparingAJob_WhoseRepositoryPassedTheBoundWhileItWasFetched_RefusesItAndPostsTheReason()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this.GivenTheRepositoryPassedTheSizeBound(measuredMegabytes: 4_096, limitMegabytes: 2_048);
        var policy = new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 2_048);
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(policy);
        var jobs = Substitute.For<IReviewJobExecutionStore>();
        jobs.SetAdmissionRefusedAsync(job.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        var notice = Substitute.For<IReviewAdmissionNotice>();

        var preparation = await this.CreatePreparer(jobs: jobs, clientRegistry: clients, admissionNotice: notice)
            .PrepareAsync(job, MakeLease());

        Assert.False(preparation.Succeeded);
        Assert.Contains("4,096 MB", preparation.Failure, StringComparison.Ordinal);
        Assert.Contains("2,048 MB", preparation.Failure, StringComparison.Ordinal);
        await jobs.Received(1).SetAdmissionRefusedAsync(
            job.Id,
            Arg.Is<string>(reason => reason.Contains("4,096 MB", StringComparison.Ordinal)
                                     && reason.Contains("2,048 MB", StringComparison.Ordinal)),
            policy.Fingerprint,
            Arg.Any<CancellationToken>());
        await clients.Received(1).GetReviewSettingsAsync(job.ClientId, Arg.Any<CancellationToken>());
        await notice.Received(1).PostAsync(
            job,
            Arg.Any<string>(),
            Arg.Any<IReadOnlyList<PrCommentThread>?>(),
            Arg.Any<CancellationToken>());
    }

    // The runner never sees the job, so nothing on this replica is registered for it either.
    [Fact]
    public async Task PreparingAJob_WhoseRepositoryPassedTheBound_RegistersNoWorkspaceAndNoTools()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this.GivenTheRepositoryPassedTheSizeBound(measuredMegabytes: 4_096, limitMegabytes: 2_048);
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxRepositoryMegabytes: 2_048));

        await this.CreatePreparer(clientRegistry: clients).PrepareAsync(job, MakeLease());

        Assert.Null(this._workspaceRegistry.Find(JobId));
        Assert.Null(this._toolsRegistry.Find(JobId));
    }

    // An empty set has a measured size of zero. Left unmeasured, the evaluator reads the dimension as one this
    // point could not answer and leaves the bound to a point that never comes.
    [Fact]
    public async Task PreparingAJob_WithNothingLeftToReview_MeasuresZeroInsteadOfLeavingItUnmeasured()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());
        var clients = Substitute.For<IClientRegistry>();
        clients.ReviewSettings().WithAdmission(new ReviewAdmissionPolicy(MaxChangedLines: 1, MaxDiffBytes: 1));
        var jobs = Substitute.For<IReviewJobExecutionStore>();

        var preparation = await this.CreatePreparer(jobs: jobs, clientRegistry: clients).PrepareAsync(job, MakeLease());

        Assert.True(preparation.Succeeded);
        await this._preparedWorkspace!.DidNotReceiveWithAnyArgs().CountChangedLinesAsync(default!, default!, default);
        await this._preparedWorkspace.DidNotReceiveWithAnyArgs().CountDiffBytesAsync(default!, default!, default);
        await jobs.DidNotReceiveWithAnyArgs().SetAdmissionRefusedAsync(default, default!, default, default);
    }

    private void GivenAConversation(PullRequestAuthor? author)
    {
        this._pullRequests
            .FetchThreadContextAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new PullRequest(
                        "https://forge.invalid/org",
                        "project",
                        "repo",
                        "repo",
                        42,
                        1,
                        "Test PR",
                        null,
                        "feature",
                        "main",
                        new List<ChangedFile>().AsReadOnly(),
                        Author: author)));
    }

    private static ReviewJob MakeJob()
    {
        var job = new ReviewJob(JobId, Guid.NewGuid(), "https://forge.invalid/org", "project", "repo", 42, 1);
        job.SetReviewRevision(new ReviewRevision("head-sha", "base-sha", null, "rev-1", "base-sha...head-sha"));
        return job;
    }

    private static ReviewJobLease MakeLease()
    {
        return new ReviewJobLease(JobId, "runner-1", 1, DateTimeOffset.UtcNow.AddMinutes(5));
    }

    private IReviewRepositoryWorkspace? _preparedWorkspace;

    // The workspace has to outlive the offer, because the runner fetches from its mirror throughout its
    // execution, and still be released when the job leaves this replica. The registry owns it for that whole
    // span. A preparer that let it fall out of scope instead kept two checkouts on disk per job.
    [Fact]
    public async Task ThePreparedWorkspace_IsOwnedByTheRegistryAndDisposedWithItsRelease()
    {
        var job = MakeJob();
        this.GivenAPreparedWorkspace();
        this._toolsFactory.Create(Arg.Any<ReviewContextToolsRequest>()).Returns(Substitute.For<IReviewContextTools>());

        await this.CreatePreparer().PrepareAsync(job, MakeLease());
        Assert.NotNull(this._workspaceRegistry.Find(JobId));
        await this._preparedWorkspace!.DidNotReceive().DisposeAsync();

        await this._workspaceRegistry.ReleaseAsync(JobId);

        Assert.Null(this._workspaceRegistry.Find(JobId));
        await this._preparedWorkspace!.Received(1).DisposeAsync();
    }

    private void GivenAPreparedWorkspace(IReadOnlyList<string>? changedPaths = null)
    {
        this._pullRequests
            .FetchRefAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PullRequestRef("feature", "main", PrStatus.Active)));

        var workspace = Substitute.For<IReviewRepositoryWorkspace>();
        this._preparedWorkspace = workspace;
        workspace.Lease.Returns(
            new ReviewRepositoryWorkspaceLease(
                JobId,
                "key",
                "/mirror",
                "/head",
                "head-sha",
                "base-sha",
                "merge-base",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                "Ready"));
        workspace.GetChangedFilesAsync(Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult<IReadOnlyList<ChangedFileSummary>>([.. (changedPaths ?? []).Select(path => new ChangedFileSummary(path, ChangeType.Edit))]));

        this._workspaces
            .PrepareAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ReviewRepositoryWorkspacePreparationResult(workspace, null)));
    }

    private void GivenTheMirrorComparesWithTheBaseline(string baselineHeadSha, params string[] changedPaths)
    {
        this._preparedWorkspace!.GetPathsChangedSinceAsync(baselineHeadSha, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>(changedPaths, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>
    ///     Makes workspace preparation report that it stopped the transfer at the client's repository-size
    ///     bound, which is what the manager reports when its watch cancels a fetch or a checkout.
    /// </summary>
    /// <param name="measuredMegabytes">The size measured when the transfer was stopped.</param>
    /// <param name="limitMegabytes">The client's bound.</param>
    private void GivenTheRepositoryPassedTheSizeBound(int measuredMegabytes, int limitMegabytes)
    {
        this._workspaces
            .PrepareAsync(Arg.Any<ReviewRepositoryWorkspaceRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new ReviewRepositoryWorkspacePreparationResult(
                        null,
                        new ReviewWorkspaceFailure(
                            "fetch",
                            "repository_over_size_limit",
                            "The repository is larger than the client allows.",
                            Retryable: false,
                            FallbackApplied: false,
                            new ReviewRepositorySizeBreach(measuredMegabytes, limitMegabytes)))));
    }

    private RunnerJobDispatchPreparer CreatePreparer(
        ReviewJobReuse? reuse = null,
        IReviewFileResultStore? priorRows = null,
        IReviewJobExecutionStore? jobs = null,
        IClientRegistry? clientRegistry = null,
        IReviewAdmissionNotice? admissionNotice = null)
    {
        return new RunnerJobDispatchPreparer(
            this._workspaces,
            this._workspaceRegistry,
            this._toolsFactory,
            this._toolsRegistry,
            this._pullRequests,
            Microsoft.Extensions.Options.Options.Create(new ReviewWorkspaceOptions()),
            jobs ?? Substitute.For<IReviewJobExecutionStore>(),
            reuse: reuse,
            priorRows: priorRows,
            // A logger as dependency injection supplies one, so the paths that log a failure and carry on are
            // exercised as they run in the application.
            logger: NullLogger<RunnerJobDispatchPreparer>.Instance,
            clientRegistry: clientRegistry,
            admissionNotice: admissionNotice);
    }
}
