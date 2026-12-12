// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using static MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support.AdoProviderAdapterHelpers;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Runtime;

internal sealed class AdoWebhookIngressService(
    IAdoWebhookBasicAuthVerifier basicAuthVerifier,
    IAdoWebhookPayloadParser payloadParser,
    IClientRegistry clientRegistry) : IWebhookIngressService
{
    private static readonly ActivitySource ActivitySource = new("MeisterProPR.Infrastructure");

    public ScmProvider Provider => ScmProvider.AzureDevOps;

    public Task<bool> VerifyAsync(
        Guid clientId,
        ProviderHostRef host,
        IReadOnlyDictionary<string, string> headers,
        string payload,
        string? verificationSecret = null,
        CancellationToken ct = default)
    {
        EnsureAzureDevOps(host);

        if (string.IsNullOrWhiteSpace(verificationSecret))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(
            basicAuthVerifier.IsAuthorized(
                TryReadHeader(headers, "Authorization"),
                verificationSecret));
    }

    public async Task<WebhookDeliveryEnvelope> ParseAsync(
        Guid clientId,
        ProviderHostRef host,
        IReadOnlyDictionary<string, string> headers,
        string payload,
        CancellationToken ct = default)
    {
        EnsureAzureDevOps(host);

        using var activity = ActivitySource.StartActivity("AdoWebhookIngressService.Parse");
        activity?.SetTag("scm.provider", ScmProvider.AzureDevOps.ToString());
        activity?.SetTag("provider.host", host.HostBaseUrl);

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var delivery = payloadParser.Parse("providers/ado", root);
        var configuredReviewerId = await this.ResolveConfiguredReviewerIdAsync(clientId, host, ct);
        activity?.SetTag("reviewer.trigger.configured", configuredReviewerId.HasValue);
        if (configuredReviewerId.HasValue)
        {
            activity?.SetTag("reviewer.trigger.external_user_id", configuredReviewerId.Value.ToString("D"));
        }

        var repository = ReadRepository(host, root, delivery);
        var deliveryKind = ClassifyDeliveryKind(delivery, configuredReviewerId);
        activity?.SetTag("webhook.delivery_kind", deliveryKind);

        return new WebhookDeliveryEnvelope(
            host,
            BuildDeliveryId(root, delivery),
            deliveryKind,
            delivery.EventType,
            repository,
            new CodeReviewRef(
                repository,
                CodeReviewPlatformKind.PullRequest,
                delivery.PullRequestId.ToString(CultureInfo.InvariantCulture),
                delivery.PullRequestId),
            null,
            delivery.SourceBranch,
            delivery.TargetBranch,
            null)
        {
            ThreadId = delivery.ThreadId,
            CommentId = delivery.CommentId,
            HasReliableDeliveryId = TryReadString(root, "id") is not null,
        };
    }

    private async Task<Guid?> ResolveConfiguredReviewerIdAsync(Guid clientId, ProviderHostRef host, CancellationToken ct)
    {
        var reviewer = await clientRegistry.GetReviewerIdentityAsync(clientId, host, ct);
        if (reviewer is null)
        {
            return null;
        }

        return Guid.TryParse(reviewer.ExternalUserId, out var reviewerId)
            ? reviewerId
            : null;
    }

    private static string ClassifyDeliveryKind(IncomingWebhookDelivery delivery, Guid? configuredReviewerId)
    {
        return delivery.NormalizedEventType switch
        {
            WebhookEventType.PullRequestCreated => "pull_request.created",
            WebhookEventType.PullRequestCommented => "pull_request.commented",
            WebhookEventType.PullRequestUpdated when !string.Equals(
                    delivery.PullRequestStatus,
                    "active",
                    StringComparison.OrdinalIgnoreCase)
                => string.Equals(delivery.PullRequestStatus, "completed", StringComparison.OrdinalIgnoreCase)
                    ? "pull_request.merged"
                    : "pull_request.closed",
            WebhookEventType.PullRequestUpdated when configuredReviewerId.HasValue &&
                                                     delivery.ReviewerIds.Contains(configuredReviewerId.Value)
                => "reviewer_assignment",
            WebhookEventType.PullRequestUpdated => "pull_request.updated",
            _ => throw new InvalidOperationException("Unsupported Azure DevOps webhook event type."),
        };
    }

    private static RepositoryRef ReadRepository(
        ProviderHostRef host,
        JsonElement payload,
        IncomingWebhookDelivery delivery)
    {
        var resource = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("resource", out var raw) && raw.ValueKind == JsonValueKind.Object
            ? raw
            : payload;
        if (resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("pullRequest", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            resource = nested;
        }

        var repositoryName = TryReadString(resource, "repository", "name")
                             ?? delivery.RepositoryId;
        var projectName = TryReadString(resource, "repository", "project", "name")
                          ?? TryReadString(resource, "repository", "project", "id")
                          ?? repositoryName;

        return new RepositoryRef(host, delivery.RepositoryId, projectName, projectName, repositoryName);
    }

    private static string BuildDeliveryId(JsonElement payload, IncomingWebhookDelivery delivery)
    {
        return TryReadString(payload, "id")
               ?? TryReadString(payload, "message", "id")
               ??
               Guid.NewGuid().ToString("N");
    }
}
