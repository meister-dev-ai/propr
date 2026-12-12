// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Data.Models;

/// <summary>The permission of a client to use a configured model of an AI connection for one use, such as chat.</summary>
public sealed class ClientAiModelUseRecord
{
    public Guid Id { get; set; }
    public Guid ClientId { get; set; }

    /// <summary>The AI connection of the model, owned by the client or by its tenant.</summary>
    public Guid ConnectionId { get; set; }

    public Guid ConfiguredModelId { get; set; }
    public ClientAiModelUse Use { get; set; }

    /// <summary>Whether the model is the default model of the client for the use. Each client has at most one per use.</summary>
    public bool IsDefault { get; set; }

    /// <summary>The reasoning level for the use, or null for the default level of the model.</summary>
    public string? ReasoningLevel { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The user who last changed the row. No foreign key, so a deleted user leaves the row in place.</summary>
    public Guid? UpdatedByUserId { get; set; }

    public ClientRecord? Client { get; set; }
    public AiConnectionProfileRecord? Connection { get; set; }
    public AiConfiguredModelRecord? ConfiguredModel { get; set; }
}
