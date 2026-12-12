// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Discovery;

/// <summary>Checks a personal access token against an Azure DevOps organization.</summary>
/// <remarks>
///     An Azure DevOps scope is the address of an organization, for example <c>https://dev.azure.com/acme</c>. The
///     probe lists the projects of the organization with the token and the repositories of each project. The
///     connection is created for one check and disposed afterwards, so the token does not stay in memory.
/// </remarks>
internal sealed class AdoPersonalTokenProbe(VssConnectionFactory connectionFactory) : IPersonalScmTokenProbe
{
    private const int ProjectPageSize = 500;

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public async Task<PersonalScmTokenCheck> CheckAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct)
    {
        var organizationUrl = scopePath.Trim().TrimEnd('/');
        if (!Uri.TryCreate(organizationUrl, UriKind.Absolute, out var organization) ||
            !string.Equals(
                new ProviderHostRef(ScmProvider.AzureDevOps, organizationUrl).HostBaseUrl,
                host.HostBaseUrl,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The organization does not belong to the host.");
        }

        try
        {
            return await this.ReadAsync(organization, token, ct).ConfigureAwait(false);
        }
        catch (VssException ex)
        {
            // Azure DevOps reports a refused token or an unknown organization as its own exception types. The caller
            // reports a refused token from an InvalidOperationException, as it does for the other providers.
            throw new InvalidOperationException($"Azure DevOps refused the request: {ex.Message}", ex);
        }
    }

    /// <summary>Reads every page of the project list, following the continuation token of each page.</summary>
    /// <param name="readPage">Reads the page that starts at the given continuation token, or the first page for null.</param>
    /// <param name="ct">Cancellation token, checked before each page.</param>
    /// <exception cref="InvalidOperationException">Azure DevOps returned a continuation token a second time.</exception>
    internal static async Task<IReadOnlyList<TeamProjectReference>> ReadAllProjectsAsync(
        Func<string?, Task<IPagedList<TeamProjectReference>>> readPage, CancellationToken ct)
    {
        var projects = new List<TeamProjectReference>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? continuationToken = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await readPage(continuationToken).ConfigureAwait(false);
            projects.AddRange(page);
            continuationToken = string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken;

            // A token that comes back a second time would repeat the same pages without end.
            if (continuationToken is not null && !seenTokens.Add(continuationToken))
            {
                throw new InvalidOperationException("Azure DevOps returned the same continuation token twice while listing the projects.");
            }
        } while (continuationToken is not null);

        return projects;
    }

    private async Task<PersonalScmTokenCheck> ReadAsync(Uri organization, string token, CancellationToken ct)
    {
        using var connection = connectionFactory.CreateUncachedPersonalAccessTokenConnection(organization.ToString().TrimEnd('/'), token);

        var projectClient = await connection.GetClientAsync<ProjectHttpClient>(ct).ConfigureAwait(false);
        // GetProjects takes no cancellation token. The check stops waiting for a page when the caller cancels, and the
        // disposal of the connection ends the request.
        var projects = await ReadAllProjectsAsync(
                continuationToken => projectClient.GetProjects(top: ProjectPageSize, continuationToken: continuationToken).WaitAsync(ct),
                ct)
            .ConfigureAwait(false);
        var gitClient = await connection.GetClientAsync<GitHttpClient>(ct).ConfigureAwait(false);

        var repositories = new List<PersonalScmRepository>();
        foreach (var project in projects)
        {
            var projectRepositories = await gitClient
                .GetRepositoriesAsync(project.Id, includeHidden: false, cancellationToken: ct)
                .ConfigureAwait(false);
            repositories.AddRange(
                projectRepositories
                    .Where(repository => repository.IsDisabled != true)
                    .Select(repository => new PersonalScmRepository(
                        repository.Id.ToString("D"),
                        $"{project.Name}/{repository.Name}",
                        repository.Name)));
        }

        var identity = connection.AuthorizedIdentity;
        var account = identity?.Properties is { } properties && properties.TryGetValue("Account", out string? value) &&
                      !string.IsNullOrWhiteSpace(value)
            ? value
            : identity?.DisplayName;
        if (string.IsNullOrWhiteSpace(account))
        {
            throw new InvalidOperationException("Azure DevOps did not report the account of the token.");
        }

        return new PersonalScmTokenCheck(account.Trim(), repositories);
    }
}
