// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Reviewing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Tests.Features.Providers.Conformance;

/// <summary>GitHub with its REST API and its GraphQL API.</summary>
internal sealed class GitHubPlatform : ScriptedPlatform
{
    private const string ClientName = "GitHubProvider";

    /// <inheritdoc />
    public override PullRequestViewTarget Target { get; } =
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.GitHub, "https://github.com", "https://github.com", "acme", "55", 7);

    public IPullRequestCommentWriter CreateCommentWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new GitHubPullRequestCommentWriter(new GitHubConnectionVerifier(this.CreateConnections(), clients), clients);
    }

    public IPullRequestActionWriter CreateActionWriter()
    {
        var clients = this.CreateClients(ClientName);
        return new GitHubPullRequestActionWriter(new GitHubConnectionVerifier(this.CreateConnections(), clients), clients);
    }

    /// <summary>The successful answer to a mutation.</summary>
    /// <param name="mutation">The name of the mutation.</param>
    /// <param name="payload">The payload, or null when the answer does not show the change.</param>
    public static HttpResponseMessage Mutated(string mutation, object? payload) =>
        Json(new { data = new Dictionary<string, object?> { [mutation] = payload } });

    /// <inheritdoc />
    /// <remarks>GitHub answers an exhausted limit of its REST API with 403 and names the time of the reset.</remarks>
    public override HttpResponseMessage Refuse(PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.RefusedToken => Error(HttpStatusCode.Unauthorized, "Bad credentials"),
        PlatformAnswer.MissingPermission => Error(HttpStatusCode.Forbidden, "Resource not accessible by personal access token"),
        PlatformAnswer.RateLimit => WithExhaustedLimit(Error(HttpStatusCode.Forbidden, "API rate limit exceeded for user ID 1.")),
        _ => base.Refuse(answer),
    };

    /// <summary>The answer of the GraphQL API to a mutation that it does not carry out.</summary>
    /// <remarks>
    ///     GitHub reports these refusals with HTTP 200 and an error with a type, also an exhausted limit. A refused token and a
    ///     server failure have the same HTTP status as in the REST API.
    /// </remarks>
    /// <param name="answer">The refusal or the failure.</param>
    public HttpResponseMessage RefuseMutation(PlatformAnswer answer) => answer switch
    {
        PlatformAnswer.MissingPermission => MutationError("FORBIDDEN", "Resource not accessible by personal access token"),
        PlatformAnswer.MissingObject => MutationError("NOT_FOUND", "Could not resolve to a node with the global id of 'PRRT_kwDOabc'."),
        PlatformAnswer.RefusedRequest => MutationError("UNPROCESSABLE", "The request could not be processed."),
        PlatformAnswer.RateLimit => WithExhaustedLimit(MutationError("RATE_LIMITED", "API rate limit exceeded for user ID 1.")),
        _ => this.Refuse(answer),
    };

    /// <inheritdoc />
    protected override (string Key, string? ProviderId) ThreadIds(PullRequestViewThreadKind kind) => kind switch
    {
        PullRequestViewThreadKind.File => ("PRRT_kwDOabc", "PRRT_kwDOabc"),
        PullRequestViewThreadKind.ReviewSummary => ("review-" + ExistingCommentId, null),
        _ => ("comment-" + ExistingCommentId, ExistingCommentId),
    };

    /// <inheritdoc />
    protected override HttpResponseMessage AnswerRead(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath == "/repositories/55" ? Json(new { id = 55, full_name = "acme/shop" }) : this.Refuse(PlatformAnswer.MissingObject);

    private static HttpResponseMessage MutationError(string type, string message) =>
        Json(new { data = (object?)null, errors = new[] { new { type, message } } });
}
