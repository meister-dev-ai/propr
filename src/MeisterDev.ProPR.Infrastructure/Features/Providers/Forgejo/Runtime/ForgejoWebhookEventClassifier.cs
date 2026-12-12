// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Text.Json;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.Forgejo.Runtime;

internal sealed class ForgejoWebhookEventClassifier
{
    public ForgejoWebhookEventClassification Classify(
        string eventName,
        string? eventType,
        JsonElement payload,
        ReviewerIdentity? configuredReviewer = null)
    {
        if (string.Equals(eventType, "pull_request_comment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(eventName, "pull_request_comment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(eventType, "pull_request_review_comment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(eventName, "pull_request_review_comment", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(eventName, "issue_comment", StringComparison.OrdinalIgnoreCase)
                && IsPullRequestIssueComment(payload)))
        {
            return new ForgejoWebhookEventClassification(
                WebhookEventType.PullRequestCommented,
                "pull_request.commented",
                "pull request commented",
                false);
        }

        // A hook subscribed to more than pull requests sends push, issue and release deliveries too. Those
        // are ordinary and unhandled, not broken, so they are reported as such and acknowledged.
        if (!string.Equals(eventName, "pull_request", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnsupportedWebhookEventException($"Forgejo sent {eventName}, which ProPR does not act on.");
        }

        var action = ReadRequiredString(payload, "action");
        if (string.Equals(action, "opened", StringComparison.OrdinalIgnoreCase))
        {
            return new ForgejoWebhookEventClassification(
                WebhookEventType.PullRequestCreated,
                "pull_request.created",
                "pull request created",
                false);
        }

        if (string.Equals(action, "closed", StringComparison.OrdinalIgnoreCase))
        {
            var merged = ReadOptionalBoolean(payload, "pull_request", "merged") == true;
            return new ForgejoWebhookEventClassification(
                WebhookEventType.PullRequestUpdated,
                merged ? "pull_request.merged" : "pull_request.closed",
                merged ? "pull request merged" : "pull request closed",
                true);
        }

        if (string.Equals(action, "review_requested", StringComparison.OrdinalIgnoreCase) &&
            IsRequestedReviewerMatch(payload, configuredReviewer))
        {
            return new ForgejoWebhookEventClassification(
                WebhookEventType.PullRequestUpdated,
                "reviewer_assignment",
                "reviewer assignment",
                false);
        }

        return new ForgejoWebhookEventClassification(
            WebhookEventType.PullRequestUpdated,
            "pull_request.updated",
            "pull request updated",
            false);
    }

    private static bool IsPullRequestIssueComment(JsonElement payload)
    {
        return ReadOptionalBoolean(payload, "is_pull") == true
               || ReadOptionalBoolean(payload, "issue", "pull_request", "merged") is not null
               || ReadOptionalString(payload, "pull_request", "html_url") is not null;
    }

    private static string? ReadOptionalString(JsonElement payload, params string[] path)
    {
        var current = payload;
        foreach (var segment in path)
        {
            if (!current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(current.GetString())
            ? current.GetString()!.Trim()
            : null;
    }

    private static bool IsRequestedReviewerMatch(JsonElement payload, ReviewerIdentity? configuredReviewer)
    {
        if (configuredReviewer is null
            || !payload.TryGetProperty("requested_reviewer", out var requestedReviewer)
            || !requestedReviewer.TryGetProperty("login", out var loginProperty))
        {
            return false;
        }

        var requestedLogin = loginProperty.GetString();
        return !string.IsNullOrWhiteSpace(requestedLogin)
               && string.Equals(requestedLogin, configuredReviewer.Login, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadRequiredString(JsonElement payload, string propertyName)
    {
        if (!payload.TryGetProperty(propertyName, out var property) || string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidOperationException($"Forgejo webhook payload is missing the required {propertyName} field.");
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

internal sealed record ForgejoWebhookEventClassification(
    WebhookEventType NormalizedEventType,
    string DeliveryKind,
    string SummaryLabel,
    bool RequiresLifecycleSync);
