// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Licensing.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.CodeAnalysis;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution;
using MeisterDev.ProPR.ProRV.Abstractions;
using MeisterDev.ProPR.Runner.Execution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MeisterDev.ProPR.Runner.Tests.Composition;

/// <summary>
///     Every optional service of the review engine is either supplied by the runner or listed as missing. Without the list, a
///     new optional service would stay empty on the runner, and a remote review would differ from a review on the server
///     without a note on its trace.
/// </summary>
public sealed class RunnerReviewEngineTests
{
    [Fact]
    public void EveryServiceTheRunnerLeavesOut_IsListed()
    {
        var services = Services();

        var leftOut = typeof(ReviewEngineServices).GetProperties()
            .Where(property => property.GetValue(services) is null or false)
            .Select(property => property.Name);

        Assert.Equal(leftOut.Order(StringComparer.Ordinal), RunnerReviewEngine.MissingServices.Select(service => service.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OnlyTheServicesWhoseAbsenceChangesTheReview_AppearOnTheTraceOfTheAttempt()
    {
        var recorder = Substitute.For<IProtocolRecorder>();
        var job = Guid.NewGuid();

        await RunnerReviewEngine.RecordMissingServicesAsync(recorder, job, 3, CancellationToken.None);

        var begin = Assert.Single(recorder.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(IProtocolRecorder.BeginAsync));
        Assert.Equal([job, 3], begin.GetArguments().Take(2));
        var recorded = recorder.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IProtocolRecorder.RecordReviewStrategyEventAsync))
            .Select(call => JsonDocument.Parse((string)call.GetArguments()[2]!).RootElement.GetProperty("collaborator").GetString())
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            [
                nameof(ReviewEngineServices.Observer), nameof(ReviewEngineServices.PullRequestWidePasses),
            ],
            recorded);
    }

    // The planner tests check that a reached limit stops the review before the next file. This test checks that the signal
    // of the runner reaches that limit.
    [Fact]
    public void TheBudgetSignalOfTheRunner_ReachesTheSpendingLimitOfTheEngine()
    {
        var exhausted = false;
        var limit = Services(() => exhausted).SpendingLimit!;

        Assert.False(limit.IsReached);
        exhausted = true;
        Assert.True(limit.IsReached);
        Assert.NotNull(limit.Spending);
    }

    private static ReviewEngineServices Services(Func<bool>? budgetExhausted = null) => RunnerReviewEngine.Services(
        Options.Create(new AiReviewOptions()),
        Substitute.For<IProtocolRecorder>(),
        Substitute.For<IReviewFileResultStore>(),
        Substitute.For<IChatClient>(),
        Substitute.For<IAiRuntimeResolver>(),
        Substitute.For<ILogicalModelResolver>(),
        Substitute.For<IThreadMemoryService>(),
        Substitute.For<IProRVPrefilter>(),
        Substitute.For<IStructuralCodeAnalyzer>(),
        Substitute.For<ILicensingCapabilityService>(),
        budgetExhausted ?? (() => false),
        NullLoggerFactory.Instance);
}
