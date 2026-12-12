// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.Ai.Providers.Enums;
using MeisterDev.Ai.Providers.Transport;
using MeisterDev.ProPR.Application.AI;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Exceptions;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Repositories;

/// <summary>
///     Default <see cref="ILogicalModelCapabilityValidator" />. Loads the referenced connection by its global id and
///     checks the configured model behind the mapping against the role's declared capability.
/// </summary>
public sealed class LogicalModelCapabilityValidator(IAiConnectionRepository connections) : ILogicalModelCapabilityValidator
{
    public async Task ValidateAsync(LogicalModelDto entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var connection = await connections.GetByIdAsync(entry.ConnectionId, ct)
                         ?? throw new LogicalModelReferenceInvalidException(
                             entry.Name,
                             $"connection '{entry.ConnectionId}' does not exist.");

        ValidateMapping(entry, connection);

        // A level is checked where it is saved. The check of every mapping when a connection changes leaves the levels
        // out, because a level that falls out of a model's list reaches the model as the nearest lower level it accepts.
        var model = connection.ConfiguredModels.First(candidate => candidate.Id == entry.ConfiguredModelId);
        var refusal = entry.Capability == AiOperationKind.Chat
            ? ReasoningLevelSelection.Refusal(entry.ReasoningLevel, model.ReasoningLevels, model.RemoteModelId)
            : entry.ReasoningLevel is null
                ? null
                : $"model '{model.RemoteModelId}' serves embeddings, which take no reasoning level.";
        if (refusal is not null)
        {
            throw new LogicalModelReferenceInvalidException(entry.Name, refusal);
        }
    }

    internal static void ValidateMapping(LogicalModelDto entry, AiConnectionDto connection)
    {
        var model = connection.ConfiguredModels.FirstOrDefault(m => m.Id == entry.ConfiguredModelId)
                    ?? throw new LogicalModelReferenceInvalidException(
                        entry.Name,
                        $"configured model '{entry.ConfiguredModelId}' is not present on connection '{entry.ConnectionId}'.");

        switch (entry.Capability)
        {
            case AiOperationKind.Chat:
                if (!model.SupportsChat)
                {
                    throw new LogicalModelReferenceInvalidException(
                        entry.Name,
                        $"model '{model.RemoteModelId}' does not support chat, which this role requires.");
                }

                // A model that requires its reasoning echoed back on every assistant turn is now supported: the
                // transport carries the well-known reasoning_content field across turns. A model naming some
                // OTHER field still is not, and would fail part-way through a multi-turn review, so it is refused
                // here — a configuration-time answer beats a mid-review 400.
                if (!string.IsNullOrWhiteSpace(model.ReasoningContentField)
                    && !string.Equals(
                        model.ReasoningContentField,
                        ReasoningContentRoundTripHandler.ReasoningContentField,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new LogicalModelReferenceInvalidException(
                        entry.Name,
                        $"model '{model.RemoteModelId}' requires its '{model.ReasoningContentField}' field echoed back on "
                        + "every assistant turn, and this build only carries "
                        + $"'{ReasoningContentRoundTripHandler.ReasoningContentField}' across turns, so a multi-turn "
                        + "review would fail part-way through. Choose a model without that requirement, or reach this "
                        + "one through a LiteLLM profile, which normalizes the field itself.");
                }

                break;

            case AiOperationKind.Embedding:
                if (!model.SupportsEmbedding)
                {
                    throw new LogicalModelReferenceInvalidException(
                        entry.Name,
                        $"model '{model.RemoteModelId}' does not support embeddings, which this role requires.");
                }

                if (string.IsNullOrWhiteSpace(model.TokenizerName) || !model.EmbeddingDimensions.HasValue)
                {
                    throw new LogicalModelReferenceInvalidException(
                        entry.Name,
                        $"embedding model '{model.RemoteModelId}' is missing capability metadata (tokenizer name and/or embedding dimensions).");
                }

                break;

            default:
                throw new LogicalModelReferenceInvalidException(
                    entry.Name,
                    $"unknown capability '{entry.Capability}'.");
        }
    }
}
