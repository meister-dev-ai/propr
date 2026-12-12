// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Diagnostics;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Parsing;
using MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Security;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.GitHub.Runtime;

internal sealed class GitHubWebhookIngressService(
    IClientScmConnectionRepository connectionRepository,
    GitHubWebhookSignatureVerifier signatureVerifier,
    GitHubWebhookPayloadParser payloadParser,
    IClientRegistry clientRegistry) : IWebhookIngressService
{
    private static readonly ActivitySource ActivitySource = new("MeisterProPR.Infrastructure");

    public ScmProvider Provider => ScmProvider.GitHub;

    public async Task<bool> VerifyAsync(
        Guid clientId,
        ProviderHostRef host,
        IReadOnlyDictionary<string, string> headers,
        string payload,
        string? verificationSecret = null,
        CancellationToken ct = default)
    {
        EnsureGitHub(host);

        if (string.IsNullOrWhiteSpace(verificationSecret))
        {
            return false;
        }

        var connection = await connectionRepository.GetOperationalConnectionAsync(clientId, host, ct);
        if (connection is null)
        {
            return false;
        }

        return signatureVerifier.Verify(payload, verificationSecret, TryReadHeader(headers, "X-Hub-Signature-256"));
    }

    public async Task<WebhookDeliveryEnvelope> ParseAsync(
        Guid clientId,
        ProviderHostRef host,
        IReadOnlyDictionary<string, string> headers,
        string payload,
        CancellationToken ct = default)
    {
        EnsureGitHub(host);

        using var activity = ActivitySource.StartActivity("GitHubWebhookIngressService.Parse");
        activity?.SetTag("scm.provider", ScmProvider.GitHub.ToString());
        activity?.SetTag("provider.host", host.HostBaseUrl);

        var configuredReviewer = await clientRegistry.GetReviewerIdentityAsync(clientId, host, ct);
        activity?.SetTag("reviewer.trigger.configured", configuredReviewer is not null);
        if (configuredReviewer is not null)
        {
            activity?.SetTag("reviewer.trigger.login", configuredReviewer.Login);
        }

        var envelope = payloadParser.Parse(host, headers, payload, configuredReviewer);
        activity?.SetTag("webhook.delivery_kind", envelope.DeliveryKind);
        return envelope;
    }

    private static void EnsureGitHub(ProviderHostRef host)
    {
        if (host.Provider != ScmProvider.GitHub)
        {
            throw new InvalidOperationException("This GitHub adapter only supports GitHub provider references.");
        }
    }

    private static string? TryReadHeader(IReadOnlyDictionary<string, string> headers, string headerName)
    {
        foreach (var header in headers)
        {
            if (string.Equals(header.Key, headerName, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }
}
