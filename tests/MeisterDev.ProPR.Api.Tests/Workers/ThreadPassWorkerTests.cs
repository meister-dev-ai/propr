// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Threading.Channels;
using MeisterDev.ProPR.Api.Workers;
using MeisterDev.ProPR.Application.Features.Reviewing.Threads.Ports;
using MeisterDev.ProPR.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Workers;

public sealed class ThreadPassWorkerTests
{
    // An HTTP timeout of a provider call raises a TaskCanceledException while the host keeps running. The worker logs
    // the failed pass and runs the next one; before, the cancellation ended the loop and no pass ran any more.
    [Fact]
    public async Task ExecuteAsync_WhenAnHttpTimeoutCancelsAPass_RunsTheNextPass()
    {
        var channel = Channel.CreateUnbounded<ThreadPassJob>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IAsyncDisposable, IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        ((IServiceScope)scope).ServiceProvider.Returns(serviceProvider);
        scopeFactory.CreateScope().Returns((IServiceScope)scope);
        var timedOut = CreateJob(7);
        var next = CreateJob(8);
        var nextProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passService = Substitute.For<IThreadPassService>();
        passService.ProcessAsync(timedOut, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")));
        passService.ProcessAsync(next, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                nextProcessed.TrySetResult();
                return Task.CompletedTask;
            });
        serviceProvider.GetService(typeof(IThreadPassService)).Returns(passService);

        var worker = new ThreadPassWorker(channel.Reader, scopeFactory, NullLogger<ThreadPassWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await channel.Writer.WriteAsync(timedOut);
            await channel.Writer.WriteAsync(next);
            await nextProcessed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        await passService.Received(1).ProcessAsync(timedOut, Arg.Any<CancellationToken>());
    }

    private static ThreadPassJob CreateJob(int pullRequestId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "https://dev.azure.com/org", "project", "repo", pullRequestId, 1, "revision", "trigger");
}
