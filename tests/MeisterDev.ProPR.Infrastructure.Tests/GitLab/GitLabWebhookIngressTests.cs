// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Parsing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Runtime;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitLab.Security;
using NSubstitute;

namespace MeisterDev.ProPR.Infrastructure.Tests.GitLab;

public sealed class GitLabWebhookIngressTests
{
    [Fact]
    public async Task VerifyAsync_ValidToken_ReturnsTrue()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host, "connection-secret");
        var sut = new GitLabWebhookIngressService(
            connectionRepository,
            new GitLabWebhookTokenVerifier(),
            new GitLabWebhookPayloadParser(new GitLabWebhookEventClassifier()),
            Substitute.For<IClientRegistry>());
        var payload = "{" +
                      "\"object_kind\":\"merge_request\"," +
                      "\"event_type\":\"merge_request\"," +
                      "\"project\":{\"id\":101,\"path_with_namespace\":\"acme/platform/propr\",\"namespace\":\"Acme Platform\"}," +
                      "\"object_attributes\":{\"id\":4201,\"iid\":42,\"action\":\"open\",\"source_branch\":\"feature/providers\",\"target_branch\":\"main\",\"last_commit\":{\"id\":\"head-sha\"}}" +
                      "}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Gitlab-Token"] = "webhook-secret",
            ["X-Gitlab-Event"] = "Merge Request Hook",
            ["X-Gitlab-Event-UUID"] = "delivery-1",
        };

        var result = await sut.VerifyAsync(clientId, host, headers, payload, "webhook-secret");

        Assert.True(result);
    }

    [Fact]
    public async Task ParseAsync_ReRequestedReviewer_ReturnsNormalizedEnvelope()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host, "webhook-secret");
        var clientRegistry = Substitute.For<IClientRegistry>();
        clientRegistry.GetReviewerIdentityAsync(clientId, host, Arg.Any<CancellationToken>())
            .Returns(new ReviewerIdentity(host, "99", "meister-review-bot", "Meister Review Bot", true));
        var sut = new GitLabWebhookIngressService(
            connectionRepository,
            new GitLabWebhookTokenVerifier(),
            new GitLabWebhookPayloadParser(new GitLabWebhookEventClassifier()),
            clientRegistry);
        var payload = "{" +
                      "\"object_kind\":\"merge_request\"," +
                      "\"event_type\":\"merge_request\"," +
                      "\"user\":{\"id\":7,\"name\":\"Octocat\",\"username\":\"octocat\"}," +
                      "\"project\":{\"id\":101,\"path_with_namespace\":\"acme/platform/propr\",\"namespace\":\"Acme Platform\"}," +
                      "\"object_attributes\":{\"id\":4201,\"iid\":42,\"action\":\"update\",\"oldrev\":\"base-sha\",\"source_branch\":\"feature/providers\",\"target_branch\":\"main\",\"last_commit\":{\"id\":\"head-sha\"}}," +
                      "\"changes\":{\"reviewers\":[[{\"id\":99,\"username\":\"meister-review-bot\",\"re_requested\":false}],[{\"id\":99,\"username\":\"meister-review-bot\",\"re_requested\":true}]]}," +
                      "\"reviewers\":[{\"id\":99,\"username\":\"meister-review-bot\",\"state\":\"unreviewed\",\"re_requested\":true}]" +
                      "}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Gitlab-Token"] = "webhook-secret",
            ["X-Gitlab-Event"] = "Merge Request Hook",
            ["X-Gitlab-Event-UUID"] = "delivery-1",
        };

        var envelope = await sut.ParseAsync(clientId, host, headers, payload);

        Assert.Equal("delivery-1", envelope.DeliveryId);
        Assert.Equal("reviewer_assignment", envelope.DeliveryKind);
        Assert.Equal("Merge Request Hook", envelope.EventName);
        Assert.Equal(ScmProvider.GitLab, envelope.Host.Provider);
        Assert.Equal("101", envelope.Repository!.ExternalRepositoryId);
        Assert.Equal("acme/platform/propr", envelope.Repository.ProjectPath);
        Assert.Equal("4201", envelope.Review!.ExternalReviewId);
        Assert.Equal(42, envelope.Review.Number);
        Assert.Equal("head-sha", envelope.Revision!.HeadSha);
        Assert.Equal("base-sha", envelope.Revision.BaseSha);
        Assert.Equal("feature/providers", envelope.SourceBranch);
        Assert.Equal("main", envelope.TargetBranch);
        Assert.NotNull(envelope.Actor);
        Assert.Equal("octocat", envelope.Actor!.Login);
    }

    [Fact]
    public async Task ParseAsync_MergeAction_ReturnsMergedDeliveryKind()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host, "webhook-secret");
        var sut = new GitLabWebhookIngressService(
            connectionRepository,
            new GitLabWebhookTokenVerifier(),
            new GitLabWebhookPayloadParser(new GitLabWebhookEventClassifier()),
            Substitute.For<IClientRegistry>());
        var payload = "{" +
                      "\"object_kind\":\"merge_request\"," +
                      "\"event_type\":\"merge_request\"," +
                      "\"user\":{\"id\":7,\"name\":\"Octocat\",\"username\":\"octocat\"}," +
                      "\"project\":{\"id\":101,\"path_with_namespace\":\"acme/platform/propr\",\"namespace\":\"Acme Platform\"}," +
                      "\"object_attributes\":{\"id\":4201,\"iid\":42,\"action\":\"merge\",\"source_branch\":\"feature/providers\",\"target_branch\":\"main\",\"last_commit\":{\"id\":\"head-sha\"}}" +
                      "}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Gitlab-Token"] = "webhook-secret",
            ["X-Gitlab-Event"] = "Merge Request Hook",
            ["X-Gitlab-Event-UUID"] = "delivery-2",
        };

        var envelope = await sut.ParseAsync(clientId, host, headers, payload);

        Assert.Equal("pull_request.merged", envelope.DeliveryKind);
    }

    [Fact]
    public async Task ParseAsync_UpdateWithoutConfiguredReviewer_ReturnsBaselinePullRequestUpdatedKind()
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var connectionRepository = GitLabTestHelpers.CreateConnectionRepository(clientId, host, "webhook-secret");
        var sut = new GitLabWebhookIngressService(
            connectionRepository,
            new GitLabWebhookTokenVerifier(),
            new GitLabWebhookPayloadParser(new GitLabWebhookEventClassifier()),
            Substitute.For<IClientRegistry>());
        var payload = "{" +
                      "\"object_kind\":\"merge_request\"," +
                      "\"event_type\":\"merge_request\"," +
                      "\"user\":{\"id\":7,\"name\":\"Octocat\",\"username\":\"octocat\"}," +
                      "\"project\":{\"id\":101,\"path_with_namespace\":\"acme/platform/propr\",\"namespace\":\"Acme Platform\"}," +
                      "\"object_attributes\":{\"id\":4201,\"iid\":42,\"action\":\"update\",\"oldrev\":\"base-sha\",\"source_branch\":\"feature/providers\",\"target_branch\":\"main\",\"last_commit\":{\"id\":\"head-sha\"}}," +
                      "\"changes\":{\"reviewers\":[[{\"id\":99,\"username\":\"meister-review-bot\",\"re_requested\":false}],[{\"id\":99,\"username\":\"meister-review-bot\",\"re_requested\":true}]]}," +
                      "\"reviewers\":[{\"id\":99,\"username\":\"meister-review-bot\",\"state\":\"unreviewed\",\"re_requested\":true}]" +
                      "}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Gitlab-Token"] = "webhook-secret",
            ["X-Gitlab-Event"] = "Merge Request Hook",
            ["X-Gitlab-Event-UUID"] = "delivery-3",
        };

        var envelope = await sut.ParseAsync(clientId, host, headers, payload);

        Assert.Equal("pull_request.updated", envelope.DeliveryKind);
    }

    /// <summary>
    ///     A hook configured for everything sends note, push and pipeline deliveries alongside the merge
    ///     request ones. Those are well-formed and simply not acted on, and saying they were malformed
    ///     answers the provider with a client error it counts against the hook until it disables it.
    /// </summary>
    [Theory]
    [InlineData("Note Hook", "note")]
    [InlineData("Push Hook", "push")]
    [InlineData("Pipeline Hook", "pipeline")]
    public async Task ParseAsync_AnEventProPrDoesNotActOn_IsReportedAsUnsupportedRatherThanMalformed(
        string eventName,
        string objectKind)
    {
        var clientId = Guid.NewGuid();
        var host = new ProviderHostRef(ScmProvider.GitLab, "https://gitlab.example.com");
        var sut = new GitLabWebhookIngressService(
            GitLabTestHelpers.CreateConnectionRepository(clientId, host, "webhook-secret"),
            new GitLabWebhookTokenVerifier(),
            new GitLabWebhookPayloadParser(new GitLabWebhookEventClassifier()),
            Substitute.For<IClientRegistry>());
        var payload = "{" +
                      $"\"object_kind\":\"{objectKind}\"," +
                      "\"project\":{\"id\":101,\"path_with_namespace\":\"acme/platform/propr\",\"namespace\":\"Acme Platform\"}," +
                      "\"object_attributes\":{\"id\":4201,\"note\":\"@propr what does this do?\"}" +
                      "}";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Gitlab-Token"] = "webhook-secret",
            ["X-Gitlab-Event"] = eventName,
            ["X-Gitlab-Event-UUID"] = "delivery-1",
        };

        await Assert.ThrowsAsync<UnsupportedWebhookEventException>(() => sut.ParseAsync(clientId, host, headers, payload));
    }
}
