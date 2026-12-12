// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Dtos;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Models;
using MeisterDev.ProPR.Application.Features.Crawling.Webhooks.Ports;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Commands.SubmitReviewJob;
using MeisterDev.ProPR.Application.Features.Reviewing.Intake.Dtos;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Webhooks;

/// <summary>Reuses Reviewing.Intake to activate review work from webhook deliveries.</summary>
public sealed partial class WebhookReviewActivationService(
    IPullRequestIterationResolver iterationResolver,
    SubmitReviewJobHandler submitReviewJobHandler,
    ILogger logger) : IWebhookReviewActivationService
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ActivateAsync(
        WebhookConfigurationDto configuration,
        IncomingWebhookDelivery delivery,
        WebhookEventClassification classification,
        CancellationToken ct = default)
    {
        var iterationId = await iterationResolver.GetLatestIterationIdAsync(
            configuration.ClientId,
            configuration.OrganizationUrl,
            configuration.ProjectId,
            delivery.RepositoryId,
            delivery.PullRequestId,
            ct);

        var result = await submitReviewJobHandler.HandleAsync(
            new SubmitReviewJobCommand(
                configuration.ClientId,
                new SubmitReviewJobRequestDto(
                    configuration.OrganizationUrl,
                    configuration.ProjectId,
                    delivery.RepositoryId,
                    delivery.PullRequestId,
                    iterationId,
                    configuration.ReviewTemperature) { Provider = ScmProvider.AzureDevOps }),
            ct);

        if (result.IsDuplicate)
        {
            LogReviewIntakeDeduplicated(logger, delivery.PullRequestId, iterationId, classification.SummaryLabel);
            return
            [
                $"Skipped duplicate active job for PR #{delivery.PullRequestId} at iteration {iterationId} via {classification.SummaryLabel}.",
            ];
        }

        LogReviewIntakeSubmitted(logger, delivery.PullRequestId, iterationId, classification.SummaryLabel);
        return
        [
            $"Submitted review intake job for PR #{delivery.PullRequestId} at iteration {iterationId} via {classification.SummaryLabel}.",
        ];
    }

    [LoggerMessage(
        EventId = 2805,
        Level = LogLevel.Information,
        Message = "Submitted review intake for PR #{PullRequestId} iteration {IterationId} via {Trigger}.")]
    private static partial void LogReviewIntakeSubmitted(
        ILogger logger,
        int pullRequestId,
        int iterationId,
        string trigger);

    [LoggerMessage(
        EventId = 2806,
        Level = LogLevel.Information,
        Message =
            "Skipped duplicate webhook review intake for PR #{PullRequestId} iteration {IterationId} via {Trigger}.")]
    private static partial void LogReviewIntakeDeduplicated(
        ILogger logger,
        int pullRequestId,
        int iterationId,
        string trigger);
}
