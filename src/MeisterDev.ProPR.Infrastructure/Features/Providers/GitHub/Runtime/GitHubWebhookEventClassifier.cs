// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Runtime;

internal sealed class GitHubWebhookEventClassifier
{
    public GitHubWebhookEventClassification Classify(
        string eventName,
        JsonElement payload,
        ReviewerIdentity? configuredReviewer = null)
    {
        // A hook subscribed to more than pull requests sends push, issue-comment and check deliveries too.
        // Those are ordinary and unhandled, not broken, so they are reported as such and acknowledged.
        if (!string.Equals(eventName, "pull_request", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnsupportedWebhookEventException($"GitHub sent {eventName}, which ProPR does not act on.");
        }

        var action = ReadRequiredString(payload, "action");
        if (string.Equals(action, "opened", StringComparison.OrdinalIgnoreCase))
        {
            return new GitHubWebhookEventClassification(
                WebhookEventType.PullRequestCreated,
                "pull_request.created",
                "pull request created",
                false);
        }

        if (string.Equals(action, "closed", StringComparison.OrdinalIgnoreCase))
        {
            return new GitHubWebhookEventClassification(
                WebhookEventType.PullRequestUpdated,
                ReadOptionalBoolean(payload, "pull_request", "merged") == true
                    ? "pull_request.merged"
                    : "pull_request.closed",
                ReadOptionalBoolean(payload, "pull_request", "merged") == true
                    ? "pull request merged"
                    : "pull request closure",
                true);
        }

        if (string.Equals(action, "review_requested", StringComparison.OrdinalIgnoreCase) &&
            IsRequestedReviewerMatch(payload, configuredReviewer))
        {
            return new GitHubWebhookEventClassification(
                WebhookEventType.PullRequestUpdated,
                "reviewer_assignment",
                "reviewer assignment",
                false);
        }

        return new GitHubWebhookEventClassification(
            WebhookEventType.PullRequestUpdated,
            "pull_request.updated",
            "pull request updated",
            false);
    }

    private static bool IsRequestedReviewerMatch(JsonElement payload, ReviewerIdentity? configuredReviewer)
    {
        if (configuredReviewer is null ||
            !payload.TryGetProperty("requested_reviewer", out var requestedReviewer) ||
            !requestedReviewer.TryGetProperty("login", out var loginProperty))
        {
            return false;
        }

        var requestedLogin = loginProperty.GetString();
        return !string.IsNullOrWhiteSpace(requestedLogin) &&
               string.Equals(requestedLogin, configuredReviewer.Login, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadRequiredString(JsonElement payload, string propertyName)
    {
        if (!payload.TryGetProperty(propertyName, out var property) || string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidOperationException($"GitHub webhook payload is missing the required {propertyName} field.");
        }

        return property.GetString()!.Trim();
    }

    private static bool? ReadOptionalBoolean(JsonElement payload, params string[] path)
    {
        var current = payload;
        foreach (var segment in path)
        {
            if (!current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}

internal sealed record GitHubWebhookEventClassification(
    WebhookEventType NormalizedEventType,
    string DeliveryKind,
    string SummaryLabel,
    bool RequiresLifecycleSync);
