// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using Azure.Core;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>Azure DevOps Services behind the Git client of Microsoft.</summary>
/// <remarks>
///     <para>
///         The writer works with the client library, which turns the answers of the service into exceptions and sends some requests
///         again. The platform therefore answers below the real client, with the handlers that the product puts in front of the
///         network: the handlers of the product's connection, the repetition of failed requests with the count of this connection,
///         and the credentials. Only the pause between two attempts is zero.
///     </para>
///     <para>
///         The accounts of the connection and of the token come from the two replaceable methods of the writer, because the client
///         library reads them from several services of the organization.
///     </para>
/// </remarks>
internal sealed class AzureDevOpsPlatform : ScriptedPlatform
{
    private const string OrganizationUrl = "https://dev.azure.com/fabrikam";
    private const string PullRequestRoute = "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}";

    // The client library addresses an operation by the id of its resource, and the service gives the address for the id.
    private static readonly IReadOnlyDictionary<string, string> Routes = new Dictionary<string, string>
    {
        ["9946fd70-0d40-406e-b686-b4744cbbcc37"] = PullRequestRoute,
        ["ab6e2e5d-a0b7-4153-b64a-a4efe0d49449"] = PullRequestRoute + "/threads/{threadId}",
        ["965a3ec7-5ed8-455a-bdcb-835a5ea7fe7b"] = PullRequestRoute + "/threads/{threadId}/comments/{commentId}",
        ["4b6702c7-aa35-4b89-9c96-b9abf6d3e540"] = PullRequestRoute + "/reviewers/{reviewerId}",
        ["4216bdcf-b6b1-4d59-8b82-c34cc183fc8b"] = PullRequestRoute + "/iterations/{iterationId}/changes",
    };

    private static readonly Guid PersonalIdentity = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid ConnectionIdentity = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly VssConnectionFactory _connections = new(Substitute.For<TokenCredential>());

    /// <inheritdoc />
    public override PullRequestViewTarget Target { get; } = new(
        Guid.NewGuid(), Guid.NewGuid(), ScmProvider.AzureDevOps, "https://dev.azure.com", OrganizationUrl + "/", "project", "repository", 7);

    /// <summary>The pull request that a read returns, as the JSON document of the service.</summary>
    public string PullRequest { get; set; } = "{}";

    public IPullRequestCommentWriter CreateCommentWriter() =>
        new AdoPullRequestCommentWriter(this._connections, Substitute.For<IClientScmConnectionRepository>(), Substitute.For<IClientScmScopeRepository>())
        {
            ConnectionIdentityResolver = this.ReadConnectionIdentityAsync,
            PersonalSessionResolver = this.OpenPersonalSessionAsync,
        };

    public IPullRequestActionWriter CreateActionWriter() =>
        new AdoPullRequestActionWriter(this._connections, Substitute.For<IClientScmConnectionRepository>(), Substitute.For<IClientScmScopeRepository>())
        {
            ConnectionIdentityResolver = this.ReadConnectionIdentityAsync,
            PersonalSessionResolver = this.OpenPersonalSessionAsync,
            CompletionPollDelay = TimeSpan.Zero,
        };

