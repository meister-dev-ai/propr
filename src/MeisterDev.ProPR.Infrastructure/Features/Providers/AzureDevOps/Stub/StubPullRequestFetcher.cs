// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Stub;

/// <summary>
///     A stub implementation of <see cref="IPullRequestFetcher" /> for local development.
///     Returns a hardcoded fake pull request instead of contacting Azure DevOps.
///     Enable by setting <c>ADO_STUB_PR=true</c> in user secrets / environment variables.
/// </summary>
public sealed partial class StubPullRequestFetcher(ILogger<StubPullRequestFetcher> logger)
    : IPullRequestFetcher, IProviderPullRequestFetcher
{
    public ScmProvider Provider => ScmProvider.AzureDevOps;

    /// <inheritdoc />
    public Task<PullRequestRef> FetchRefAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        LogStubFetch(logger, pullRequestId);
        return Task.FromResult(new PullRequestRef("feature/stub-branch", "main", PrStatus.Active));
    }

    /// <inheritdoc />
    public Task<PullRequest> FetchAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        int? compareToIterationId = null,
        Guid? clientId = null,
        CancellationToken cancellationToken = default,
        ReviewRevision? compareToReviewRevision = null,
        IReviewRepositoryWorkspace? workspace = null,
        IReadOnlyCollection<string>? additionalFilePaths = null)
    {
        LogStubFetch(logger, pullRequestId);

        var changedFiles = new List<ChangedFile>
        {
            new(
                "/src/ExampleService.cs",
                ChangeType.Edit,
                """
                public class ExampleService
                {
                    public string GetGreeting(string name)
                    {
                        // TODO: remove hardcoded string
                        return "Hello, " + name + "!";
                    }

                    public int Divide(int a, int b)
                    {
                        return a / b; // potential divide-by-zero
                    }
                }
                """,
                """
                --- a/src/ExampleService.cs
                +++ b/src/ExampleService.cs
                @@ -1,8 +1,12 @@
                 public class ExampleService
                 {
                -    public string GetGreeting() => "Hello!";
                +    public string GetGreeting(string name)
                +    {
                +        // TODO: remove hardcoded string
                +        return "Hello, " + name + "!";
                +    }
                +
                +    public int Divide(int a, int b)
                +    {
                +        return a / b; // potential divide-by-zero
                +    }
                 }
                """),

            new(
                "/src/NewHelper.cs",
                ChangeType.Add,
                """
                public static class NewHelper
                {
                    public static bool IsNullOrEmpty(string? value) => string.IsNullOrEmpty(value);
                }
                """,
                """
                --- /dev/null
                +++ b/src/NewHelper.cs
                @@ -0,0 +1,4 @@
                +public static class NewHelper
                +{
                +    public static bool IsNullOrEmpty(string? value) => string.IsNullOrEmpty(value);
                +}
                """),
        };

        var pr = new PullRequest(
            organizationUrl,
            projectId,
            repositoryId,
            "stub-repository",
            pullRequestId,
            iterationId,
            "[STUB] Add greeting and helper utilities",
            "This is a fake PR used for local development. It contains intentional issues for the AI to find.",
            "feature/stub-branch",
            "main",
            changedFiles.AsReadOnly());

        return Task.FromResult(pr);
    }

    /// <inheritdoc />
    public async Task<ChangedFile?> FetchFileDiffAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        string filePath,
        int? compareToIterationId = null,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        var pr = await this.FetchAsync(
            organizationUrl,
            projectId,
            repositoryId,
            pullRequestId,
            iterationId,
            compareToIterationId,
            clientId,
            cancellationToken);

        return pr.ChangedFiles.FirstOrDefault(file =>
            string.Equals(file.Path, filePath, StringComparison.Ordinal)
            || string.Equals(file.OriginalPath, filePath, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<PrCommentThread>> FetchThreadsAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default)
    {
        var pr = await this.FetchAsync(organizationUrl, projectId, repositoryId, pullRequestId, 1, null, clientId, cancellationToken);
        return pr.ExistingThreads ?? [];
    }

    public async Task<PullRequest> FetchThreadContextAsync(
        string organizationUrl,
        string projectId,
        string repositoryId,
        int pullRequestId,
        int iterationId,
        Guid? clientId = null,
        CancellationToken cancellationToken = default,
        bool includeChangedFileManifest = false)
    {
        // Nothing is downloaded from a remote here, so the whole pull request is already the cheap answer, and
        // its changed files are their own manifest.
        return await this.FetchAsync(
            organizationUrl,
            projectId,
            repositoryId,
            pullRequestId,
            iterationId,
            null,
            clientId,
            cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message =
            "ADO_STUB_PR is enabled — returning a fake pull request for PR#{PrId}. No real Azure DevOps connection will be made.")]
    private static partial void LogStubFetch(ILogger logger, int prId);
}
