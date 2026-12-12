// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using MeisterDev.ProPR.Application.Features.PullRequestView;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Reviewing;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.AzureDevOps;

/// <summary>
///     The Azure DevOps action writer abandons and reactivates a pull request through its status, publishes it and marks it
///     as a draft through <c>isDraft</c>, and reads the answers that a real organization returned.
/// </summary>
public sealed class AdoPullRequestStateWriterTests
{
    private const string OrganizationUrl = "https://dev.azure.com/fabrikam";

    private static readonly Guid AliceIdentity = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid ServiceIdentity = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly RecordingHandler _handler = new();

    [Fact]
    public async Task AnAbandonmentSendsTheStatusAbandoned_AndTheRecordedAnswerConfirmsIt()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedStateChanges.Abandoned));

        await this.CreateWriter().CloseAsync(Target(), new ProviderWriteCredential("alice-pat"), default);

        var (method, path, body) = Assert.Single(this._handler.Requests);
        Assert.Equal("PATCH", method);
        Assert.EndsWith("/project/_apis/git/repositories/repository/pullRequests/7", path, StringComparison.OrdinalIgnoreCase);
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal("abandoned", sent.RootElement.GetProperty("status").GetString());
        Assert.False(sent.RootElement.TryGetProperty("completionOptions", out _));
    }

    [Fact]
    public async Task AReactivationSendsTheStatusActive_AndTheRecordedAnswerWithAQueuedMergeConfirmsIt()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedStateChanges.Reactivated));

        await this.CreateWriter().ReopenAsync(Target(), new ProviderWriteCredential("alice-pat"), default);

        using var sent = JsonDocument.Parse(Assert.Single(this._handler.Requests).Body!);
        Assert.Equal("active", sent.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnAnswerWithTheStatusCompleted_IsAStateChange()
    {
        this._handler.Answers.Enqueue(
            (HttpStatusCode.OK, AdoRecordedStateChanges.Abandoned.Replace("\"status\": \"abandoned\"", "\"status\": \"completed\"", StringComparison.Ordinal)));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().CloseAsync(
            Target(), new ProviderWriteCredential("alice-pat"), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Azure DevOps reports the pull request as completed.", failure.Message);
    }

    [Fact]
    public async Task AnAnswerThatStaysActiveAfterTheAbandonment_IsAStateChange()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedStateChanges.Reactivated));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().CloseAsync(
            Target(), new ProviderWriteCredential("alice-pat"), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Azure DevOps reports the pull request as active after the request to abandon the pull request.", failure.Message);
    }

    [Fact]
    public async Task AnAnswerWithoutAStatus_IsUnconfirmed()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, """{"pullRequestId": 7}"""));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().ReopenAsync(
            Target(), new ProviderWriteCredential("alice-pat"), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
    }

    // The client library reports the recorded type GitNeedsPermissionException without the HTTP status.
    [Fact]
    public async Task ARefusedStatus_IsAMissingPermissionWithTheAdviceForTheStatus()
    {
        this._handler.Answers.Enqueue(
            (
                HttpStatusCode.Forbidden,
                """{"$id":"1","innerException":null,"message":"TF401027: You need the Git 'PullRequestContribute' permission to perform this action.","typeName":"Microsoft.TeamFoundation.Git.Server.GitNeedsPermissionException, Microsoft.TeamFoundation.Git.Server","typeKey":"GitNeedsPermissionException","errorCode":0,"eventId":3000}"""));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().CloseAsync(
            Target(), new ProviderWriteCredential("alice-pat"), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.StartsWith(
            "Azure DevOps refused to abandon the pull request with your token. Abandoning and reactivating need", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenOfTheConnectionsIdentity_IsRefusedBeforeTheStatusChange()
    {
        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter(ServiceIdentity).ReopenAsync(
            Target(), new ProviderWriteCredential("alice-pat"), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.Empty(this._handler.Requests);
    }

    [Fact]
    public async Task AConversionToADraftSendsIsDraftTrue_AndTheRecordedAnswerConfirmsIt_WithItsTitle()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedDraftChanges.Drafted));

        var answered = await this.CreateWriter().SetDraftAsync(
            Target(), new ProviderWriteCredential("alice-pat"), new PullRequestDraftWrite(true, "Title", null), default);

        Assert.Equal("ProPR recorded check 20261207032955 a", answered);

        var (method, path, body) = Assert.Single(this._handler.Requests);
        Assert.Equal("PATCH", method);
        Assert.EndsWith("/project/_apis/git/repositories/repository/pullRequests/7", path, StringComparison.OrdinalIgnoreCase);
        using var sent = JsonDocument.Parse(body!);
        Assert.True(sent.RootElement.GetProperty("isDraft").GetBoolean());
        Assert.False(sent.RootElement.TryGetProperty("status", out _));
        Assert.False(sent.RootElement.TryGetProperty("title", out _));
    }

    [Fact]
    public async Task APublicationSendsIsDraftFalse_AndTheRecordedAnswerConfirmsIt()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedDraftChanges.Published));

        await this.CreateWriter().SetDraftAsync(Target(), new ProviderWriteCredential("alice-pat"), new PullRequestDraftWrite(false, "Title", null), default);

        using var sent = JsonDocument.Parse(Assert.Single(this._handler.Requests).Body!);
        Assert.False(sent.RootElement.GetProperty("isDraft").GetBoolean());
    }

    [Fact]
    public async Task AnAnswerThatStaysADraftAfterThePublication_IsUnconfirmed()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedDraftChanges.Drafted));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().SetDraftAsync(
            Target(), new ProviderWriteCredential("alice-pat"), new PullRequestDraftWrite(false, "Title", null), default));

        Assert.Equal(PullRequestWriteFailure.Unconfirmed, failure.Failure);
        Assert.Equal("Azure DevOps did not confirm that it would publish the pull request.", failure.Message);
    }

    [Fact]
    public async Task AnAnswerOfAnAbandonedPullRequestToTheConversion_IsAStateChange()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedStateChanges.Abandoned));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().SetDraftAsync(
            Target(), new ProviderWriteCredential("alice-pat"), new PullRequestDraftWrite(true, "Title", null), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Equal("Azure DevOps reports the pull request as abandoned.", failure.Message);
    }

    [Fact]
    public async Task ARefusedConversion_IsAMissingPermissionWithTheAdviceForTheDraftState()
    {
        this._handler.Answers.Enqueue(
            (
                HttpStatusCode.Forbidden,
                """{"$id":"1","innerException":null,"message":"TF401027: You need the Git 'PullRequestContribute' permission to perform this action.","typeName":"Microsoft.TeamFoundation.Git.Server.GitNeedsPermissionException, Microsoft.TeamFoundation.Git.Server","typeKey":"GitNeedsPermissionException","errorCode":0,"eventId":3000}"""));

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => this.CreateWriter().SetDraftAsync(
            Target(), new ProviderWriteCredential("alice-pat"), new PullRequestDraftWrite(true, "Title", null), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.StartsWith(
            "Azure DevOps refused to mark the pull request as a draft with your token. Publishing and marking as draft need", failure.Message,
            StringComparison.Ordinal);
    }

    private static PullRequestViewTarget Target() =>
        new(Guid.NewGuid(), Guid.NewGuid(), ScmProvider.AzureDevOps, "https://dev.azure.com", OrganizationUrl + "/", "project", "repository", 7);

    private AdoPullRequestActionWriter CreateWriter(Guid? personalIdentity = null)
    {
        var locations = new ApiResourceLocationCollection();
        locations.AddResourceLocation(
            new()
            {
                Id = new Guid("9946fd70-0d40-406e-b686-b4744cbbcc37"), Area = "git", ResourceName = "pullRequests",
                RouteTemplate = "{project}/_apis/git/repositories/{repositoryId}/pullRequests/{pullRequestId}",
                ResourceVersion = 1, MinVersion = new Version(1, 0), MaxVersion = new Version(8, 0), ReleasedVersion = new Version(7, 1),
            });
        var client = new GitHttpClient(new Uri(OrganizationUrl), this._handler, true);
        client.SetResourceLocations(locations);
        return new AdoPullRequestActionWriter(
            new VssConnectionFactory(Substitute.For<TokenCredential>()),
            Substitute.For<IClientScmConnectionRepository>(),
            Substitute.For<IClientScmScopeRepository>())
        {
            ConnectionIdentityResolver = (_, _) => Task.FromResult<Guid?>(ServiceIdentity),
            PersonalSessionResolver = (_, _, _) =>
                Task.FromResult(new AdoPullRequestCommentWriter.PersonalSession(client, personalIdentity ?? AliceIdentity, null)),
        };
    }

    // Answers the requests in order with recorded answers and keeps the method, the path and the body of each request.
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Queue<(HttpStatusCode Status, string Body)> Answers { get; } = new();

        public List<(string Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            var (status, answer) = this.Answers.Dequeue();
            return new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
