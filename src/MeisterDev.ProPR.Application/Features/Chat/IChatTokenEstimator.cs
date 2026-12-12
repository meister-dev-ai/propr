// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

namespace MeisterDev.ProPR.Application.Features.Chat;

/// <summary>Estimates the tokens of a text for a model call whose provider reported no usage.</summary>
public interface IChatTokenEstimator
{
    /// <summary>Returns the estimated number of tokens of the text, or 0 for an empty text.</summary>
    /// <param name="tokenizerName">The tokenizer of the model, or null when the model has no tokenizer configured.</param>
    /// <param name="text">The text.</param>
    int EstimateTokens(string? tokenizerName, string? text);
}
