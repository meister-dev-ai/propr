// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Reviewing.Workspace;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;

internal sealed class GitHubReviewWorkspaceRemoteResolver(GitHubConnectionVerifier connectionVerifier) : IProviderReviewWorkspaceRemoteResolver
{
    public ScmProvider Provider => ScmProvider.GitHub;

    public async Task<ReviewWorkspaceRemoteRef> ResolveAsync(ReviewRepositoryWorkspaceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var context = await connectionVerifier.VerifyAsync(request.ClientId, request.Repository.Host, ct);
        var repositoryPath = BuildRepositoryPath(request.Repository);
        var remoteUrl = $"{request.Repository.Host.HostBaseUrl.TrimEnd('/')}/{repositoryPath}.git";

        return new ReviewWorkspaceRemoteRef(
            ScmProvider.GitHub,
            remoteUrl,
            BuildFetchRefSpecs(request.PullRequestNumber, request.SourceBranch, request.TargetBranch),
            $"github:{request.Repository.Host.HostBaseUrl}:{repositoryPath}",
            $"github:{context.Connection.Id:D}:{context.Connection.AuthenticationKind}",
            true,
            request.Repository.OwnerOrNamespace,
            $"AUTHORIZATION: Basic {BuildBasicCredentials(await context.GetAccessTokenAsync(ct))}");
    }

    // The Git endpoint of GitHub takes a token as the password of Basic authentication and refuses an installation
    // token in a Bearer header with "invalid credentials", for public repositories as well. GitHub documents the user
    // name x-access-token for installation tokens, and a personal access token is accepted with any user name.
    private static string BuildBasicCredentials(string token)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"x-access-token:{token}"));
    }

    private static IReadOnlyList<string> BuildFetchRefSpecs(int pullRequestNumber, string sourceBranch, string targetBranch)
    {
        var refSpecs = new List<string>
        {
            $"+refs/pull/{pullRequestNumber}/head:refs/remotes/review/pr/{pullRequestNumber}/head",
        };

        AddBranchRef(refSpecs, sourceBranch);
        AddBranchRef(refSpecs, targetBranch);
        return refSpecs.AsReadOnly();
    }

    private static void AddBranchRef(ICollection<string> refSpecs, string branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return;
        }

        var normalized = branch.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
            ? branch["refs/heads/".Length..]
            : branch.Trim();
        refSpecs.Add($"+refs/heads/{normalized}:refs/remotes/origin/{normalized}");
    }

    private static string BuildRepositoryPath(RepositoryRef repository)
    {
        if (!string.IsNullOrWhiteSpace(repository.ProjectPath) && repository.ProjectPath.Contains('/'))
        {
            return repository.ProjectPath.Trim();
        }

        var repositoryName = repository.ProjectPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(repositoryName))
        {
            repositoryName = repository.ExternalRepositoryId;
        }

        return $"{repository.OwnerOrNamespace}/{repositoryName}";
    }
}
