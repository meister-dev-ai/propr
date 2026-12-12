// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Azure.Core;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Security;
using MeisterDev.ProPR.Infrastructure.Features.Providers.Common;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.Work.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     The reads of linked work items, area paths and team field values go through the clients of the Azure DevOps SDK to a
///     handler that records each request and answers with the recorded shape of the Azure DevOps answer.
/// </summary>
public sealed class AdoPullRequestClassificationProviderTests
{
    private const string Organization = "https://dev.azure.com/acme";

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Guid _connectionId = Guid.NewGuid();
    private readonly string _repositoryId = Guid.NewGuid().ToString("D");
    private readonly List<Uri> _requests = [];
    private Func<Uri, HttpResponseMessage> _answer = _ => new HttpResponseMessage(HttpStatusCode.NotImplemented);

    [Fact]
    public async Task ReadLinkedWorkItemsAsync_ReadsTheWorkItemsOfThePullRequestOnce()
    {
        this._answer = _ => Json(new { count = 3, value = new[] { new { id = "101" }, new { id = "102" }, new { id = "101" } } });

        var ids = await this.CreateProvider().ReadLinkedWorkItemsAsync(this._clientId, this.Repository(), this.Context(), 42, CancellationToken.None);

        Assert.Equal(new[] { 101, 102 }, ids);
        Assert.EndsWith(
            $"/project/_apis/git/repositories/{this._repositoryId}/pullRequests/42/workitems",
            Assert.Single(this._requests).AbsolutePath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadWorkItemAreasAsync_AsksForTheAreaPathAndProject_AndLeavesOutOmittedWorkItems()
    {
        // With the error policy Omit, Azure DevOps answers null for a work item that no longer exists or that the
        // connection may not read.
        this._answer = _ => Json(
            new
            {
                count = 3,
                value = new object?[]
                {
                    new
                    {
                        id = 101, rev = 1, fields = new Dictionary<string, object> { ["System.AreaPath"] = @"Shop\Payments", ["System.TeamProject"] = "Shop" }
                    },
                    null,
                    new { id = 103, rev = 1, fields = new Dictionary<string, object> { ["System.TeamProject"] = "Shop" } },
                },
            });

        var areas = await this.CreateProvider().ReadWorkItemAreasAsync(
            this._clientId, this.Repository(), this.Context(), [101, 102, 103], CancellationToken.None);

        Assert.Equal(new PullRequestWorkItemArea(101, @"Shop\Payments", "Shop"), Assert.Single(areas));
        var request = Assert.Single(this._requests);
        Assert.EndsWith("/_apis/wit/workitems", request.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        var query = HttpUtility.ParseQueryString(request.Query);
        Assert.Equal("101,102,103", query["ids"]);
        Assert.Equal("System.AreaPath,System.TeamProject", query["fields"]);
        Assert.Equal("omit", query["errorPolicy"], ignoreCase: true);
    }

    [Fact]
    public async Task ReadWorkItemAreasAsync_RefusesMoreWorkItemsThanOneRead_WithoutARequest()
    {
        var ids = Enumerable.Range(1, PullRequestIndexAreaPaths.MaxWorkItemsPerRead + 1).ToList();

        await Assert.ThrowsAsync<ArgumentException>(() => this.CreateProvider().ReadWorkItemAreasAsync(
            this._clientId, this.Repository(), this.Context(), ids, CancellationToken.None));
        Assert.Empty(this._requests);
    }

    [Fact]
    public async Task ReadTeamsAsync_ReadsEveryPageOfTeams()
    {
        var payments = Guid.NewGuid();
        var web = Guid.NewGuid();
        var others = Enumerable.Range(0, AdoPullRequestClassificationProvider.TeamPageSize - 1).Select(_ => Guid.NewGuid()).ToList();
        this._answer = request => HttpUtility.ParseQueryString(request.Query)["$skip"] == "0"
            ? Json(new { count = 100, value = others.Select(id => new { id, name = $"Team {id:N}" }).Prepend(new { id = payments, name = "Payments" }) })
            : Json(new { count = 1, value = new[] { new { id = web, name = "Web" } } });

        var teams = await this.CreateProvider().ReadTeamsAsync(this._clientId, this.Repository(), this.Context(), "Shop", CancellationToken.None);

        Assert.Equal(others.Count + 2, teams.Count);
        Assert.Equal(new PullRequestIndexTeam(payments.ToString("D"), "Payments", "Shop"), teams[0]);
        Assert.Equal(new PullRequestIndexTeam(web.ToString("D"), "Web", "Shop"), teams[^1]);
        Assert.All(this._requests, request => Assert.EndsWith("/teams", request.AbsolutePath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "0", "100" }, this._requests.Select(request => HttpUtility.ParseQueryString(request.Query)["$skip"]));
        Assert.All(this._requests, request => Assert.Equal("100", HttpUtility.ParseQueryString(request.Query)["$top"]));
    }

    [Fact]
    public async Task ReadTeamFieldValuesAsync_ReadsTheAreaPathsOfATeam_WhenTheTeamFieldIsTheAreaPath()
    {
        var team = new PullRequestIndexTeam(Guid.NewGuid().ToString("D"), "Payments", "Shop");
        this._answer = _ => Json(
            new
            {
                field = new { referenceName = "System.AreaPath" },
                values = new[] { new { value = @"Shop\Payments\", includeChildren = true }, new { value = @"Shop\Refunds", includeChildren = false } },
            });

        var values = await this.CreateProvider().ReadTeamFieldValuesAsync(this._clientId, this.Repository(), this.Context(), team, CancellationToken.None);

        Assert.True(values.IsAreaPathField);
        Assert.Equal(new[] { new PullRequestTeamArea(team, @"Shop\Payments", true), new PullRequestTeamArea(team, @"Shop\Refunds", false) }, values.Areas);
        var request = Assert.Single(this._requests);
        Assert.Contains($"/{team.Id}/", request.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("/teamfieldvalues", request.AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadTeamFieldValuesAsync_DerivesNoAreaPath_WhenTheProjectUsesAnotherTeamField()
    {
        var team = new PullRequestIndexTeam(Guid.NewGuid().ToString("D"), "Payments", "Shop");
        this._answer = _ => Json(
            new
            {
                field = new { referenceName = "Custom.Squad" },
                values = new[] { new { value = @"Shop\Payments", includeChildren = false } },
            });

        var values = await this.CreateProvider().ReadTeamFieldValuesAsync(this._clientId, this.Repository(), this.Context(), team, CancellationToken.None);

        Assert.False(values.IsAreaPathField);
        Assert.Empty(values.Areas);
    }

    [Fact]
    public async Task AReadThatAzureDevOpsAnswersWithAnError_NamesWhatCouldNotBeRead()
    {
        this._answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("{\"message\":\"failure\"}", Encoding.UTF8, "application/json"),
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => this.CreateProvider().ReadWorkItemAreasAsync(
            this._clientId, this.Repository(), this.Context(), [101], CancellationToken.None));

        Assert.Equal("Azure DevOps could not read the area paths of the linked work items.", failure.Message);
    }

    [Fact]
    public async Task AReadThatAzureDevOpsRefuses_SurfacesAsADenialOfTheConnection()
    {
        this._answer = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var failure = await Assert.ThrowsAsync<ProviderAccessDeniedException>(() => this.CreateProvider().ReadTeamsAsync(
            this._clientId, this.Repository(), this.Context(), "Shop", CancellationToken.None));

        Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
        Assert.True(failure.ConnectionWide);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
    };

    private static ApiResourceLocation Location(string id, string area, string resource, string route) => new()
    {
        Id = new Guid(id),
        Area = area,
        ResourceName = resource,
        RouteTemplate = route,
        ResourceVersion = 1,
        MinVersion = new Version(1, 0),
        MaxVersion = new Version(8, 0),
        ReleasedVersion = new Version(7, 1),
    };

    private AdoPullRequestClassificationProvider CreateProvider() => new(
        this.SelectedConnection(), Substitute.For<IClientScmScopeRepository>(), new VssConnectionFactory(Substitute.For<TokenCredential>()))
    {
        ClientResolver = (_, _, type, _) => Task.FromResult(this.Client(type)),
    };

    // Builds a real client of the SDK whose requests pass the response handler of the overview connection, as on the real
    // connection, and reach the recording handler.
    private VssHttpClientBase Client(Type type)
    {
        var handler = new AdoOverviewResponseHandler
        {
            InnerHandler = new RespondingHandler(request =>
            {
                this._requests.Add(request.RequestUri!);
                return this._answer(request.RequestUri!);
            }),
        };
        var locations = new ApiResourceLocationCollection();
        VssHttpClientBase client;
        if (type == typeof(GitHttpClient))
        {
            locations.AddResourceLocation(
                Location(
                    "0a637fcc-5370-4ce8-b0e8-98091f5f9482", "git", "pullRequestWorkItems",
                    "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}/workitems"));
            client = new GitHttpClient(new Uri(Organization), handler, true);
        }
        else if (type == typeof(WorkItemTrackingHttpClient))
        {
            locations.AddResourceLocation(Location("72c7ddf8-2cdc-4f60-90cd-ab71c14a399b", "wit", "workItems", "{project}/_apis/wit/workItems/{id}"));
            client = new WorkItemTrackingHttpClient(new Uri(Organization), handler, true);
        }
        else if (type == typeof(TeamHttpClient))
        {
            locations.AddResourceLocation(Location("d30a3dd1-f8ba-442a-b86a-bd0c0c383e59", "core", "teams", "_apis/projects/{projectId}/teams/{teamId}"));
            client = new TeamHttpClient(new Uri(Organization), handler, true);
        }
        else
        {
            locations.AddResourceLocation(
                Location("07ced576-58ed-49e6-9c1e-5cb53ab8bf2a", "work", "teamfieldvalues", "{project}/{team}/_apis/work/teamsettings/teamfieldvalues"));
            client = new WorkHttpClient(new Uri(Organization), handler, true);
        }

        client.SetResourceLocations(locations);
        return client;
    }

    private IClientScmConnectionRepository SelectedConnection()
    {
        var connections = Substitute.For<IClientScmConnectionRepository>();
        connections.GetOperationalConnectionByIdAsync(this._clientId, this._connectionId, Arg.Any<CancellationToken>())
            .Returns(
                new ClientScmConnectionCredentialDto(
                    this._connectionId, this._clientId, ScmProvider.AzureDevOps,
                    Organization, ScmAuthenticationKind.PersonalAccessToken, "Selected", "selected-fixture", true));
        return connections;
    }

    private ReviewDiscoveryContext Context() => new(this._connectionId, Organization);

    private RepositoryRef Repository() => new(new ProviderHostRef(ScmProvider.AzureDevOps, Organization), this._repositoryId, "project", "project");

    private sealed class RespondingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
