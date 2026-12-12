// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Application.Features.Chat.Definitions;

namespace MeisterDev.ProPR.Api.Features.Chat;

/// <summary>A new instruction, skill or agent.</summary>
/// <param name="Kind">The kind. Required.</param>
/// <param name="Content">The content. Required.</param>
/// <param name="Enabled">Whether the definition is in use. Left out, it is.</param>
public sealed record CreateAiDefinitionRequest(AiDefinitionKind? Kind, AiDefinitionContentRequest? Content, bool Enabled = true);

/// <summary>The replacement of an instruction, a skill or an agent.</summary>
/// <param name="Version">The version that the caller read. Required. ProPR refuses the replacement when a newer version exists.</param>
/// <param name="Content">The content. Required.</param>
/// <param name="Enabled">
///     Whether the definition is in use. Left out, the stored value stays, so a saved text does not undo a change that another
///     administrator made in the meantime.
/// </param>
public sealed record ReplaceAiDefinitionRequest(int? Version, AiDefinitionContentRequest? Content, bool? Enabled = null);

/// <summary>The new order of the definitions of one kind.</summary>
/// <param name="Kind">The kind. Required.</param>
/// <param name="DefinitionIds">Every definition of the kind that the tenant or the client owns, in the new order. Required.</param>
public sealed record SetAiDefinitionOrderRequest(AiDefinitionKind? Kind, IReadOnlyList<Guid>? DefinitionIds);

/// <summary>Whether a client can use a skill or an agent of its tenant.</summary>
/// <param name="Available">False switches the definition off for the client. Required.</param>
public sealed record SetAiDefinitionAvailabilityRequest(bool? Available);
