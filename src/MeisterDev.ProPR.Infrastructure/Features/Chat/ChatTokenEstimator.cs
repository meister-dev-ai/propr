// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat;
using MeisterDev.ProPR.Infrastructure.AI;

namespace MeisterDev.ProPR.Infrastructure.Features.Chat;

/// <summary>
///     Estimates tokens with the estimate of the review context budget: the tokenizer of the model when ProPR supports it,
///     otherwise one token per 4 characters.
/// </summary>
internal sealed class ChatTokenEstimator : IChatTokenEstimator
{
    /// <inheritdoc />
    public int EstimateTokens(string? tokenizerName, string? text) => ReviewContextBudget.EstimateTokens(tokenizerName, text);
}
