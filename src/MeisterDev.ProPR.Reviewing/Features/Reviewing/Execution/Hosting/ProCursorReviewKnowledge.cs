// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs.ProCursor;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.ReviewCore;

namespace MeisterDev.ProPR.Infrastructure.Features.Reviewing.Execution.Hosting;

/// <summary>Answers the knowledge questions of a review through ProCursor.</summary>
public sealed class ProCursorReviewKnowledge : IReviewKnowledgeSource
{
    private readonly IProCursorGateway _gateway;

    private ProCursorReviewKnowledge(IProCursorGateway gateway) => this._gateway = gateway;

    /// <summary>Returns the knowledge source of the gateway, or <see langword="null" /> when ProCursor is not configured.</summary>
    /// <param name="gateway">The ProCursor gateway.</param>
    public static IReviewKnowledgeSource? For(IProCursorGateway gateway) => gateway.IsConfigured ? new ProCursorReviewKnowledge(gateway) : null;

    /// <inheritdoc />
    public Task<ProCursorKnowledgeAnswerDto> AskKnowledgeAsync(ProCursorKnowledgeQueryRequest request, CancellationToken ct) =>
        this._gateway.AskKnowledgeAsync(request, ct);

    /// <inheritdoc />
    public Task<ProCursorSymbolInsightDto> GetSymbolInsightAsync(ProCursorSymbolQueryRequest request, CancellationToken ct) =>
        this._gateway.GetSymbolInsightAsync(request, ct);
}
