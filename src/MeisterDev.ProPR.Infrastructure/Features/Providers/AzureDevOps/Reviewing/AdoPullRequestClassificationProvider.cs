// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Globalization;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.Core.WebApi.Types;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.Work.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;

/// <summary>
///     Reads the work items linked to an Azure DevOps pull request, the area paths of these work items and the team field
///     values of the teams of a project, for the area path and team filters of the pull request list.
/// </summary>
/// <remarks>
///     The connection needs read access to work items and to the teams of the project, besides read access to code. A
///     connection without it fails these reads, and the list shows the failure on the client.
/// </remarks>
internal sealed class AdoPullRequestClassificationProvider(
    IClientScmConnectionRepository connectionRepository,
    IClientScmScopeRepository scopeRepository,
    VssConnectionFactory connectionFactory) : IPullRequestClassificationProvider
{
    private const string AreaPathField = "System.AreaPath";
    private const string ProjectField = "System.TeamProject";

    /// <summary>The number of teams one request asks Azure DevOps for.</summary>
    internal const int TeamPageSize = 100;

    private const int MaxTeamPages = 50;

    /// <summary>Replaces the connection factory in tests; receives the organization URL and the credentials of the connection.</summary>
    internal Func<string, AdoConnectionCredentials, Type, CancellationToken, Task<VssHttpClientBase>>? ClientResolver { get; set; }

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public async Task<IReadOnlyList<int>> ReadLinkedWorkItemsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        int number,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        EnsureAzureDevOps(repository.Host);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        try
        {
            var gitClient = await this.ResolveClientAsync<GitHttpClient>(organizationUrl, credentials, ct).ConfigureAwait(false);
            return await AdoLinkedItemProvider.ReadLinkedWorkItemIdsAsync(gitClient, ResolveProjectId(repository), repository.ExternalRepositoryId, number, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "Azure DevOps could not list the work items linked to the pull request.");
        }
    }

    public async Task<IReadOnlyList<PullRequestWorkItemArea>> ReadWorkItemAreasAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        IReadOnlyList<int> workItemIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(workItemIds);
        EnsureAzureDevOps(repository.Host);
        if (workItemIds.Count == 0)
        {
            return [];
        }

        if (workItemIds.Count > PullRequestIndexAreaPaths.MaxWorkItemsPerRead)
        {
            throw new ArgumentException($"At most {PullRequestIndexAreaPaths.MaxWorkItemsPerRead} work items are read at once.", nameof(workItemIds));
        }

        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        try
        {
            var workItemClient = await this.ResolveClientAsync<WorkItemTrackingHttpClient>(organizationUrl, credentials, ct).ConfigureAwait(false);

            // A work item that no longer exists or that the connection may not read is left out of the answer.
            var workItems = await workItemClient.GetWorkItemsAsync(
                    workItemIds,
                    fields: [AreaPathField, ProjectField],
                    errorPolicy: WorkItemErrorPolicy.Omit,
                    cancellationToken: ct)
                .ConfigureAwait(false);
            return (workItems ?? [])
                .Where(workItem => workItem?.Id is not null)
                .Select(workItem => (Id: workItem.Id!.Value, Area: Field(workItem, AreaPathField), Project: Field(workItem, ProjectField)))
                .Where(item => item.Area is not null && item.Project is not null)
                .Select(item => new PullRequestWorkItemArea(item.Id, item.Area!, item.Project!))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, "Azure DevOps could not read the area paths of the linked work items.");
        }
    }

    public async Task<IReadOnlyList<PullRequestIndexTeam>> ReadTeamsAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        string project,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        EnsureAzureDevOps(repository.Host);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        try
        {
            var teamClient = await this.ResolveClientAsync<TeamHttpClient>(organizationUrl, credentials, ct).ConfigureAwait(false);
            var teams = new List<WebApiTeam>();
            for (var page = 0; page < MaxTeamPages; page++)
            {
                var read = await teamClient.GetTeamsAsync(project, mine: null, top: TeamPageSize, skip: page * TeamPageSize, cancellationToken: ct)
                    .ConfigureAwait(false) ?? [];
                teams.AddRange(read.Where(team => team.Id != Guid.Empty && !teams.Any(known => known.Id == team.Id)));
                if (read.Count < TeamPageSize)
                {
                    break;
                }
            }

            return teams.Select(team => new PullRequestIndexTeam(team.Id.ToString("D"), team.Name ?? team.Id.ToString("D"), project)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, $"Azure DevOps could not read the teams of the project {project}.");
        }
    }

    public async Task<PullRequestTeamFieldValues> ReadTeamFieldValuesAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        PullRequestIndexTeam team,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(team);
        if (!Guid.TryParse(team.Id, out var teamId))
        {
            throw new ArgumentException("An Azure DevOps team is named by its identifier.", nameof(team));
        }

        EnsureAzureDevOps(repository.Host);
        var (organizationUrl, credentials) = await this.ResolveConnectionAsync(clientId, repository, context, ct).ConfigureAwait(false);
        try
        {
            var workClient = await this.ResolveClientAsync<WorkHttpClient>(organizationUrl, credentials, ct).ConfigureAwait(false);
            var values = await workClient.GetTeamFieldValuesAsync(new TeamContext(team.Project) { TeamId = teamId }, cancellationToken: ct)
                .ConfigureAwait(false);

            // A project can make another field its team field. Its values then name no area path, so a value that equals
            // an area path by chance assigns no team.
            if (!string.Equals(values?.Field?.ReferenceName, AreaPathField, StringComparison.OrdinalIgnoreCase))
            {
                return new PullRequestTeamFieldValues(false, []);
            }

            return new PullRequestTeamFieldValues(
                true,
                (values!.Values ?? [])
                .Where(value => !string.IsNullOrWhiteSpace(value.Value))
                .Select(value => new PullRequestTeamArea(team, value.Value.TrimEnd(PullRequestIndexAreaPaths.Separator), value.IncludeChildren))
                .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw MapFailure(ex, $"Azure DevOps could not read the team field values of the team {team.Name} in the project {team.Project}.");
        }
    }

    private Task<(string OrganizationUrl, AdoConnectionCredentials Credentials)> ResolveConnectionAsync(
        Guid clientId,
        RepositoryRef repository,
        ReviewDiscoveryContext context,
        CancellationToken ct) =>
        AdoSelectedConnection.ResolveAsync(connectionRepository, scopeRepository, clientId, repository.Host, context, ct);

    private async Task<TClient> ResolveClientAsync<TClient>(string organizationUrl, AdoConnectionCredentials credentials, CancellationToken ct)
        where TClient : VssHttpClientBase
    {
        if (this.ClientResolver is { } resolver)
        {
            return (TClient)await resolver(organizationUrl, credentials, typeof(TClient), ct).ConfigureAwait(false);
        }

        var connection = await connectionFactory.GetOverviewConnectionAsync(organizationUrl, credentials, ct).ConfigureAwait(false);
        return await connection.GetClientAsync<TClient>(ct).ConfigureAwait(false);
    }

    private static string? Field(WorkItem workItem, string name) =>
        workItem.Fields is not null && workItem.Fields.TryGetValue(name, out var value) &&
        Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text
            ? text
            : null;

    private static Exception MapFailure(Exception exception, string message)
    {
        if (AdoReadFailures.IsThrottled(exception))
        {
            return new ProviderThrottledException(ProviderThrottleSignal.RetryAfter(exception));
        }

        if (AdoReadFailures.DeniedStatus(exception) is { } status)
        {
            return AdoReadFailures.Denial(status, AdoReadFailures.IsConnectionDenied(exception));
        }

        return new InvalidOperationException(message, exception);
    }
}
