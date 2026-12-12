// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.Reviewing.Execution.Models;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;
using Microsoft.Extensions.AI;

namespace MeisterDev.ProPR.Infrastructure.AI;

/// <summary>
///     Default implementation of <see cref="IResolvedAiChatRuntime" />.
/// </summary>
public sealed record ResolvedAiChatRuntime(
    AiConnectionDto Connection,
    AiConfiguredModelDto Model,
    AiPurposeBindingDto Binding,
    IChatClient ChatClient,
    AgentReviewRuntimeCapabilities Capabilities) : IResolvedAiChatRuntime
{
    /// <inheritdoc />
    public bool SupportsLowReasoningEffort { get; init; }

    /// <inheritdoc />
    public string? LogicalModelName { get; init; }

    /// <inheritdoc />
    public string? LogicalModelReasoningLevel { get; init; }

    /// <inheritdoc />
    public string? PurposeReasoningLevel { get; init; }
}