    /// <summary>An answer with a JSON document of the service.</summary>
    /// <param name="json">The document.</param>
    /// <param name="status">The HTTP status.</param>
    public static HttpResponseMessage Document(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <inheritdoc />
    /// <remarks>The service names the kind of an error in the type of the JSON document and describes it in the message.</remarks>
    public override HttpResponseMessage Refuse(PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.RefusedToken => RefusedCredential(),
        PlatformAnswer.MissingPermission => ServiceError(
            HttpStatusCode.Forbidden,
            "GitNeedsPermissionException",
            "TF401027: You need the Git 'PullRequestContribute' permission to perform this action. Details: identity 'alice', scope 'repository'."),
        PlatformAnswer.MissingObject => ServiceError(
            HttpStatusCode.NotFound, "GitPullRequestNotFoundException", "TF401180: The requested pull request was not found."),
        PlatformAnswer.RefusedRequest => ServiceError(HttpStatusCode.BadRequest, "InvalidArgumentValueException", "A value of the request is not valid."),
        PlatformAnswer.RateLimit => WithRetryAfter(
            ServiceError(
                HttpStatusCode.TooManyRequests,
                "RequestBlockedException",
                "TF400733: The request has been canceled: Request was blocked due to exceeding usage of resource 'Concurrency' in namespace 'User'.")),
        PlatformAnswer.InternalFailure => ServiceError(HttpStatusCode.InternalServerError, "SystemException", "An internal error occurred."),
        _ => base.Refuse(answer),
    };

    /// <inheritdoc />
    protected override (string Key, string? ProviderId) ThreadIds(PullRequestViewThreadKind kind) => ("11", "11");

    /// <inheritdoc />
    protected override bool IsAccountCheck(HttpRequestMessage request) => false;

    /// <inheritdoc />
    protected override HttpResponseMessage AnswerRead(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("/iterations/3/changes", StringComparison.Ordinal)
            ? Json(new { changeEntries = new[] { new { changeTrackingId = 5, changeId = 1, changeType = "edit", item = new { path = "/" + ChangedFile } } } })
            : Document(this.PullRequest);

    private static HttpResponseMessage ServiceError(HttpStatusCode status, string type, string message) =>
        Json(
            new Dictionary<string, object?> { ["$id"] = "1", ["innerException"] = null, ["message"] = message, ["typeKey"] = type, ["errorCode"] = 0 }, status);

    private static HttpResponseMessage RefusedCredential()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(string.Empty) };
        response.Headers.WwwAuthenticate.ParseAdd("Basic realm=\"https://dev.azure.com/\"");
        return response;
    }

    private Task<Guid?> ReadConnectionIdentityAsync(PullRequestViewTarget target, CancellationToken ct) =>
        this.Answer == PlatformAnswer.ConnectionRefused
            ? throw new VssUnauthorizedException("The service refused the credential of the connection.")
            : Task.FromResult<Guid?>(ConnectionIdentity);

    private Task<AdoPullRequestCommentWriter.PersonalSession> OpenPersonalSessionAsync(string organizationUrl, string token, CancellationToken ct) =>
        this.Answer switch
        {
            PlatformAnswer.TokenRefusedAtCheck => throw new VssUnauthorizedException("The service refused the personal token."),
            PlatformAnswer.RateLimitAtCheck => throw new VssServiceResponseException(HttpStatusCode.TooManyRequests, "Too many requests", null),
            PlatformAnswer.FailureAtCheck => throw new VssServiceResponseException(HttpStatusCode.ServiceUnavailable, "Service Unavailable", null),
            _ => Task.FromResult(
                new AdoPullRequestCommentWriter.PersonalSession(
                    this.CreateGitClient(organizationUrl, token),
                    this.Answer == PlatformAnswer.SameAccount ? ConnectionIdentity : PersonalIdentity,
                    null)),
        };

    private GitHttpClient CreateGitClient(string organizationUrl, string token)
    {
        using var connection = this._connections.CreateUncachedPersonalAccessTokenConnection(organizationUrl, token);
        var repetition = new VssHttpRetryOptions
        {
            MaxRetries = connection.Settings.MaxRetryRequest,
            MinBackoff = TimeSpan.Zero,
            BackoffCoefficient = TimeSpan.Zero,
        };

        // A handler belongs to one pipeline, so the client gets its own instances of the handlers of the connection.
        var handlers = connection.DelegatingHandlers.Select(handler => (DelegatingHandler)Activator.CreateInstance(handler.GetType())!);
        var pipeline = HttpClientFactory.CreatePipeline(
            new VssHttpMessageHandler(new VssBasicCredential(string.Empty, token), connection.Settings, this),
            [.. handlers, new VssHttpRetryMessageHandler(repetition)]);
        var locations = new ApiResourceLocationCollection();
        foreach (var (id, route) in Routes)
        {
            locations.AddResourceLocation(
                new()
                {
                    Id = Guid.Parse(id),
                    Area = "git",
                    ResourceName = id,
                    RouteTemplate = route,
                    ResourceVersion = 1,
                    MinVersion = new Version(1, 0),
                    MaxVersion = new Version(8, 0),
                    ReleasedVersion = new Version(7, 1),
                });
        }

        var client = new GitHttpClient(new Uri(organizationUrl), pipeline, false);
        client.SetResourceLocations(locations);
        return client;
    }
}
