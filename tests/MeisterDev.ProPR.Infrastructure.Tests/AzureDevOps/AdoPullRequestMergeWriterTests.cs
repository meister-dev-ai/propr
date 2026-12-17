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
///     The Azure DevOps action writer completes a pull request with the head commit that the user saw and the completion
///     options, and reads the answers that a real organization returned: a queued completion that completes within
///     seconds, the refusal of a stale head and the refusal of a draft.
/// </summary>
public sealed class AdoPullRequestMergeWriterTests
{
    private const string OrganizationUrl = "https://dev.azure.com/fabrikam";
    private const string Head = "1aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static readonly Guid AliceIdentity = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid ServiceIdentity = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    private readonly RecordingHandler _handler = new();

    [Fact]
    public async Task SendsTheHeadAndTheCompletionOptions_AndReportsTheRecordedQueuedCompletionAsMergedAfterTheNextRead()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.CompletionQueued));
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.Completed));
        var sut = this.CreateWriter();

        var result = await sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), new PullRequestMergeWrite(Head, "squash", false, true, false, "Ship it.", false, null),
            default);

        Assert.Equal(PullRequestMergeResult.Merged, result);
        var (method, path, body) = this._handler.Requests[0];
        Assert.Equal("PATCH", method);
        Assert.EndsWith("/project/_apis/git/repositories/repository/pullRequests/7", path, StringComparison.OrdinalIgnoreCase);
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal("completed", sent.RootElement.GetProperty("status").GetString());
        Assert.Equal(Head, sent.RootElement.GetProperty("lastMergeSourceCommit").GetProperty("commitId").GetString());
        var options = sent.RootElement.GetProperty("completionOptions");
        Assert.Equal("squash", options.GetProperty("mergeStrategy").GetString());
        Assert.True(options.GetProperty("deleteSourceBranch").GetBoolean());
        Assert.Equal("Ship it.", options.GetProperty("mergeCommitMessage").GetString());
        Assert.False(options.TryGetProperty("bypassPolicy", out var bypass) && bypass.GetBoolean());
        Assert.False(options.TryGetProperty("bypassReason", out _));
        Assert.Equal("GET", this._handler.Requests[1].Method);
        Assert.Equal(2, this._handler.Requests.Count);
    }

    [Fact]
    public async Task ACompletionThatStaysQueuedAfterTheReads_IsQueued()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.CompletionQueued));
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.CompletionQueued));
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.CompletionQueued));
        var sut = this.CreateWriter();
        sut.CompletionPolls = 2;

        var result = await sut.MergeAsync(Target(), new ProviderWriteCredential("alice-pat"), Merge(), default);

        Assert.True(result.Queued);
        Assert.Equal(3, this._handler.Requests.Count);
    }

    // Azure DevOps accepted the completion before the cancellation, so the caller still records it.
    [Fact]
    public async Task ACancellationWhileTheWriterReadsTheQueuedCompletion_ReturnsItAsQueued()
    {
        using var cancellation = new CancellationTokenSource();
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.CompletionQueued));
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.Completed));
        this._handler.BeforeAnswer = index =>
        {
            if (index == 1)
            {
                cancellation.Cancel();
            }
        };
        var sut = this.CreateWriter();

        var result = await sut.MergeAsync(Target(), new ProviderWriteCredential("alice-pat"), Merge(), cancellation.Token);

        Assert.True(result.Queued);
        Assert.Equal("PATCH", this._handler.Requests[0].Method);
    }

    [Fact]
    public async Task ABypassSendsTheBypassAndItsReason()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.OK, AdoRecordedCompletion.Completed));
        var sut = this.CreateWriter();

        var result = await sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge() with { Strategy = "noFastForward", BypassReason = "Hotfix of the release." }, default);

        Assert.False(result.Queued);
        using var sent = JsonDocument.Parse(this._handler.Requests[0].Body!);
        var options = sent.RootElement.GetProperty("completionOptions");
        Assert.True(options.GetProperty("bypassPolicy").GetBoolean());
        Assert.Equal("Hotfix of the release.", options.GetProperty("bypassReason").GetString());
        Assert.Equal("noFastForward", options.GetProperty("mergeStrategy").GetString());
        Assert.Single(this._handler.Requests);
    }

    [Fact]
    public async Task TheRecordedRefusalOfAStaleHead_IsAChangedRevision()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.Conflict, AdoRecordedCompletion.StaleSourceCommit));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge(), default));

        Assert.Equal(PullRequestWriteFailure.RevisionChanged, failure.Failure);
    }

    [Fact]
    public async Task TheRecordedRefusalOfADraft_IsAStateChange_AlthoughAzureDevOpsAnswers500()
    {
        this._handler.Answers.Enqueue((HttpStatusCode.InternalServerError, AdoRecordedCompletion.DraftCannotComplete));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge(), default));

        Assert.Equal(PullRequestWriteFailure.StateChanged, failure.Failure);
        Assert.Contains("draft", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("conflicts", PullRequestWriteFailure.MergeConflict)]
    [InlineData("rejectedByPolicy", PullRequestWriteFailure.MergeBlocked)]
    [InlineData("failure", PullRequestWriteFailure.Rejected)]
    public async Task AMergeStatusOfARefusedCompletion_MapsToItsFailure(string mergeStatus, PullRequestWriteFailure expected)
    {
        var answer = AdoRecordedCompletion.CompletionQueued.Replace(
                "\"mergeStatus\": \"queued\"", $"\"mergeStatus\": \"{mergeStatus}\"", StringComparison.Ordinal)
            .Replace(
                "\"isDraft\": false,", "\"isDraft\": false, \"mergeFailureMessage\": \"The merge commit could not be created.\",", StringComparison.Ordinal);
        this._handler.Answers.Enqueue((HttpStatusCode.OK, answer));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge(), default));

        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain("The merge commit could not be created.", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedBypass_IsAMissingPermissionWithTheAdviceForTheBypass()
    {
        this._handler.Answers.Enqueue(
            (
                HttpStatusCode.Forbidden,
                """{"$id":"1","innerException":null,"message":"TF401027: You need the Git 'PullRequestBypassPolicy' permission to perform this action.","typeName":"Microsoft.TeamFoundation.Git.Server.GitNeedsPermissionException, Microsoft.TeamFoundation.Git.Server","typeKey":"GitNeedsPermissionException","errorCode":0,"eventId":3000}"""));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge() with { BypassReason = "Hotfix of the release." }, default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.Contains("Bypass policies when completing pull requests", failure.Message, StringComparison.Ordinal);
    }

    // The client library reports the type GitNeedsPermissionException without the HTTP status, and the message names the
    // missing permission with TF401027.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedCompletion_IsAMissingPermissionWithTheAdviceForTheCompletion_AndForABypassWhenItAskedForOne(bool bypass)
    {
        this._handler.Answers.Enqueue(
            (
                HttpStatusCode.Forbidden,
                """{"$id":"1","innerException":null,"message":"TF401027: You need the Git 'PullRequestContribute' permission to perform this action.","typeName":"Microsoft.TeamFoundation.Git.Server.GitNeedsPermissionException, Microsoft.TeamFoundation.Git.Server","typeKey":"GitNeedsPermissionException","errorCode":0,"eventId":3000}"""));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), bypass ? Merge() with { BypassReason = "Hotfix of the release." } : Merge(), default));

        Assert.Equal(PullRequestWriteFailure.TokenPermission, failure.Failure);
        Assert.StartsWith(
            "Azure DevOps refused to complete the pull request with your token. Completing needs a token with the scope Code (read and write)",
            failure.Message,
            StringComparison.Ordinal);
        Assert.Equal(bypass, failure.Message.Contains("Bypass policies when completing pull requests", StringComparison.Ordinal));
        Assert.Single(this._handler.Requests);
    }

    // The client library raises this answer without the HTTP status, and its message has no error number of a limit.
    [Fact]
    public async Task ALimitWithoutAnErrorNumber_IsRecognisedByTheStatusOfTheAnswer()
    {
        this._handler.Answers.Enqueue(
            (HttpStatusCode.TooManyRequests,
                """{"$id":"1","innerException":null,"message":"Too many requests.","typeKey":"RequestBlockedException","errorCode":0}"""));
        var sut = this.CreateWriter();

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge(), default));

        Assert.Equal(PullRequestWriteFailure.Throttled, failure.Failure);
        Assert.Equal(429, failure.ProviderStatus);
    }

    [Fact]
    public async Task ATokenOfTheConnectionsIdentity_IsRefusedBeforeTheCompletion()
    {
        var sut = this.CreateWriter(ServiceIdentity);

        var failure = await Assert.ThrowsAsync<PullRequestWriteException>(() => sut.MergeAsync(
            Target(), new ProviderWriteCredential("alice-pat"), Merge(), default));

        Assert.Equal(PullRequestWriteFailure.SameAccountAsConnection, failure.Failure);
        Assert.Empty(this._handler.Requests);
    }

    private static PullRequestMergeWrite Merge() => new(Head, "squash", false, false, false, null, false, null);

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
            CompletionPollDelay = TimeSpan.Zero,
        };
    }

    // Answers the requests in order with recorded answers and keeps the method, the path and the body of each request.
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Queue<(HttpStatusCode Status, string Body)> Answers { get; } = new();

        public List<(string Method, string Path, string? Body)> Requests { get; } = [];

        // Runs before the answer to the request with the index, counted from zero.
        public Action<int>? BeforeAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            this.BeforeAnswer?.Invoke(this.Requests.Count - 1);
            cancellationToken.ThrowIfCancellationRequested();
            var (status, answer) = this.Answers.Dequeue();
            return new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
