// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Application.Options;
using MeisterDev.ProPR.Application.ValueObjects;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeisterDev.ProPR.Infrastructure.Tests.AI;

/// <summary>
///     Builds a <see cref="ToolAwareAiReviewCore" /> for a test that hands the chat client to the core. A review job passes
///     the chat client of the review model in the context; the core built here puts the client of the test into a
///     context that carries none, and a client the test sets in the context takes precedence.
/// </summary>
internal static class TestToolAwareAiReviewCores
{
    public static IAiReviewCore Create(
        IChatClient? chatClient,
        IOptions<AiReviewOptions> options,
        ILogger<ToolAwareAiReviewCore> logger,
        IManagedReviewSessionTransportFactory? managedSessionTransportFactory = null)
    {
        return new ContextChatClientReviewCore(
            chatClient,
            new ToolAwareAiReviewCore(options, logger, managedSessionTransportFactory ?? new ManagedReviewSessionTransportFactory()));
    }

    private sealed class ContextChatClientReviewCore(IChatClient? chatClient, IAiReviewCore inner) : IAiReviewCore
    {
        public Task<ReviewResult> ReviewAsync(
            PullRequest pullRequest,
            ReviewSystemContext systemContext,
            CancellationToken cancellationToken = default)
        {
            systemContext.TierChatClient ??= chatClient;
            return inner.ReviewAsync(pullRequest, systemContext, cancellationToken);
        }
    }
}
