// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;

/// <summary>
///     No-op implementation of <see cref="IReviewThreadStatusWriter" /> used when <c>ADO_STUB_PR=true</c>.
///     Thread status update calls are logged but no ADO API call is made.
/// </summary>
internal sealed partial class StubAdoThreadClient(ILogger<StubAdoThreadClient> logger) : IReviewThreadStatusWriter
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public Task ResolveThreadAsync(Guid clientId, ReviewThreadRef thread, CancellationToken ct = default) =>
        ((IReviewThreadStatusWriter)this).UpdateThreadStatusAsync(clientId, thread, "fixed", ct);

    public Task UpdateThreadStatusAsync(
        Guid clientId,
        ReviewThreadRef thread,
        string status,
        CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateThreadStatusAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int threadId,
        string status,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        LogStubCall(logger, pullRequestId, threadId, status);
        return Task.CompletedTask;
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message =
            "StubAdoThreadClient: skipped UpdateThreadStatus for PR#{PullRequestId} thread {ThreadId} → '{Status}' (ADO_STUB_PR=true)")]
    private static partial void LogStubCall(ILogger logger, int pullRequestId, int threadId, string status);
}
